using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Lan;
using P2PRemote.Transport;

namespace P2PRemote.Session.Punch;

public sealed record PunchRegistration(IPEndPoint Observed, IPEndPoint Relay);

public sealed record PunchOffer(
    string Session,
    IPEndPoint? PeerEndPoint,
    IPEndPoint RelayEndPoint,
    bool IsInitiator,
    bool SameOwner,
    IPEndPoint? RelayTcpEndPoint = null)
{
    public bool Direct => PeerEndPoint is not null;
}

/// <summary>打洞服务返回 type:error 时抛出；<see cref="ServerError"/> 为服务端原始错误文本。</summary>
public sealed class PunchException : InvalidOperationException
{
    public PunchException(string message, string serverError) : base(message)
    {
        ServerError = serverError;
    }

    public string ServerError { get; }
}

/// <summary>
/// 打洞协调客户端（47.114.87.165 UDP 3478）。使用与应用共享的 <see cref="IDatagramLink"/>，
/// 这样服务端观察到的 NAT 映射就是后续 ARQ 使用的同一端口。
///
/// 服务端真实协议（每包一条 JSON，字段 snake_case）：
/// - 注册: {type:"register", device_id, device_secret} -> {type:"registered", your_ip, your_port} / {type:"error", error}
/// - 心跳: {type:"heartbeat", device_id} -> {type:"heartbeat_ack", online_devices[, need_register]}
/// - 发起: {type:"connect", device_id, dst_id[, ticket]} -> 发起方收 {type:"punch", session, same_owner, peer_ip, peer_port,
///         relay_host, relay_port, initiator:true}；被控方收 {type:"incoming", ... initiator:false}。
///   session 由服务端生成（32 位十六进制），中继与探测标签都使用该 session。
///   同账号 connect 免密；跨账号必须携带 ticket（Auth /api/device/authorize 换取），否则返回 error。
///   服务端不单独下发“打洞失败转中继”消息，relay_host/relay_port 随 punch/incoming 一并返回，由客户端探测失败后回退。
///
/// 本实现支持在同一 socket 上长期常驻：心跳与控制面按 5 秒周期持续发送（会话期间不停），
/// 收到 need_register 或心跳应答超时后按指数退避重注册（1s→2s…30s，避免触发服务端每分钟 30 次注册限速），
/// 并提供 unregister 报文（当前服务端忽略，留待服务端支持）。
/// 同时支持并发「等待入站 incoming」与「发起 connect」。
/// </summary>
public sealed class PunchClient : IAsyncDisposable
{
    private static byte[] ProbeMagic => "PPRB"u8.ToArray();
    private const int ProbeTagLength = 8;
    private const int RegisterRetryMs = 500;
    public const int HeartbeatIntervalMs = 5_000;
    private const int HeartbeatAckTimeoutIntervals = 3;
    private const int ReRegisterInitialBackoffMs = 1_000;
    private const int ReRegisterMaxBackoffMs = 30_000;
    private const int ReRegisterMinIntervalMs = 2_500;
    private static readonly TimeSpan IncomingOfferMaxAge = TimeSpan.FromSeconds(20);

    private readonly IDatagramLink _link;
    private readonly ServerEndpoints _endpoints;
    private readonly string _deviceId;
    private readonly string _deviceSecret;
    private readonly Action<string>? _log;
    private readonly string _diagRole;
    private readonly string? _diagSession;
    private readonly string _maskedDevice;
    private readonly Stopwatch _diagSw = Stopwatch.StartNew();
    private readonly Channel<IncomingOffer> _incoming = Channel.CreateUnbounded<IncomingOffer>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly SemaphoreSlim _outgoingGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readTask;
    private readonly Task _heartbeatTask;
    private TaskCompletionSource<bool> _probeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _probeTag;
    private IPEndPoint? _probePeerSource;
    private IPEndPoint? _serverRelayEndPoint;
    private IPEndPoint? _serverRelayTcpEndPoint;
    /// <summary>最近一次收到对端打洞探测包的真实来源地址（对称 NAT/端口变化时为对端那侧最新的有效映射）。</summary>
    public IPEndPoint? LastProbePeerSource
    {
        get
        {
            lock (_stateGate)
            {
                return _probePeerSource;
            }
        }
    }

    private volatile bool _heartbeatEnabled = true;
    private volatile bool _registered;
    private volatile bool _detached;
    private int _onlineDevices = -1;
    private int _disposed;
    private long _lastHeartbeatAckTicks;
    private long _lastRegisteredTicks;
    private int _consecutiveRegisterFailures;

    // 注册响应等待者（初始注册 / 手动注册）
    private TaskCompletionSource<bool>? _registerWaiter;
    private string? _registerError;

    // 主动 connect 等待者（串行）
    private TaskCompletionSource<PunchOffer>? _outgoingWaiter;

    // 重注册退避
    private int _reRegisterInFlight;
    private int _reRegisterBackoffMs = ReRegisterInitialBackoffMs;
    private long _nextReRegisterAllowedTicks;
    private string? _lastReRegisterReason;

    private sealed record IncomingOffer(DateTimeOffset ReceivedAt, PunchOffer Offer);

    public PunchClient(
        IDatagramLink link,
        ServerEndpoints endpoints,
        string deviceId,
        string deviceSecret,
        Action<string>? log = null,
        string? diagRole = null,
        string? diagSession = null)
    {
        _link = link;
        _endpoints = endpoints;
        _deviceId = deviceId;
        _deviceSecret = deviceSecret;
        _log = log;
        _diagRole = diagRole ?? "controller";
        _diagSession = diagSession;
        _maskedDevice = DiagnosticMask.DeviceId(deviceId);
        _link.RemoteEndPoint = endpoints.PunchEndPoint;
        _readTask = Task.Run(ReadLoopAsync);
        _heartbeatTask = Task.Run(HeartbeatLoopAsync);
    }

    public IPEndPoint? ObservedEndPoint { get; private set; }

    /// <summary>服务端在 punch/incoming 中下发的中继地址；尚未收到时为配置默认值。</summary>
    public IPEndPoint RelayEndPoint => _serverRelayEndPoint ?? _endpoints.RelayEndPoint;

    /// <summary>服务端下发的中继 TCP 地址（可选 relay_tcp_host/relay_tcp_port）；未下发时为 null（回退配置默认值）。</summary>
    public IPEndPoint? RelayTcpEndPoint => _serverRelayTcpEndPoint;

    /// <summary>最近一次 heartbeat_ack 中的在线设备数；-1 表示尚未收到。</summary>
    public int OnlineDevices => Volatile.Read(ref _onlineDevices);

    /// <summary>当前服务端是否已记录本设备注册（收到 registered 且未被判失效）。</summary>
    public bool IsRegistered => _registered;

    /// <summary>最近一次心跳应答时间（UTC）；尚未收到为 null。</summary>
    public DateTimeOffset? LastHeartbeatAckAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastHeartbeatAckTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public async Task<PunchRegistration> RegisterAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateGate)
        {
            _registerWaiter = waiter;
            _registerError = null;
        }
        try
        {
            while (true)
            {
                await SendRegisterAsync(timeout.Token).ConfigureAwait(false);
                Task finished = await Task.WhenAny(waiter.Task, Task.Delay(RegisterRetryMs, timeout.Token)).ConfigureAwait(false);
                if (finished == waiter.Task)
                {
                    bool ok = await waiter.Task.ConfigureAwait(false);
                    if (!ok)
                    {
                        string error = _registerError ?? "未知错误";
                        throw new PunchException($"打洞注册失败: {error}", error);
                    }
                    IPEndPoint observed = ObservedEndPoint ?? throw new InvalidDataException("注册响应缺少有效 your_ip/your_port");
                    return new PunchRegistration(observed, RelayEndPoint);
                }
                if (timeout.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待打洞服务 registered 响应超时");
        }
        finally
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_registerWaiter, waiter))
                {
                    _registerWaiter = null;
                }
            }
        }
        throw new TimeoutException("等待打洞服务 registered 响应超时");
    }

    /// <summary>主动发起方（免密路径）：同账号直接 connect，跨账号由服务端拒绝并抛出 <see cref="PunchException"/>。</summary>
    public Task<PunchOffer> RequestPunchAsync(string targetDeviceId, TimeSpan timeout, CancellationToken ct = default)
        => RequestPunchAsync(targetDeviceId, timeout, ticket: null, ct);

    /// <summary>
    /// 主动发起方：请求与目标设备打洞，等待服务端下发的 session 与对端/中继地址。
    /// ticket 非空时随 connect 携带，用于跨账号授权（同账号可传 null）。
    /// 并发调用会串行化，互不干扰。
    /// </summary>
    public async Task<PunchOffer> RequestPunchAsync(string targetDeviceId, TimeSpan timeout, string? ticket, CancellationToken ct = default)
    {
        await _outgoingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            var waiter = new TaskCompletionSource<PunchOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateGate)
            {
                _outgoingWaiter = waiter;
            }
            try
            {
                var request = new Dictionary<string, object?>
                {
                    ["type"] = "connect",
                    ["device_id"] = _deviceId,
                    ["dst_id"] = targetDeviceId,
                };
                if (!string.IsNullOrWhiteSpace(ticket))
                {
                    request["ticket"] = ticket.Trim();
                }
                // 注意：服务端每次 connect 都会生成新 session 并通知双方，丢包时不自动重发，避免产生多个会话。
                await SendJsonAsync(request, timeoutCts.Token).ConfigureAwait(false);
                try
                {
                    return await waiter.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("等待打洞服务 punch 响应超时");
                }
            }
            finally
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_outgoingWaiter, waiter))
                    {
                        _outgoingWaiter = null;
                    }
                }
            }
        }
        finally
        {
            _outgoingGate.Release();
        }
    }

    /// <summary>被控方：等待服务端下发 incoming 打洞指令（对端主动发起后推送）。</summary>
    public async Task<PunchOffer> WaitPunchAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                IncomingOffer item = await _incoming.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                // 丢弃过期 offer（例如被控端正忙/会话刚结束时残留的旧协调请求）。
                if (DateTimeOffset.UtcNow - item.ReceivedAt > IncomingOfferMaxAge)
                {
                    continue;
                }
                return item.Offer;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待对端 incoming 打洞指令超时");
        }
        catch (ChannelClosedException)
        {
            throw new TimeoutException("等待对端 incoming 打洞指令超时");
        }
    }

    private PunchOffer ParseOffer(JsonElement root, bool fallbackInitiator)
    {
        string? session = GetString(root, "session");
        if (string.IsNullOrEmpty(session))
        {
            throw new InvalidDataException("打洞响应缺少 session");
        }
        string? peerIpText = GetString(root, "peer_ip");
        int? peerPort = GetInt(root, "peer_port");
        if (peerIpText is null || peerPort is null || !IPAddress.TryParse(peerIpText, out var peerIp))
        {
            throw new InvalidDataException("打洞响应缺少有效 peer_ip/peer_port");
        }
        var peer = new IPEndPoint(peerIp, peerPort.Value);

        IPEndPoint relay = _endpoints.RelayEndPoint;
        string? relayHost = GetString(root, "relay_host");
        int? relayPort = GetInt(root, "relay_port");
        bool relayFromServer = false;
        if (relayHost is not null && relayPort is int rp && IPAddress.TryParse(relayHost, out var relayIp))
        {
            relay = new IPEndPoint(relayIp, rp);
            relayFromServer = true;
        }
        if (relayFromServer && relayHost == ServerEndpoints.LegacyRelayHost)
        {
            // 打洞服务器未配置 P2P_RELAY_PUBLIC_HOST 时默认下发已停用的 8.163.29.60（frp 中继已下线、实测无响应）。
            // 忽略该遗留地址回退到配置默认（47.114.87.165:63187），否则两侧都在死中继上注册、永远无法会合。
            relay = _endpoints.RelayEndPoint;
            DiagnosticLog.Write(_diagRole, "punch_relay_legacy_overridden", _diagSession, null,
                ("server_relay", $"{relayHost}:{relayPort}"),
                ("fallback_relay", relay.ToString()),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            _log?.Invoke($"[punch] 服务端下发遗留中继地址 {relayHost}:{relayPort}（已停用），回退 {_endpoints.RelayEndPoint}");
        }
        _serverRelayEndPoint = relay;

        IPEndPoint? relayTcp = null;
        string? relayTcpHost = GetString(root, "relay_tcp_host");
        int? relayTcpPort = GetInt(root, "relay_tcp_port");
        if (relayTcpHost is not null && relayTcpPort is int rtp && IPAddress.TryParse(relayTcpHost, out var relayTcpIp))
        {
            relayTcp = new IPEndPoint(relayTcpIp, rtp);
        }
        _serverRelayTcpEndPoint = relayTcp;

        bool sameOwner = root.TryGetProperty("same_owner", out var so) && so.ValueKind == JsonValueKind.True;
        bool isInitiator = fallbackInitiator;
        if (root.TryGetProperty("initiator", out var ini) &&
            (ini.ValueKind == JsonValueKind.True || ini.ValueKind == JsonValueKind.False))
        {
            isInitiator = ini.GetBoolean();
        }
        return new PunchOffer(session, peer, relay, isInitiator, sameOwner, relayTcp);
    }

    /// <summary>
    /// 在共享链路上向对端地址发送打洞探测包（PPRB + 8 字节会话标签），
    /// 收到对端同标签探测包即认为 NAT 穿透成功。该探测格式为客户端之间约定，服务端不参与。
    /// 不改变控制面默认目标（控制面/心跳始终保持指向打洞服务器）。
    /// </summary>
    public async Task<bool> ProbeAsync(IPEndPoint peer, byte[] sessionTag, TimeSpan timeout, CancellationToken ct = default)
        => await ProbeAsync(new[] { peer }, sessionTag, timeout, ct).ConfigureAwait(false);

    /// <summary>
    /// 多目标打洞探测：对每个候选端点轮流发送探测包（PPRB + 会话标签），
    /// 任一候选命中（收到对端同标签探测包）即算穿透成功。
    /// 候选 = 对端注册端点 + 端口预测扫描（对称 NAT 的映射端口通常紧邻其朝打洞服务器的分配）。
    /// </summary>
    public async Task<bool> ProbeAsync(IReadOnlyList<IPEndPoint> targets, byte[] sessionTag, TimeSpan timeout, CancellationToken ct = default)
    {
        if (targets is null || targets.Count == 0)
        {
            throw new ArgumentException("探测目标不能为空", nameof(targets));
        }
        if (sessionTag.Length != ProbeTagLength)
        {
            throw new ArgumentException("会话标签必须为 8 字节", nameof(sessionTag));
        }
        var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateGate)
        {
            _probeSeen = seen;
            _probeTag = sessionTag.ToArray();
            _probePeerSource = null;
        }

        byte[] probe = new byte[ProbeMagic.Length + ProbeTagLength];
        ProbeMagic.CopyTo(probe, 0);
        sessionTag.CopyTo(probe, ProbeMagic.Length);

        bool directSend = _link is UdpMuxLink;
        if (!directSend)
        {
            // 兼容测试/独立 UdpDatagramLink：临时切换目标，结束后恢复打洞服务地址。
            _link.RemoteEndPoint = targets[0];
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        int targetIndex = 0;
        try
        {
            while (!seen.Task.IsCompleted && !timeoutCts.IsCancellationRequested)
            {
                if (directSend)
                {
                    var mux = (UdpMuxLink)_link;
                    // 每轮把全部候选端点各打一发（多候选轮询保证端口扫描在窗口内均匀覆盖）。
                    for (int i = 0; i < targets.Count && !seen.Task.IsCompleted; i++)
                    {
                        await mux.SendToAsync(targets[i], probe, timeoutCts.Token).ConfigureAwait(false);
                    }
                    IPEndPoint? learned;
                    lock (_stateGate)
                    {
                        learned = _probePeerSource;
                    }
                    if (learned is not null && !targets.Contains(learned))
                    {
                        // 收到对端探测包后，改向它的真实来源地址继续打，帮助对侧 NAT 放行入向包。
                        await mux.SendToAsync(learned, probe, timeoutCts.Token).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _link.SendAsync(probe, timeoutCts.Token).ConfigureAwait(false);
                }
                targetIndex++;
                var delay = Task.Delay(80, timeoutCts.Token);
                var winner = await Task.WhenAny(seen.Task, delay).ConfigureAwait(false);
                if (winner == seen.Task)
                {
                    break;
                }
                if (timeoutCts.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (!directSend && !_detached)
            {
                _link.RemoteEndPoint = _endpoints.PunchEndPoint;
            }
        }
        return seen.Task.IsCompletedSuccessfully;
    }

    /// <summary>移交底层链路给 ARQ/中继层：停止打洞收发循环与心跳，不释放链路。</summary>
    public async Task DetachLinkAsync()
    {
        if (_detached)
        {
            return;
        }
        _detached = true;
        _heartbeatEnabled = false;
        _registered = false;
        _cts.Cancel();
        foreach (var task in new[] { _readTask, _heartbeatTask })
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>发送 unregister 报文通知服务端立即下线（当前线上服务端尚未实现该消息，会被忽略；不抛异常）。</summary>
    public async Task SendUnregisterAsync()
    {
        if (_detached)
        {
            return;
        }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            cts.CancelAfter(TimeSpan.FromMilliseconds(600));
            var message = new Dictionary<string, object?>
            {
                ["type"] = "unregister",
                ["device_id"] = _deviceId,
            };
            for (int i = 0; i < 2; i++)
            {
                await SendJsonAsync(message, cts.Token).ConfigureAwait(false);
                await Task.Delay(40, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[punch] 发送 unregister 失败（已忽略）: {ex.Message}");
        }
    }

    private Task SendRegisterAsync(CancellationToken ct) => SendJsonAsync(new Dictionary<string, object?>
    {
        ["type"] = "register",
        ["device_id"] = _deviceId,
        ["device_secret"] = _deviceSecret,
    }, ct);

    private async Task SendJsonAsync(Dictionary<string, object?> message, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        try
        {
            await _link.SendAsync(payload, ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// 心跳应答超时或服务端提示 need_register 时按指数退避重注册；
    /// 同一时刻只允许一个后台重注册，且两次重注册间隔不低于退避/最小间隔，避免触发服务端注册限速。
    /// </summary>
    private void ScheduleReRegister(string reason)
    {
        if (_detached || _disposed != 0 || !_heartbeatEnabled)
        {
            return;
        }
        long now = Environment.TickCount64;
        int backoff;
        lock (_stateGate)
        {
            if (_reRegisterInFlight != 0)
            {
                return;
            }
            if (now < _nextReRegisterAllowedTicks)
            {
                return;
            }
            backoff = _reRegisterBackoffMs;
            _reRegisterInFlight = 1;
            _nextReRegisterAllowedTicks = now + Math.Max(backoff, ReRegisterMinIntervalMs);
            _reRegisterBackoffMs = Math.Min(backoff * 2, ReRegisterMaxBackoffMs);
            _lastReRegisterReason = reason;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                DiagnosticLog.Write(_diagRole, "punch_re_register_scheduled", _diagSession, null,
                    ("device", _maskedDevice),
                    ("reason", DiagnosticMask.SafeText(reason)),
                    ("backoff_ms", backoff));
                await Task.Delay(backoff, _cts.Token).ConfigureAwait(false);
                _log?.Invoke($"[punch] 触发重注册（{reason}），退避 {backoff}ms device={_deviceId}");
                await SendRegisterAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[punch] 重注册发送异常: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _reRegisterInFlight, 0);
            }
        });
    }

    private void ResetReRegisterBackoff()
    {
        lock (_stateGate)
        {
            _reRegisterBackoffMs = ReRegisterInitialBackoffMs;
            _consecutiveRegisterFailures = 0;
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested && _heartbeatEnabled)
            {
                await Task.Delay(HeartbeatIntervalMs, _cts.Token).ConfigureAwait(false);
                if (!_heartbeatEnabled)
                {
                    break;
                }
                if (!_registered)
                {
                    // 尚未注册成功（例如服务端曾拒绝/重启）；按退避补一次注册。
                    ScheduleReRegister("尚未注册");
                    continue;
                }
                await SendJsonAsync(new Dictionary<string, object?>
                {
                    ["type"] = "heartbeat",
                    ["device_id"] = _deviceId,
                }, _cts.Token).ConfigureAwait(false);

                long lastAck = Interlocked.Read(ref _lastHeartbeatAckTicks);
                long ackTimeoutTicks = TimeSpan.FromMilliseconds(HeartbeatIntervalMs * HeartbeatAckTimeoutIntervals).Ticks;
                long nowTicks = DateTimeOffset.UtcNow.Ticks;
                if (lastAck != 0 && nowTicks - lastAck > ackTimeoutTicks)
                {
                    ScheduleReRegister("心跳应答超时");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var dg in _link.Incoming.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                var span = dg.Data.Span;
                if (span.Length == ProbeMagic.Length + ProbeTagLength && span[..ProbeMagic.Length].SequenceEqual(ProbeMagic))
                {
                    TaskCompletionSource<bool>? seen;
                    lock (_stateGate)
                    {
                        seen = _probeSeen;
                        var tag = _probeTag;
                        if (tag is null || !span.Slice(ProbeMagic.Length, ProbeTagLength).SequenceEqual(tag))
                        {
                            seen = null;
                        }
                        if (seen is not null && dg.Source is IPEndPoint probeSource)
                        {
                            // 记录对端探测包的真实来源地址：NAT 打洞以"谁收到你的包、就往它的真实来源回"为准。
                            _probePeerSource = probeSource;
                        }
                    }
                    seen?.TrySetResult(true);
                    continue;
                }
                if (span.Length == 0 || span[0] != (byte)'{')
                {
                    continue;
                }
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(dg.Data);
                }
                catch (JsonException)
                {
                    continue;
                }

                var root = doc.RootElement;
                string type = GetType(root);
                if (type == "heartbeat_ack")
                {
                    using (doc)
                    {
                        if (root.TryGetProperty("online_devices", out var onlineEl) && onlineEl.TryGetInt32(out int online))
                        {
                            Volatile.Write(ref _onlineDevices, online);
                        }
                        Interlocked.Exchange(ref _lastHeartbeatAckTicks, DateTimeOffset.UtcNow.Ticks);
                        bool needRegister = root.TryGetProperty("need_register", out var nr) && nr.ValueKind == JsonValueKind.True;
                        if (needRegister)
                        {
                            // 被服务端判定未注册（例如服务端重启或端点来源冲突）：退避重注册。
                            _registered = false;
                            ScheduleReRegister("heartbeat need_register");
                        }
                        else
                        {
                            _registered = true;
                            ResetReRegisterBackoff();
                        }
                    }
                    continue;
                }
                using (doc)
                {
                    if (type == "registered")
                    {
                        string? host = GetString(root, "your_ip");
                        int? port = GetInt(root, "your_port");
                        if (host is not null && port is not null && IPAddress.TryParse(host, out var ip))
                        {
                            ObservedEndPoint = new IPEndPoint(ip, port.Value);
                        }
                        ObservedEndPoint ??= dg.Source as IPEndPoint;
                        _registered = true;
                        Interlocked.Exchange(ref _lastRegisteredTicks, DateTimeOffset.UtcNow.Ticks);
                        Interlocked.Exchange(ref _lastHeartbeatAckTicks, DateTimeOffset.UtcNow.Ticks);
                        ResetReRegisterBackoff();
                        DiagnosticLog.Write(_diagRole, "punch_registered", _diagSession, null,
                            ("device", _maskedDevice),
                            ("observed", ObservedEndPoint?.ToString() ?? "-"),
                            ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                        TaskCompletionSource<bool>? waiter;
                        lock (_stateGate)
                        {
                            waiter = _registerWaiter;
                        }
                        waiter?.TrySetResult(true);
                        continue;
                    }
                    if (type == "error")
                    {
                        string error = GetString(root, "error") ?? "未知错误";
                        TaskCompletionSource<bool>? registerWaiter;
                        TaskCompletionSource<PunchOffer>? outgoing;
                        lock (_stateGate)
                        {
                            registerWaiter = _registerWaiter;
                            _registerError = error;
                            outgoing = _outgoingWaiter;
                        }
                        DiagnosticLog.Write(_diagRole, "punch_error_recv", _diagSession,
                            error.Contains("目标设备不在线", StringComparison.Ordinal) ? DiagnosticCodes.PunchTargetOffline
                            : error.Contains("频繁", StringComparison.Ordinal) ? DiagnosticCodes.PunchRateLimited
                            : error.Contains("凭证", StringComparison.Ordinal) ? DiagnosticCodes.PunchRegisterRejected
                            : error.Contains("授权", StringComparison.Ordinal) ? DiagnosticCodes.AuthRejected
                            : DiagnosticCodes.PunchError,
                            ("device", _maskedDevice),
                            ("error", DiagnosticMask.SafeText(error)),
                            ("context", registerWaiter is not null ? "register" : outgoing is not null ? "request" : "background"),
                            ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                        if (registerWaiter is not null)
                        {
                            registerWaiter.TrySetResult(false);
                        }
                        else if (outgoing is not null)
                        {
                            outgoing.TrySetException(new PunchException(error, error));
                        }
                        else
                        {
                            lock (_stateGate)
                            {
                                _consecutiveRegisterFailures++;
                            }
                            _registered = false;
                            _log?.Invoke($"[punch] 服务端返回错误: {error}");
                            if (error.Contains("频繁", StringComparison.Ordinal))
                            {
                                // 被限速时放宽退避，避免继续触发限速。
                                lock (_stateGate)
                                {
                                    _reRegisterBackoffMs = Math.Min(Math.Max(_reRegisterBackoffMs, 5_000), ReRegisterMaxBackoffMs);
                                }
                            }
                            ScheduleReRegister($"error: {error}");
                        }
                        continue;
                    }
                    if (type is "incoming" or "punch")
                    {
                        PunchOffer offer;
                        try
                        {
                            bool fallbackInitiator = type == "punch";
                            offer = ParseOffer(root, fallbackInitiator);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or JsonException)
                        {
                            _log?.Invoke($"[punch] 忽略无法解析的 {type} 报文: {ex.Message}");
                            continue;
                        }
                        if (offer.IsInitiator && type == "punch")
                        {
                            TaskCompletionSource<PunchOffer>? outgoing;
                            lock (_stateGate)
                            {
                                outgoing = _outgoingWaiter;
                            }
                            if (outgoing is not null)
                            {
                                outgoing.TrySetResult(offer);
                            }
                            else
                            {
                                _log?.Invoke($"[punch] 收到未匹配的 punch 响应，已忽略 session={offer.Session}");
                            }
                        }
                        else
                        {
                            _incoming.Writer.TryWrite(new IncomingOffer(DateTimeOffset.UtcNow, offer));
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _incoming.Writer.TryComplete();
            TaskCompletionSource<bool>? registerWaiter;
            TaskCompletionSource<PunchOffer>? outgoing;
            lock (_stateGate)
            {
                registerWaiter = _registerWaiter;
                _registerWaiter = null;
                outgoing = _outgoingWaiter;
                _outgoingWaiter = null;
            }
            registerWaiter?.TrySetResult(false);
            outgoing?.TrySetException(new PunchException("打洞连接已关闭", "打洞连接已关闭"));
            TaskCompletionSource<bool>? seen;
            lock (_stateGate)
            {
                seen = _probeSeen;
            }
            seen?.TrySetCanceled();
        }
    }

    private static string GetType(JsonElement root) =>
        root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty;

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _heartbeatEnabled = false;
        if (!_detached)
        {
            await SendUnregisterAsync().ConfigureAwait(false);
        }
        _cts.Cancel();
        foreach (var task in new[] { _readTask, _heartbeatTask })
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (!_detached)
        {
            await _link.DisposeAsync().ConfigureAwait(false);
        }
        _incoming.Writer.TryComplete();
        TaskCompletionSource<bool>? seen;
        lock (_stateGate)
        {
            seen = _probeSeen;
        }
        seen?.TrySetCanceled();
        _outgoingGate.Dispose();
        _cts.Dispose();
    }
}
