using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace P2PRemote.Session.Presence;

/// <summary>
/// 客户端侧轻量在线状态协议（不改动任何服务端协议）：
/// 复用 {@link RelayServer} 既有的 0x01 注册 / 0x02 转发能力，在固定时间桶会话名上做 ping/pong 探测。
/// - 会话名 = ppr-presence-{deviceId}-{bucket}，bucket = 3 秒时间桶；旧时间桶自然淘汰，规避中继无法注销/旧侧残留问题。
/// - 被控端常驻信标登记当前桶与下一桶；控制端探测当前桶，未命中再探测下一桶（容忍时钟校准残差 ±1 桶）。
/// - 桶时间基准优先通过 Auth HTTP Date 校准（消除双机本地时钟偏差），校准失败时退回本地时钟。
/// - 探测报文 21 字节：magic "PPPR" + type(1=ping/2=pong) + nonce(8) + bucket(8)。
/// - 只有本次探测期内收到中继侧任何应答（0x03 登记回执或 pong）才判定“中继可达”；中继可达且无 pong 才判 Offline，
///   否则返回 Unknown（避免中继不可达/本机断网时把在线设备误判为离线）。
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

/// <summary>
/// 在线状态时间基准：优先用 Auth `GET /api/meta` 的 HTTP Date 响应头估算 server-now（消除双机时钟偏差），
/// 校准失败/超时按 5 秒节流重试，期间退退本地时钟。Date 头只有秒级精度，估算误差约 ±1 秒（含 RTT/2），
/// 由“登记/探测均覆盖当前桶+下一桶”的 ±3 秒余量吸收。
/// </summary>
public sealed class PresenceClock
{
    private static readonly TimeSpan CalibrateSuccessInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CalibrateRetryInterval = TimeSpan.FromSeconds(5);

    private readonly Func<DateTimeOffset> _localNow;
    private readonly SemaphoreSlim _calibrateGate = new(1, 1);
    private long _offsetTicks;
    private long _nextCalibrateAllowedTicks;
    private volatile bool _calibrated;

    public PresenceClock(Func<DateTimeOffset>? localNow = null)
    {
        _localNow = localNow ?? (() => DateTimeOffset.UtcNow);
    }

    public bool IsCalibrated => _calibrated;

    /// <summary>当前用于计算时间桶的 server-now（未校准时等于本地 UTC）。</summary>
    public DateTimeOffset Now => _localNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public async Task<bool> EnsureCalibratedAsync(ServerEndpoints endpoints, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_calibrated && Environment.TickCount64 < Volatile.Read(ref _nextCalibrateAllowedTicks))
        {
            return true;
        }
        if (!_calibrated && Environment.TickCount64 < Volatile.Read(ref _nextCalibrateAllowedTicks))
        {
            return false;
        }
        try
        {
            await _calibrateGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return _calibrated;
        }
        try
        {
            long nowTicks = Environment.TickCount64;
            if (_calibrated && nowTicks < Volatile.Read(ref _nextCalibrateAllowedTicks))
            {
                return true;
            }
            if (!_calibrated && nowTicks < Volatile.Read(ref _nextCalibrateAllowedTicks))
            {
                return false;
            }
            bool ok = await CalibrateCoreAsync(endpoints, timeout, ct).ConfigureAwait(false);
            Volatile.Write(ref _nextCalibrateAllowedTicks, Environment.TickCount64 +
                (long)(ok ? CalibrateSuccessInterval : CalibrateRetryInterval).TotalMilliseconds);
            return ok;
        }
        finally
        {
            _calibrateGate.Release();
        }
    }

    private async Task<bool> CalibrateCoreAsync(ServerEndpoints endpoints, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var http = new HttpClient { Timeout = timeout };
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{endpoints.AuthHost}:{endpoints.AuthPort}/api/meta");
            DateTimeOffset tSend = _localNow();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            DateTimeOffset tRecv = _localNow();
            DateTimeOffset? date = response.Headers.Date;
            if (date is null)
            {
                return _calibrated;
            }
            TimeSpan rtt = tRecv - tSend;
            if (rtt < TimeSpan.Zero || rtt > timeout)
            {
                rtt = TimeSpan.Zero;
            }
            // Date 头是秒级截断：取该秒中点，再补偿单向传输约 RTT/2。
            DateTimeOffset serverAtRecv = date.Value + TimeSpan.FromMilliseconds(500) + rtt / 2;
            long offsetTicks = (serverAtRecv - tRecv).Ticks;
            Interlocked.Exchange(ref _offsetTicks, offsetTicks);
            _calibrated = true;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return _calibrated;
        }
    }
}

/// <summary>单设备在线状态去抖/确认器：成功一次即在线，连续 N 次失败才离线，超过 TTL 未再确认则降级为未知。</summary>
public sealed class PresenceStabilizer
{
    private readonly int _offlineThreshold;
    private readonly TimeSpan _onlineTtl;
    private int _unknownStreak;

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

    /// <summary>应用一次“中继可达”的探测结果（true=收到 pong，false=中继可达但目标无应答）。</summary>
    public PresenceChange OnProbe(bool online, DateTimeOffset now, bool currentOnline)
    {
        LastProbe = now;
        if (online)
        {
            Failures = 0;
            _unknownStreak = 0;
            LastSuccess = now;
            HasResult = true;
            return PresenceChange.Online;
        }
        _unknownStreak = 0;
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

    /// <summary>
    /// 应用一次“中继不可达/无法判定”的探测结果：绝不累计失败/转离线；
    /// 连续 N 次无法判定（默认 2 次）或在线状态超过 TTL 时降级为 Unknown（检测中）。
    /// </summary>
    public PresenceChange OnProbeUnknown(DateTimeOffset now, bool currentlyOnline, bool currentlyKnown, int threshold = 2)
    {
        LastProbe = now;
        _unknownStreak++;
        if (!currentlyKnown)
        {
            return PresenceChange.None;
        }
        if (_unknownStreak >= Math.Max(1, threshold) || (currentlyOnline && IsStale(now)))
        {
            return PresenceChange.Unknown;
        }
        return PresenceChange.None;
    }

    public void ConfirmOnline(DateTimeOffset now)
    {
        Failures = 0;
        _unknownStreak = 0;
        LastSuccess = now;
        LastProbe = now;
        HasResult = true;
    }

    public void ConfirmOffline(DateTimeOffset now)
    {
        Failures = Math.Max(Failures, _offlineThreshold);
        _unknownStreak = 0;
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

/// <summary>
/// 被控端在线信标：常驻两个 UDP socket，按 3 秒时间桶（Auth Date 校准后的 server-now）向中继登记当前桶与下一桶，
/// 并对 ping 回应 pong。
/// </summary>
public sealed class PresenceBeacon : IAsyncDisposable
{
    private const int SocketCount = 2;
    private const int TickMs = 250;
    private readonly ServerEndpoints _endpoints;
    private readonly string _deviceId;
    private readonly Action<string>? _log;
    private readonly PresenceClock _clock;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<Socket> _sockets = new();
    private readonly List<long> _assignedBuckets = new();
    private readonly List<Task> _loops = new();
    private int _disposed;
    private int _started;
    private long _lastBucketLogged = long.MinValue;

    public PresenceBeacon(
        ServerEndpoints endpoints,
        string deviceId,
        Action<string>? log = null,
        Func<DateTimeOffset>? localNow = null)
    {
        _endpoints = endpoints;
        _deviceId = deviceId;
        _log = log;
        _clock = new PresenceClock(localNow);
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
    public bool ClockCalibrated => _clock.IsCalibrated;
    public TimeSpan ClockOffset => _clock.Offset;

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
            // 先校准 server-now 再登记，确保双机时间桶一致。
            bool calibrated = false;
            try
            {
                calibrated = await _clock.EnsureCalibratedAsync(_endpoints, TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            _log?.Invoke(calibrated
                ? $"[presence] 时间基准已校准（Auth Date，offset={_clock.Offset.TotalMilliseconds:F0}ms）"
                : "[presence] 时间基准未校准（Auth 不可达），暂用本地时钟");
            long nextRecalibrateTicks = Environment.TickCount64 + 30_000;
            while (!ct.IsCancellationRequested)
            {
                if (Environment.TickCount64 >= nextRecalibrateTicks)
                {
                    nextRecalibrateTicks = Environment.TickCount64 + 30_000;
                    _ = _clock.EnsureCalibratedAsync(_endpoints, TimeSpan.FromMilliseconds(800), ct);
                }
                long bucket = RelayPresenceProtocol.BucketOf(_clock.Now);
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
            long currentBucket = RelayPresenceProtocol.BucketOf(_clock.Now);
            long otherDesired = bucket == currentBucket ? bucket + 1 : bucket - 1;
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

/// <summary>在线探测结果：区分“目标确实无应答（中继可达）”和“中继/本机网络不可达（无法判定）”。</summary>
public enum PresenceProbeOutcome
{
    Unknown,
    Online,
    Offline,
}

/// <summary>
/// 控制端在线探测器：按目标设备复用两个探测 socket（当前桶 + 下一桶，容忍时钟校准残差 ±1 桶），
/// 每次探测都向中继发送登记以确认中继可达（收到 0x03 才认为可达），再 ping 当前桶/下一桶并等待 pong。
/// </summary>
public sealed class PresenceProbeClient : IAsyncDisposable
{
    private sealed class ProbeState
    {
        public required Socket CurrentSocket { get; init; }
        public required Socket NextSocket { get; init; }
        public required SemaphoreSlim Gate { get; init; }
        public long CurrentBucket = long.MinValue;
        public long NextBucket = long.MinValue;
    }

    private readonly ServerEndpoints _endpoints;
    private readonly PresenceClock _clock;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProbeState> _states = new(StringComparer.Ordinal);
    private int _disposed;

    public PresenceProbeClient(ServerEndpoints endpoints, Action<string>? log = null, Func<DateTimeOffset>? localNow = null)
    {
        _endpoints = endpoints;
        _log = log;
        _clock = new PresenceClock(localNow);
    }

    public IPEndPoint RelayEndPoint => _endpoints.RelayEndPoint;
    public bool ClockCalibrated => _clock.IsCalibrated;
    public TimeSpan ClockOffset => _clock.Offset;

    private ProbeState GetState(string deviceId)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(deviceId, out ProbeState? state))
            {
                return state;
            }
            Socket CreateSocket()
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
                return socket;
            }
            state = new ProbeState
            {
                CurrentSocket = CreateSocket(),
                NextSocket = CreateSocket(),
                Gate = new SemaphoreSlim(1, 1),
            };
            _states[deviceId] = state;
            return state;
        }
    }

    /// <summary>探测目标设备是否在线：收到端到端 pong 返回 true；超时/无应答返回 false。</summary>
    public async Task<bool> ProbeAsync(string deviceId, TimeSpan timeout, CancellationToken ct = default)
        => await ProbeWithOutcomeAsync(deviceId, timeout, ct).ConfigureAwait(false) == PresenceProbeOutcome.Online;

    /// <summary>
    /// 探测目标设备并区分结果：收到 pong=Online；本次探测期内确认中继可达但目标无应答=Offline；
    /// 中继不可达/无法确认=Unknown（绝不把中继不可达误判为设备离线）。
    /// 同时探测当前时间桶与下一时间桶，容忍 ±1 桶（约 3 秒）时钟基准残差。
    /// </summary>
    public async Task<PresenceProbeOutcome> ProbeWithOutcomeAsync(string deviceId, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed != 0 || string.IsNullOrEmpty(deviceId))
        {
            return PresenceProbeOutcome.Unknown;
        }
        try
        {
            TimeSpan calibrateTimeout = timeout < TimeSpan.FromMilliseconds(500) ? timeout : TimeSpan.FromMilliseconds(500);
            await _clock.EnsureCalibratedAsync(_endpoints, calibrateTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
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

        bool relayReplied = false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            CancellationToken token = timeoutCts.Token;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[] nonce = RandomNumberGenerator.GetBytes(RelayPresenceProtocol.NonceLength);
            long bucket = RelayPresenceProtocol.BucketOf(_clock.Now);

            // 清空上一轮遗留的排队报文（例如提前收到 pong 时未读走的 0x03），避免把旧回执误当本轮“中继可达”证据。
            DrainSocket(state.CurrentSocket);
            DrainSocket(state.NextSocket);

            // 每次探测都发送一次登记以获取中继 0x03 回执（确认中继可达）；下一桶仅在新桶时登记。
            EnsureRegistered(state.CurrentSocket, deviceId, bucket, ref state.CurrentBucket, alwaysSend: true);
            EnsureRegistered(state.NextSocket, deviceId, bucket + 1, ref state.NextBucket, alwaysSend: false);

            double totalMs = timeout.TotalMilliseconds;
            double phase1Ms = Math.Max(200, totalMs * 0.5);
            bool pong = await PingPhaseAsync(
                state.CurrentSocket, deviceId, bucket, nonce, phase1Ms, sw, token, ct, () => relayReplied = true).ConfigureAwait(false);
            if (pong)
            {
                return PresenceProbeOutcome.Online;
            }
            double remainingMs = totalMs - sw.Elapsed.TotalMilliseconds;
            if (remainingMs > 80 && !token.IsCancellationRequested)
            {
                // 若此时已跨桶，改用新当前桶对应的 socket 关系保持不变：NextSocket 原先登记的是 bucket+1；这里仍探 bucket+1。
                pong = await PingPhaseAsync(
                    state.NextSocket, deviceId, bucket + 1, nonce, remainingMs, sw, token, ct, () => relayReplied = true).ConfigureAwait(false);
                if (pong)
                {
                    return PresenceProbeOutcome.Online;
                }
            }
            return relayReplied ? PresenceProbeOutcome.Offline : PresenceProbeOutcome.Unknown;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return relayReplied ? PresenceProbeOutcome.Offline : PresenceProbeOutcome.Unknown;
        }
        catch (ObjectDisposedException)
        {
            return PresenceProbeOutcome.Unknown;
        }
        catch (SocketException)
        {
            return relayReplied ? PresenceProbeOutcome.Offline : PresenceProbeOutcome.Unknown;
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

    private static void DrainSocket(Socket socket)
    {
        byte[] buffer = new byte[2048];
        for (int i = 0; i < 64; i++)
        {
            try
            {
                if (socket.Available <= 0)
                {
                    break;
                }
                socket.Receive(buffer);
            }
            catch
            {
                break;
            }
        }
    }

    private void EnsureRegistered(Socket socket, string deviceId, long bucket, ref long trackedBucket, bool alwaysSend)
    {
        if (!alwaysSend && trackedBucket == bucket)
        {
            return;
        }
        trackedBucket = bucket;
        string session = RelayPresenceProtocol.SessionName(deviceId, bucket);
        byte[] frame = RelayPresenceProtocol.BuildRegisterFrame(session, deviceId);
        try
        {
            socket.SendTo(frame, SocketFlags.None, RelayEndPoint);
        }
        catch (SocketException ex)
        {
            _log?.Invoke($"[presence] 探测登记发送失败 device={deviceId}: {ex.Message}");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<bool> PingPhaseAsync(
        Socket socket,
        string deviceId,
        long bucket,
        byte[] nonce,
        double durationMs,
        System.Diagnostics.Stopwatch sw,
        CancellationToken token,
        CancellationToken outerCt,
        Action onRelayReply)
    {
        byte[] payload = RelayPresenceProtocol.BuildPayload(RelayPresenceProtocol.TypePing, nonce, bucket);
        string session = RelayPresenceProtocol.SessionName(deviceId, bucket);
        byte[] frame = RelayPresenceProtocol.BuildDataFrame(session, payload);
        byte[] buffer = new byte[2048];
        double endMs = sw.Elapsed.TotalMilliseconds + durationMs;
        while (!token.IsCancellationRequested && sw.Elapsed.TotalMilliseconds < endMs)
        {
            try
            {
                socket.SendTo(frame, SocketFlags.None, RelayEndPoint);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            double remain = endMs - sw.Elapsed.TotalMilliseconds;
            if (remain <= 0)
            {
                break;
            }
            int sliceMs = (int)Math.Min(200, Math.Max(20, remain));
            using var sliceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            sliceCts.CancelAfter(sliceMs);
            try
            {
                while (!sliceCts.IsCancellationRequested && sw.Elapsed.TotalMilliseconds < endMs)
                {
                    var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), sliceCts.Token).ConfigureAwait(false);
                    if (result.ReceivedBytes <= 0)
                    {
                        continue;
                    }
                    if (result.RemoteEndPoint is not IPEndPoint source ||
                        !source.Address.Equals(RelayEndPoint.Address) || source.Port != RelayEndPoint.Port)
                    {
                        continue;
                    }
                    onRelayReply();
                    var span = buffer.AsSpan(0, result.ReceivedBytes);
                    if (span[0] == 0x03)
                    {
                        // 中继登记回执：证明中继可达。
                        continue;
                    }
                    if (RelayPresenceProtocol.TryParsePayload(span, out byte type, out byte[] pongNonce, out long pongBucket) &&
                        type == RelayPresenceProtocol.TypePong &&
                        pongBucket == bucket &&
                        pongNonce.AsSpan().SequenceEqual(nonce))
                    {
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
            {
                // 分片/总超时，继续重发或由外层判超时。
            }
        }
        return false;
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
                foreach (Socket socket in new[] { state.CurrentSocket, state.NextSocket })
                {
                    try
                    {
                        socket.Dispose();
                    }
                    catch
                    {
                    }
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
