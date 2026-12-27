using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace P2PRemote.Session.Presence;

/// <summary>
/// 客户端侧轻量在线状态协议（不改动任何服务端协议）：
/// 复用 {@link RelayServer} 既有的 0x01 注册 / 0x02 转发能力，在固定时间桶会话名上做 ping/pong 探测。
/// - 会话名 = ppr-presence-{deviceId}-{bucket}，bucket = 3 秒时间桶；旧时间桶自然淘汰，规避中继无法注销/旧侧残留问题。
/// - 被控端常驻信标同时占用当前桶与下一桶；控制端仅探测当前桶，收到 pong 即判定在线（真实端到端应答，非服务端计数推算）。
/// - 探测报文 21 字节：magic "PPPR" + type(1=ping/2=pong) + nonce(8) + bucket(8)。
/// </summary>
public static class RelayPresenceProtocol
{
    public const int BucketMs = 3_000;
    public const string SessionPrefix = "ppr-presence-";
    public const byte TypePing = 1;
    public const byte TypePong = 2;
    public const int NonceLength = 8;
    public const int PayloadLength = 4 + 1 + NonceLength + 8;
    private static readonly byte[] Magic = "PPPR"u8.ToArray();

    public static long BucketOf(DateTimeOffset time) => time.ToUnixTimeMilliseconds() / BucketMs;

    public static string SessionName(string deviceId, long bucket) => $"{SessionPrefix}{deviceId}-{bucket}";

    public static byte[] BuildPayload(byte type, ReadOnlySpan<byte> nonce, long bucket)
    {
        if (nonce.Length != NonceLength)
        {
            throw new ArgumentException("nonce 必须为 8 字节", nameof(nonce));
        }
        var payload = new byte[PayloadLength];
        Magic.CopyTo(payload, 0);
        payload[4] = type;
        nonce.CopyTo(payload.AsSpan(5, NonceLength));
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(5 + NonceLength, 8), bucket);
        return payload;
    }

    public static bool TryParsePayload(ReadOnlySpan<byte> data, out byte type, out byte[] nonce, out long bucket)
    {
        type = 0;
        nonce = Array.Empty<byte>();
        bucket = 0;
        if (data.Length != PayloadLength || !data[..4].SequenceEqual(Magic))
        {
            return false;
        }
        type = data[4];
        nonce = data.Slice(5, NonceLength).ToArray();
        bucket = BinaryPrimitives.ReadInt64BigEndian(data.Slice(5 + NonceLength, 8));
        return true;
    }

    public static byte[] BuildRegisterFrame(string session, string deviceId)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["session"] = session,
            ["device"] = deviceId,
        });
        var frame = new byte[1 + json.Length];
        frame[0] = 0x01;
        json.CopyTo(frame, 1);
        return frame;
    }

    public static byte[] BuildDataFrame(string session, ReadOnlySpan<byte> payload)
    {
        byte[] sessionBytes = Encoding.UTF8.GetBytes(session);
        var frame = new byte[1 + 2 + sessionBytes.Length + payload.Length];
        frame[0] = 0x02;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1, 2), (ushort)sessionBytes.Length);
        sessionBytes.CopyTo(frame.AsSpan(3));
        payload.CopyTo(frame.AsSpan(3 + sessionBytes.Length));
        return frame;
    }
}

/// <summary>被控端在线信标：常驻两个 UDP socket，按 3 秒时间桶向中继登记当前桶与下一桶，并对 ping 回应 pong。</summary>
public sealed class PresenceBeacon : IAsyncDisposable
{
    private const int SocketCount = 2;
    private const int TickMs = 250;
    private readonly ServerEndpoints _endpoints;
    private readonly string _deviceId;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<Socket> _sockets = new();
    private readonly List<long> _assignedBuckets = new();
    private readonly List<Task> _loops = new();
    private int _disposed;
    private int _started;
    private long _lastBucketLogged = long.MinValue;

    public PresenceBeacon(ServerEndpoints endpoints, string deviceId, Action<string>? log = null)
    {
        _endpoints = endpoints;
        _deviceId = deviceId;
        _log = log;
        for (int i = 0; i < SocketCount; i++)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
            }
            catch
            {
            }
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            _sockets.Add(socket);
            _assignedBuckets.Add(long.MinValue);
        }
    }

    public IPEndPoint RelayEndPoint => _endpoints.RelayEndPoint;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }
        for (int i = 0; i < _sockets.Count; i++)
        {
            int index = i;
            _loops.Add(Task.Run(() => ReceiveLoopAsync(index, _cts.Token)));
        }
        _loops.Add(Task.Run(() => BeaconLoopAsync(_cts.Token)));
        _log?.Invoke($"[presence] 在线信标已启动 device={_deviceId} relay={RelayEndPoint}");
    }

    private async Task BeaconLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long bucket = RelayPresenceProtocol.BucketOf(DateTimeOffset.UtcNow);
                EnsureBucket(bucket);
                EnsureBucket(bucket + 1);
                if (bucket != _lastBucketLogged)
                {
                    _lastBucketLogged = bucket;
                    _log?.Invoke($"[presence] 信标登记桶 {bucket}（{RelayPresenceProtocol.SessionName(_deviceId, bucket)}）");
                }
                await Task.Delay(TickMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void EnsureBucket(long bucket)
    {
        lock (_gate)
        {
            for (int i = 0; i < _sockets.Count; i++)
            {
                if (_assignedBuckets[i] == bucket)
                {
                    return;
                }
            }
            long otherDesired = bucket == RelayPresenceProtocol.BucketOf(DateTimeOffset.UtcNow) ? bucket + 1 : bucket - 1;
            int pick = -1;
            long oldest = long.MaxValue;
            for (int i = 0; i < _sockets.Count; i++)
            {
                if (_assignedBuckets[i] == otherDesired)
                {
                    continue;
                }
                if (_assignedBuckets[i] < oldest)
                {
                    oldest = _assignedBuckets[i];
                    pick = i;
                }
            }
            if (pick < 0)
            {
                return;
            }
            _assignedBuckets[pick] = bucket;
            string session = RelayPresenceProtocol.SessionName(_deviceId, bucket);
            byte[] frame = RelayPresenceProtocol.BuildRegisterFrame(session, _deviceId);
            try
            {
                _sockets[pick].SendTo(frame, SocketFlags.None, RelayEndPoint);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException ex)
            {
                _log?.Invoke($"[presence] 信标登记发送失败: {ex.Message}");
            }
        }
    }

    private async Task ReceiveLoopAsync(int index, CancellationToken ct)
    {
        Socket socket = _sockets[index];
        byte[] buffer = new byte[2048];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                if (result.ReceivedBytes <= 0)
                {
                    continue;
                }
                if (result.RemoteEndPoint is not IPEndPoint source ||
                    !source.Address.Equals(RelayEndPoint.Address) || source.Port != RelayEndPoint.Port)
                {
                    continue;
                }
                var span = buffer.AsSpan(0, result.ReceivedBytes);
                if (span[0] == 0x03)
                {
                    // 中继登记状态应答，忽略。
                    continue;
                }
                if (!RelayPresenceProtocol.TryParsePayload(span, out byte type, out byte[] nonce, out long bucket) ||
                    type != RelayPresenceProtocol.TypePing)
                {
                    continue;
                }
                byte[] pong = RelayPresenceProtocol.BuildPayload(RelayPresenceProtocol.TypePong, nonce, bucket);
                string session = RelayPresenceProtocol.SessionName(_deviceId, bucket);
                byte[] frame = RelayPresenceProtocol.BuildDataFrame(session, pong);
                socket.SendTo(frame, SocketFlags.None, RelayEndPoint);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        lock (_gate)
        {
            foreach (Socket socket in _sockets)
            {
                try
                {
                    socket.Dispose();
                }
                catch
                {
                }
            }
        }
        foreach (Task task in _loops)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _cts.Dispose();
    }
}

/// <summary>单设备在线状态去抖/确认器：成功一次即在线，连续 N 次失败才离线，超过 TTL 未再确认则降级为未知。</summary>
public sealed class PresenceStabilizer
{
    private readonly int _offlineThreshold;
    private readonly TimeSpan _onlineTtl;

    public PresenceStabilizer(int offlineThreshold = 3, TimeSpan? onlineTtl = null)
    {
        _offlineThreshold = Math.Max(1, offlineThreshold);
        _onlineTtl = onlineTtl ?? TimeSpan.FromSeconds(15);
    }

    public int Failures { get; private set; }
    public DateTimeOffset? LastSuccess { get; private set; }
    public DateTimeOffset? LastProbe { get; private set; }
    public bool HasResult { get; private set; }
    public int OfflineThreshold => _offlineThreshold;
    public TimeSpan OnlineTtl => _onlineTtl;

    /// <summary>应用一次探测结果。currentOnline 为设备当前展示状态（用于判断是否 TTL 降级）。</summary>
    public PresenceChange OnProbe(bool online, DateTimeOffset now, bool currentOnline)
    {
        LastProbe = now;
        if (online)
        {
            Failures = 0;
            LastSuccess = now;
            HasResult = true;
            return PresenceChange.Online;
        }
        Failures++;
        if (Failures >= _offlineThreshold)
        {
            return PresenceChange.Offline;
        }
        if (currentOnline && LastSuccess is { } last && now - last > _onlineTtl)
        {
            return PresenceChange.Unknown;
        }
        return PresenceChange.None;
    }

    public void ConfirmOnline(DateTimeOffset now)
    {
        Failures = 0;
        LastSuccess = now;
        LastProbe = now;
        HasResult = true;
    }

    public void ConfirmOffline(DateTimeOffset now)
    {
        Failures = Math.Max(Failures, _offlineThreshold);
        LastProbe = now;
    }

    public bool IsStale(DateTimeOffset now) => LastSuccess is { } last && now - last > _onlineTtl;
}

public enum PresenceChange
{
    None,
    Online,
    Offline,
    Unknown,
}

/// <summary>在线探测结果：区分“目标确实无应答”和“中继/本机网络不可达（无法判定）”。</summary>
public enum PresenceProbeOutcome
{
    Unknown,
    Online,
    Offline,
}

/// <summary>控制端在线探测器：按目标设备复用探测 socket（避免中继端点索引泄漏），对当前时间桶发送 ping 并等待 pong。</summary>
public sealed class PresenceProbeClient : IAsyncDisposable
{
    private static readonly long RelayReachableFreshTicks = TimeSpan.FromSeconds(8).Ticks;

    private sealed class ProbeState
    {
        public required Socket Socket { get; init; }
        public required SemaphoreSlim Gate { get; init; }
        public long RegisteredBucket = long.MinValue;
        public long LastRelayReplyTicks;
    }

    private readonly ServerEndpoints _endpoints;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProbeState> _states = new(StringComparer.Ordinal);
    private int _disposed;

    public PresenceProbeClient(ServerEndpoints endpoints, Action<string>? log = null)
    {
        _endpoints = endpoints;
        _log = log;
    }

    public IPEndPoint RelayEndPoint => _endpoints.RelayEndPoint;

    private ProbeState GetState(string deviceId)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(deviceId, out ProbeState? state))
            {
                return state;
            }
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
            }
            catch
            {
            }
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            state = new ProbeState { Socket = socket, Gate = new SemaphoreSlim(1, 1) };
            _states[deviceId] = state;
            return state;
        }
    }

    /// <summary>探测目标设备是否在线：收到端到端 pong 返回 true；超时/无应答返回 false。</summary>
    public async Task<bool> ProbeAsync(string deviceId, TimeSpan timeout, CancellationToken ct = default)
        => await ProbeWithOutcomeAsync(deviceId, timeout, ct).ConfigureAwait(false) == PresenceProbeOutcome.Online;

    /// <summary>
    /// 探测目标设备并区分结果：收到 pong=Online；中继可达但目标无应答=Offline；中继不可达/无法确认=Unknown（避免中继或本机网络异常时误判设备离线）。
    /// </summary>
    public async Task<PresenceProbeOutcome> ProbeWithOutcomeAsync(string deviceId, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed != 0 || string.IsNullOrEmpty(deviceId))
        {
            return PresenceProbeOutcome.Unknown;
        }
        ProbeState state = GetState(deviceId);
        try
        {
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return PresenceProbeOutcome.Unknown;
        }
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            CancellationToken token = timeoutCts.Token;
            long deadlineTicks = DateTimeOffset.UtcNow.Ticks + timeout.Ticks;
            byte[] nonce = RandomNumberGenerator.GetBytes(RelayPresenceProtocol.NonceLength);
            long bucket = RelayPresenceProtocol.BucketOf(DateTimeOffset.UtcNow);
            EnsureRegistered(deviceId, state, bucket);
            byte[] payload = RelayPresenceProtocol.BuildPayload(RelayPresenceProtocol.TypePing, nonce, bucket);
            string session = RelayPresenceProtocol.SessionName(deviceId, bucket);
            byte[] frame = RelayPresenceProtocol.BuildDataFrame(session, payload);
            byte[] buffer = new byte[2048];
            while (!token.IsCancellationRequested && DateTimeOffset.UtcNow.Ticks < deadlineTicks)
            {
                long nowBucket = RelayPresenceProtocol.BucketOf(DateTimeOffset.UtcNow);
                if (nowBucket != bucket)
                {
                    bucket = nowBucket;
                    EnsureRegistered(deviceId, state, bucket);
                    payload = RelayPresenceProtocol.BuildPayload(RelayPresenceProtocol.TypePing, nonce, bucket);
                    session = RelayPresenceProtocol.SessionName(deviceId, bucket);
                    frame = RelayPresenceProtocol.BuildDataFrame(session, payload);
                }
                try
                {
                    state.Socket.SendTo(frame, SocketFlags.None, RelayEndPoint);
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                    return PresenceProbeOutcome.Unknown;
                }

                TimeSpan remaining = TimeSpan.FromTicks(Math.Max(0, deadlineTicks - DateTimeOffset.UtcNow.Ticks));
                TimeSpan slice = remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250);
                if (slice <= TimeSpan.Zero)
                {
                    break;
                }
                using var sliceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                sliceCts.CancelAfter(slice);
                try
                {
                    while (!sliceCts.IsCancellationRequested)
                    {
                        var result = await state.Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), sliceCts.Token).ConfigureAwait(false);
                        if (result.ReceivedBytes <= 0)
                        {
                            continue;
                        }
                        if (result.RemoteEndPoint is not IPEndPoint source ||
                            !source.Address.Equals(RelayEndPoint.Address) || source.Port != RelayEndPoint.Port)
                        {
                            continue;
                        }
                        Interlocked.Exchange(ref state.LastRelayReplyTicks, DateTimeOffset.UtcNow.Ticks);
                        var span = buffer.AsSpan(0, result.ReceivedBytes);
                        if (span[0] == 0x03)
                        {
                            // 中继登记状态（证明中继可达）
                            continue;
                        }
                        if (RelayPresenceProtocol.TryParsePayload(span, out byte type, out byte[] pongNonce, out long pongBucket) &&
                            type == RelayPresenceProtocol.TypePong &&
                            pongBucket == bucket &&
                            pongNonce.AsSpan().SequenceEqual(nonce))
                        {
                            return PresenceProbeOutcome.Online;
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 本片等待超时，继续重发 ping 或到总超时退出。
                }
            }
            long lastReply = Interlocked.Read(ref state.LastRelayReplyTicks);
            bool relayReachable = lastReply != 0 && DateTimeOffset.UtcNow.Ticks - lastReply <= RelayReachableFreshTicks;
            return relayReachable ? PresenceProbeOutcome.Offline : PresenceProbeOutcome.Unknown;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return PresenceProbeOutcome.Unknown;
        }
        catch (SocketException)
        {
            return PresenceProbeOutcome.Unknown;
        }
        finally
        {
            try
            {
                state.Gate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void EnsureRegistered(string deviceId, ProbeState state, long bucket)
    {
        if (state.RegisteredBucket == bucket)
        {
            return;
        }
        state.RegisteredBucket = bucket;
        string session = RelayPresenceProtocol.SessionName(deviceId, bucket);
        byte[] frame = RelayPresenceProtocol.BuildRegisterFrame(session, deviceId);
        try
        {
            state.Socket.SendTo(frame, SocketFlags.None, RelayEndPoint);
        }
        catch (SocketException ex)
        {
            _log?.Invoke($"[presence] 探测登记发送失败 device={deviceId}: {ex.Message}");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        lock (_gate)
        {
            foreach (ProbeState state in _states.Values)
            {
                try
                {
                    state.Socket.Dispose();
                }
                catch
                {
                }
                try
                {
                    state.Gate.Dispose();
                }
                catch
                {
                }
            }
            _states.Clear();
        }
        return ValueTask.CompletedTask;
    }
}
