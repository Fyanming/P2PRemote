using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;

namespace P2PRemote.Session;

/// <summary>跨账号连接授权失败的分类，供调用方区分密码错误、限速锁定、票据被拒与服务不可用。</summary>
public enum ConnectionAuthorizationFailure
{
    /// <summary>未提供连接密码，但目标为跨账号设备（服务端要求票据）。</summary>
    PasswordRequired,

    /// <summary>设备码或连接密码错误（HTTP 401）。</summary>
    InvalidCredentials,

    /// <summary>触发失败锁定或来源限速（HTTP 429），可参考 RetryAfterSeconds 后重试。</summary>
    RateLimited,

    /// <summary>票据被 Punch 拒绝（无效/已过期/重放）或授权请求参数被拒。</summary>
    Rejected,

    /// <summary>Auth 服务超时/不可达，或 Punch 回调授权校验服务不可用。</summary>
    AuthUnavailable,
}

/// <summary>跨账号连接授权失败时抛出，包含明确错误分类、HTTP 状态码与 Retry-After 秒数。</summary>
public sealed class ConnectionAuthorizationException : InvalidOperationException
{
    public ConnectionAuthorizationException(
        ConnectionAuthorizationFailure failure,
        string message,
        int httpStatus = 0,
        int? retryAfterSeconds = null,
        string? serverError = null)
        : base(message)
    {
        Failure = failure;
        HttpStatus = httpStatus;
        RetryAfterSeconds = retryAfterSeconds;
        ServerError = serverError;
    }

    public ConnectionAuthorizationFailure Failure { get; }
    public int HttpStatus { get; }
    public int? RetryAfterSeconds { get; }
    public string? ServerError { get; }
}

/// <summary>中继传输优先级：UdpFirst（默认，实测 TCP 中继 63188 不可用，TCP 会白白耗 5s 预算并推迟对端会合）；UdpOnly 与旧行为完全一致。</summary>
public enum RelayTransportPreference
{
    /// <summary>先尝试 UDP 中继，失败回退 TCP 中继（默认）。</summary>
    UdpFirst,

    /// <summary>先尝试 TCP 中继（连接+就绪共享一个短预算），失败回退 UDP 中继。</summary>
    TcpFirst,

    /// <summary>只尝试 TCP 中继。</summary>
    TcpOnly,

    /// <summary>只尝试 UDP 中继（与历史行为一致）。</summary>
    UdpOnly,
}

/// <summary>
/// 会话连接建立：选路 LAN Direct &gt; WAN Direct &gt; Relay。
/// 单 UDP socket 统一承载 Punch 注册/心跳/探测、LAN 发现（UDP 47820 广播+组播 TTL=1）、
/// 直连 ARQ 与中继数据；LAN 发现窗口 800ms、LAN 建链 1200ms、发现缓存 10 分钟。
/// LAN 设备先校验 Ed25519 公钥（服务端注册值优先，否则 TOFU 固定）；被拒/忙/公钥不一致不回退 WAN/中继。
/// WAN 路径保持原有流程：打洞直连优先，探测或 ARQ 握手失败回退中继；跨账号自动取票并在票据被拒时重取一次。
/// </summary>
public sealed class ConnectionNegotiator : IAsyncDisposable
{
    /// <summary>WAN 直连/中继 ARQ 握手的独立预算（与 LAN accept/Auth、Ask 确认、首帧预算分离）。</summary>
    private const int ArqHandshakeTimeoutMs = LanConstants.ArqHandshakeTimeoutMs;
    private const int DirectHandshakeTimeoutMs = ArqHandshakeTimeoutMs;
    /// <summary>
    /// UDP 中继就绪预算。中继要求两侧都在同一 session 上登记（0x03 ready=2）才算就绪，
    /// 对端（被控端）要先走完 打洞探测(3s)→直连ARQ(5s)→TCP中继回退(5s) 才开始注册 UDP 中继（旧版本 TcpFirst 约 13s），
    /// 预算必须覆盖两侧到达的时间差，否则两侧在时间窗上错过、双双失败。
    /// </summary>
    private const int RelayReadyTimeoutMs = 25_000;

    /// <summary>TCP 中继尝试总预算（连接 + 信令就绪共享；ARQ 握手仍用独立 5s 预算），失败回退 UDP。</summary>
    private const int TcpRelayAttemptTimeoutMs = 5_000;
    private static readonly TimeSpan PunchRequestTimeout = TimeSpan.FromSeconds(8);
    private const string CrossAccountTicketRequiredError = "跨账号连接需要设备密码授权票据";
    private const string TicketRejectedError = "连接授权无效或已过期";
    private const string AuthServiceUnavailableError = "授权服务暂不可用";

    private readonly ServerEndpoints _endpoints;
    private readonly TransportOptions _transportOptions;
    private readonly TransportOptions _directTransportOptions;
    private readonly TransportOptions _arqHandshakeOptions;
    private readonly Action<string>? _log;
    private readonly LanDirectOptions? _lan;
    private readonly Action<ConnectionProgress>? _onProgress;
    private readonly RelayTransportPreference _relayTransportPreference;
    /// <summary>中继路径开关：默认 false（frps 出口带宽受限，打洞失败直接报错不回退中继）；true 时保持 LAN>WAN>Relay 回退。</summary>
    private readonly bool _relayEnabled;
    private long _progressSequence;
    private bool _hostBusy;
    private string _diagRole = "controller";
    private string _diagSession = string.Empty;
    private readonly Stopwatch _diagSw = new();

    private void BeginDiag(string role)
    {
        _diagRole = role;
        _diagSession = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        _diagSw.Restart();
    }

    private void Diag(string eventName, string? code = null, params (string Key, object? Value)[] fields) =>
        DiagnosticLog.Write(_diagRole, eventName, _diagSession, code, fields);

    private void DiagStage(string stage, string code, Exception ex) =>
        DiagnosticLog.Write(_diagRole, stage, _diagSession, code,
            ("error_type", ex.GetType().Name),
            ("message", DiagnosticMask.SafeText(ex.Message)),
            ("elapsed_ms", _diagSw.ElapsedMilliseconds));

    /// <summary>最近一次连接/接受时服务端下发的同账号标记（同账号免密=true，跨账号授权=false），未知为 null。</summary>
    public bool? LastSameOwner { get; private set; }

    /// <summary>最近一次成功建立连接的实际路径：lan / direct / relay。</summary>
    public string? LastPath { get; private set; }

    /// <summary>最近一次成功建立连接的类型化路径（供 UI 与等待状态机使用，未知为 Unknown）。</summary>
    public ConnectionPath LastPathKind { get; private set; } = ConnectionPath.Unknown;

    /// <summary>最近一次成功建立连接时中继使用的传输：tcp / udp；非中继路径或未知为 null。</summary>
    public string? LastRelayTransport { get; private set; }

    /// <summary>最近一次连接的认证方式：LAN 为 token/password；WAN 为 same_owner/ticket。</summary>
    public string? LastAuthMode { get; private set; }

    /// <summary>LAN 直连时已知的控制端设备码；WAN 打洞协议不下发该字段，保持 null。</summary>
    public string? LastControllerDeviceId { get; private set; }

    /// <summary>最近一次连接的对端端点（LAN 直连地址或打洞对端地址）；中继回退时仍为对端端点（如有）。</summary>
    public IPEndPoint? LastPeerEndPoint { get; private set; }

    public ConnectionNegotiator(
        ServerEndpoints? endpoints = null,
        TransportOptions? transportOptions = null,
        Action<string>? log = null,
        LanDirectOptions? lan = null,
        Action<ConnectionProgress>? onProgress = null,
        RelayTransportPreference relayTransportPreference = RelayTransportPreference.UdpFirst,
        bool relayEnabled = false)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        _transportOptions = transportOptions ?? new TransportOptions();
        _arqHandshakeOptions = WithConnectTimeout(_transportOptions, ArqHandshakeTimeoutMs);
        _directTransportOptions = WithConnectTimeout(_transportOptions, DirectHandshakeTimeoutMs);
        _log = log;
        _lan = lan;
        _onProgress = onProgress;
        _relayTransportPreference = relayTransportPreference;
        _relayEnabled = relayEnabled;
    }

    /// <summary>发出类型化进度（协商线程同步回调）；回调必须快速返回，异常仅记日志且不影响建连。</summary>
    private void ReportProgress(ConnectionStage stage, ConnectionPath candidatePath, string detail)
    {
        Action<ConnectionProgress>? callback = _onProgress;
        if (callback is null)
        {
            return;
        }
        long sequence = Interlocked.Increment(ref _progressSequence);
        try
        {
            callback(new ConnectionProgress(sequence, stage, candidatePath, ConfirmedPath: null, detail));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[negotiate] 连接进度回调异常已忽略: {ex.Message}");
        }
    }

    /// <summary>主动发起到目标设备（9 位设备码）的连接，免密路径（同账号或服务端不要求票据的场景）。</summary>
    public Task<ArqConnection> ConnectAsync(string deviceId, string deviceSecret, string targetDeviceId, CancellationToken ct = default)
        => ConnectAsync(deviceId, deviceSecret, targetDeviceId, connectionPassword: null, ct);

    /// <summary>
    /// 主动发起到目标设备（9 位设备码）的连接。
    /// connectionPassword 非空视为跨账号“设备码 + 密码”授权：LAN 路径使用 password 准入，
    /// WAN 路径先取票再在 connect 携带 ticket；票据被拒/过期时自动重新取票重试一次；null/空保持同账号免密路径。
    /// </summary>
    public async Task<ArqConnection> ConnectAsync(
        string deviceId,
        string deviceSecret,
        string targetDeviceId,
        string? connectionPassword,
        CancellationToken ct = default)
    {
        LastPath = null;
        LastPathKind = ConnectionPath.Unknown;
        LastAuthMode = null;
        LastControllerDeviceId = null;
        LastPeerEndPoint = null;
        LastSameOwner = null;
        LastRelayTransport = null;
        BeginDiag("controller");
        var transport = new UnifiedUdpTransport(BuildUdpOptions(deviceId, isHost: false, out bool lanActive));
        Diag("connect_start",
            null,
            ("local_device", DiagnosticMask.DeviceId(deviceId)),
            ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
            ("has_password", !string.IsNullOrEmpty(connectionPassword)),
            ("local_endpoint", transport.LocalEndPoint.ToString()),
            ("lan_enabled", lanActive),
            ("lan_port", lanActive ? _lan?.Port : 0),
            ("network_profile", LanNetworkProfile.Detect().ToString()),
            ("auth", $"{_endpoints.AuthHost}:{_endpoints.AuthPort}"),
            ("punch", $"{_endpoints.PunchHost}:{_endpoints.PunchPort}"),
            ("relay", $"{_endpoints.RelayHost}:{_endpoints.RelayPort}"),
            ("relay_tcp", $"{_endpoints.RelayTcpHost}:{_endpoints.RelayTcpPort}"));
        bool handedOff = false;
        try
        {
            transport.RegisterRelayEndPoint(_endpoints.RelayEndPoint);
            _log?.Invoke($"[negotiate] 统一 UDP socket 已绑定 {transport.LocalEndPoint}（LAN={(lanActive ? "on" : "off")}）");
            ReportProgress(ConnectionStage.Preparing, ConnectionPath.Unknown, "正在准备连接…");

            if (lanActive && _lan?.Identity is { } identity && identity.DeviceId == deviceId)
            {
                var lanClient = new LanDiscoveryClient(transport, _lan, identity, _log, _diagSession);
                try
                {
                    ReportProgress(ConnectionStage.Direct, ConnectionPath.LanDirect, "正在发现局域网设备…");
                    LanPeerInfo? peer = await lanClient.DiscoverAsync(targetDeviceId, allowCache: true, ct).ConfigureAwait(false);
                    if (peer is not null)
                    {
                        _log?.Invoke($"[negotiate] LAN 发现目标 {targetDeviceId} @ {peer.EndPoint}，尝试 LAN 直连");
                        ReportProgress(ConnectionStage.Direct, ConnectionPath.LanDirect, "正在建立局域网直连…");
                        ArqConnection? lanConnection = await lanClient.ConnectAsync(peer, connectionPassword, _transportOptions, ct).ConfigureAwait(false);
                        if (lanConnection is not null)
                        {
                            LastPath = "lan";
                            LastPathKind = ConnectionPath.LanDirect;
                            LastAuthMode = string.IsNullOrEmpty(connectionPassword) ? LanConstants.AuthToken : LanConstants.AuthPassword;
                            LastSameOwner = string.IsNullOrEmpty(connectionPassword);
                            LastPeerEndPoint = peer.EndPoint;
                            handedOff = true;
                            Diag("route_selected", null,
                                ("path", "lan"),
                                ("auth_mode", LastAuthMode),
                                ("same_owner", LastSameOwner),
                                ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
                                ("arq_session", $"0x{lanConnection.SessionId:X8}"),
                                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                            return lanConnection;
                        }
                        _log?.Invoke("[negotiate] LAN 直连建链超时/失败，回退 WAN 打洞");
                        Diag("lan_fallback", DiagnosticCodes.LanTimeout, ("reason", "connect_failed"), ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网直连失败，切换 WAN 打洞…");
                    }
                    else
                    {
                        _log?.Invoke("[negotiate] LAN 未发现目标（800ms 窗口），回退 WAN 打洞");
                        Diag("lan_fallback", DiagnosticCodes.LanNotFound, ("reason", "not_found"), ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网未发现目标，切换 WAN 打洞…");
                    }
                }
                catch (LanConnectException ex)
                {
                    // 被拒/忙/公钥不一致/签名失败：按策略不回退 WAN/中继。
                    Diag("lan_fallback", DiagnosticCodes.FromException(ex),
                        ("reason", "rejected"), ("error_type", ex.GetType().Name),
                        ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                    throw;
                }
            }
            else if (!lanActive)
            {
                Diag("lan_skipped", DiagnosticCodes.LanNotFound,
                    ("reason", _lan?.Enabled != true ? "disabled_or_policy" : "identity_or_endpoint_mismatch"));
            }

            var punchLink = transport.CreatePunchLink(_endpoints.PunchEndPoint);
            await using var punch = new PunchClient(punchLink, _endpoints, deviceId, deviceSecret, log: null, diagRole: _diagRole, diagSession: _diagSession);
            try
            {
                ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在向打洞服务器登记…");
                var registerSw = Stopwatch.StartNew();
                var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
                _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
                Diag("punch_register_result", null,
                    ("ok", true),
                    ("device", DiagnosticMask.DeviceId(deviceId)),
                    ("observed", registration.Observed.ToString()),
                    ("relay_endpoint", registration.Relay.ToString()),
                    ("elapsed_ms", registerSw.ElapsedMilliseconds));
                var offer = await RequestPunchWithAuthorizationAsync(deviceId, targetDeviceId, connectionPassword, punch, ct).ConfigureAwait(false);
                return await EstablishAsync(transport, punch, offer, initiator: true, deviceId, ct, () => handedOff = true).ConfigureAwait(false);
            }
            catch
            {
                await punch.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Diag("connect_cancelled", null, ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            throw;
        }
        catch (Exception ex)
        {
            DiagStage("connect_failed", DiagnosticCodes.FromException(ex), ex);
            throw;
        }
        finally
        {
            if (!handedOff)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 通过进程内常驻设备端点发起连接（与被控端监听共用同一 socket / 注册，避免临时 socket 覆盖常驻端点）。
    /// 调用方负责持有端点会话租约（LocalDeviceEndpoint.AcquireSessionAsync）并在会话结束/失败时释放。
    /// </summary>
    public async Task<ArqConnection> ConnectOnEndpointAsync(
        LocalDeviceEndpoint endpoint,
        string deviceId,
        string deviceSecret,
        string targetDeviceId,
        string? connectionPassword,
        CancellationToken ct = default)
    {
        LastPath = null;
        LastPathKind = ConnectionPath.Unknown;
        LastAuthMode = null;
        LastControllerDeviceId = null;
        LastPeerEndPoint = null;
        LastSameOwner = null;
        LastRelayTransport = null;
        BeginDiag("controller");
        Diag("connect_start", null,
            ("local_device", DiagnosticMask.DeviceId(deviceId)),
            ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
            ("has_password", !string.IsNullOrEmpty(connectionPassword)),
            ("local_endpoint", endpoint.LocalEndPoint.ToString()),
            ("endpoint_registered", endpoint.IsRegistered),
            ("lan_enabled", endpoint.Transport.LanEnabled),
            ("network_profile", LanNetworkProfile.Detect().ToString()),
            ("auth", $"{_endpoints.AuthHost}:{_endpoints.AuthPort}"),
            ("punch", $"{_endpoints.PunchHost}:{_endpoints.PunchPort}"),
            ("relay", $"{_endpoints.RelayHost}:{_endpoints.RelayPort}"),
            ("relay_tcp", $"{_endpoints.RelayTcpHost}:{_endpoints.RelayTcpPort}"));
        try
        {
            // 控制端优先使用自己的 LAN 选项（含同账号 AccountToken/DeviceName），与 v0.2.2 行为一致；
            // 未提供时回退到常驻端点上的选项，避免被被控端口令覆盖导致同账号 LAN 凭据缺失。
            LanDirectOptions? lan = _lan ?? endpoint.LanOptions;
            bool lanActive = lan is { Enabled: true } && lan.Identity is not null && lan.Identity.DeviceId == deviceId && endpoint.Transport.LanEnabled;
            if (lanActive && lan!.Identity is { } identity)
            {
                try
                {
                    var lanClient = new LanDiscoveryClient(endpoint.Transport, lan, identity, _log, _diagSession);
                    ReportProgress(ConnectionStage.Direct, ConnectionPath.LanDirect, "正在发现局域网设备…");
                    LanPeerInfo? peer = await lanClient.DiscoverAsync(targetDeviceId, allowCache: true, ct).ConfigureAwait(false);
                    if (peer is not null)
                    {
                        _log?.Invoke($"[negotiate] LAN 发现目标 {targetDeviceId} @ {peer.EndPoint}，尝试 LAN 直连");
                        ReportProgress(ConnectionStage.Direct, ConnectionPath.LanDirect, "正在建立局域网直连…");
                        ArqConnection? lanConnection = await lanClient.ConnectAsync(peer, connectionPassword, _transportOptions, ct, takeTransportOwnership: false).ConfigureAwait(false);
                        if (lanConnection is not null)
                        {
                            LastPath = "lan";
                            LastPathKind = ConnectionPath.LanDirect;
                            LastAuthMode = string.IsNullOrEmpty(connectionPassword) ? LanConstants.AuthToken : LanConstants.AuthPassword;
                            LastSameOwner = string.IsNullOrEmpty(connectionPassword);
                            LastPeerEndPoint = peer.EndPoint;
                            Diag("route_selected", null,
                                ("path", "lan"),
                                ("auth_mode", LastAuthMode),
                                ("same_owner", LastSameOwner),
                                ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
                                ("arq_session", $"0x{lanConnection.SessionId:X8}"),
                                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                            return lanConnection;
                        }
                        _log?.Invoke("[negotiate] LAN 直连建链超时/失败，回退 WAN 打洞");
                        Diag("lan_fallback", DiagnosticCodes.LanTimeout, ("reason", "connect_failed"), ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网直连失败，切换 WAN 打洞…");
                    }
                    else
                    {
                        _log?.Invoke("[negotiate] LAN 未发现目标（800ms 窗口），回退 WAN 打洞");
                        Diag("lan_fallback", DiagnosticCodes.LanNotFound, ("reason", "not_found"), ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网未发现目标，切换 WAN 打洞…");
                    }
                }
                catch (LanConnectException ex)
                {
                    // 被拒/忙/公钥不一致/签名失败：按策略不回退 WAN/中继。
                    Diag("lan_fallback", DiagnosticCodes.FromException(ex),
                        ("reason", "rejected"), ("error_type", ex.GetType().Name),
                        ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                    throw;
                }
            }
            else if (!lanActive)
            {
                Diag("lan_skipped", DiagnosticCodes.LanNotFound,
                    ("reason", lan is not { Enabled: true } ? "disabled_or_policy" : "identity_or_endpoint_mismatch"));
            }

            ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在向打洞服务器登记…");
            var waitRegSw = Stopwatch.StartNew();
            bool registered = await endpoint.WaitRegisteredAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            Diag("punch_register_result", registered ? null : DiagnosticCodes.PunchRegisterTimeout,
                ("ok", registered),
                ("device", DiagnosticMask.DeviceId(deviceId)),
                ("local_endpoint", endpoint.LocalEndPoint.ToString()),
                ("elapsed_ms", waitRegSw.ElapsedMilliseconds));
            if (!registered)
            {
                throw new TimeoutException("等待打洞服务 registered 响应超时");
            }
            _log?.Invoke($"[negotiate] 复用常驻设备端点发起连接 device={deviceId} local={endpoint.LocalEndPoint} registered={endpoint.IsRegistered}");
            PunchOffer offer = await RequestPunchWithAuthorizationAsync(deviceId, targetDeviceId, connectionPassword, endpoint.Punch, ct).ConfigureAwait(false);
            return await EstablishAsync(endpoint.Transport, endpoint.Punch, offer, initiator: true, deviceId, ct, () => { }, sharedMode: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Diag("connect_cancelled", null, ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            throw;
        }
        catch (Exception ex)
        {
            DiagStage("connect_failed", DiagnosticCodes.FromException(ex), ex);
            throw;
        }
    }

    private async Task<PunchOffer> RequestPunchWithAuthorizationAsync(
        string deviceId,
        string targetDeviceId,
        string? connectionPassword,
        PunchClient punch,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(connectionPassword))
        {
            try
            {
                ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在请求打洞信息…");
                var sw = Stopwatch.StartNew();
                Diag("punch_request_start", null,
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("auth_mode", "same_owner"),
                    ("has_ticket", false));
                PunchOffer offer = await punch.RequestPunchAsync(targetDeviceId, PunchRequestTimeout, ct).ConfigureAwait(false);
                LogOfferReceived(offer, sw.ElapsedMilliseconds, "same_owner");
                return offer;
            }
            catch (PunchException ex) when (ex.ServerError.Contains(CrossAccountTicketRequiredError, StringComparison.Ordinal))
            {
                Diag("punch_request_failed", DiagnosticCodes.AuthPasswordRequired,
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("server_error", DiagnosticMask.SafeText(ex.ServerError)),
                    ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                throw new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.PasswordRequired,
                    "跨账号连接需要设备密码，请提供目标设备的连接密码",
                    serverError: ex.ServerError);
            }
            catch (Exception ex)
            {
                Diag("punch_request_failed", DiagnosticCodes.FromException(ex),
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                throw;
            }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在获取连接授权…");
            var authSw = Stopwatch.StartNew();
            AuthorizeResult auth = await AuthorizeAsync(deviceId, targetDeviceId, connectionPassword!, ct).ConfigureAwait(false);
            Diag("auth_authorize_result", auth.Ok ? null : DiagnosticCodes.FromHttpStatus(auth.HttpStatus),
                ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                ("ok", auth.Ok),
                ("http_status", auth.HttpStatus),
                ("expires_in_s", auth.ExpiresInSeconds),
                ("retry_after_s", auth.RetryAfterSeconds),
                ("elapsed_ms", authSw.ElapsedMilliseconds));
            if (!auth.Ok)
            {
                throw CreateAuthorizeException(auth);
            }
            _log?.Invoke($"[negotiate] 已获取连接授权票据 target={targetDeviceId} expires_in={auth.ExpiresInSeconds}s");
            try
            {
                ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在请求打洞信息…");
                var sw = Stopwatch.StartNew();
                Diag("punch_request_start", null,
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("auth_mode", "ticket"),
                    ("has_ticket", true),
                    ("attempt", attempt + 1));
                PunchOffer offer = await punch.RequestPunchAsync(targetDeviceId, PunchRequestTimeout, auth.Ticket, ct).ConfigureAwait(false);
                LogOfferReceived(offer, sw.ElapsedMilliseconds, "ticket");
                return offer;
            }
            catch (PunchException ex) when (IsTicketRejected(ex) && attempt == 0)
            {
                _log?.Invoke($"[negotiate] 连接授权票据被拒（{ex.ServerError}），重新取票重试");
                Diag("punch_ticket_rejected", DiagnosticCodes.AuthRejected,
                    ("attempt", attempt + 1),
                    ("server_error", DiagnosticMask.SafeText(ex.ServerError)),
                    ("action", "retry_authorize"));
            }
            catch (PunchException ex) when (IsTicketRejected(ex))
            {
                Diag("punch_request_failed", DiagnosticCodes.AuthRejected,
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("server_error", DiagnosticMask.SafeText(ex.ServerError)));
                throw new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.Rejected,
                    $"连接授权票据被拒: {ex.ServerError}",
                    serverError: ex.ServerError);
            }
            catch (PunchException ex) when (IsAuthServiceUnavailable(ex))
            {
                Diag("punch_request_failed", DiagnosticCodes.AuthUnavailable,
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("server_error", DiagnosticMask.SafeText(ex.ServerError)));
                throw new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.AuthUnavailable,
                    $"连接授权校验暂不可用: {ex.ServerError}",
                    serverError: ex.ServerError);
            }
            catch (Exception ex)
            {
                Diag("punch_request_failed", DiagnosticCodes.FromException(ex),
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                throw;
            }
        }

        throw new ConnectionAuthorizationException(
            ConnectionAuthorizationFailure.Rejected,
            "连接授权票据被拒: 重新取票后仍未通过校验");
    }

    private void LogOfferReceived(PunchOffer offer, long elapsedMs, string authMode)
    {
        Diag("punch_offer_received", null,
            ("punch_session", offer.Session),
            ("same_owner", offer.SameOwner),
            ("direct_available", offer.Direct),
            ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
            ("relay_endpoint", offer.RelayEndPoint.ToString()),
            ("is_initiator", offer.IsInitiator),
            ("auth_mode", authMode),
            ("elapsed_ms", elapsedMs));
    }

    private async Task<AuthorizeResult> AuthorizeAsync(
        string deviceId,
        string targetDeviceId,
        string connectionPassword,
        CancellationToken ct)
    {
        await using var auth = new AuthClient(_endpoints);
        try
        {
            return await auth.AuthorizeAsync(targetDeviceId, connectionPassword, deviceId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ConnectionAuthorizationException(
                ConnectionAuthorizationFailure.AuthUnavailable,
                "连接授权请求超时，请稍后重试");
        }
        catch (HttpRequestException ex)
        {
            throw new ConnectionAuthorizationException(
                ConnectionAuthorizationFailure.AuthUnavailable,
                $"连接授权服务不可用: {ex.Message}");
        }
    }

    private static ConnectionAuthorizationException CreateAuthorizeException(AuthorizeResult auth)
    {
        switch (auth.HttpStatus)
        {
            case 429:
                string retryHint = auth.RetryAfterSeconds is int seconds && seconds > 0 ? $"，请 {seconds} 秒后重试" : string.Empty;
                return new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.RateLimited,
                    $"连接授权被限速或锁定: {auth.Error}{retryHint}",
                    429,
                    auth.RetryAfterSeconds,
                    auth.Error);
            case 401:
                return new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.InvalidCredentials,
                    $"连接授权失败: {auth.Error}",
                    401,
                    auth.RetryAfterSeconds,
                    auth.Error);
            case >= 500:
            case 0:
                return new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.AuthUnavailable,
                    $"连接授权服务不可用: {auth.Error}",
                    auth.HttpStatus,
                    auth.RetryAfterSeconds,
                    auth.Error);
            default:
                return new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.Rejected,
                    $"连接授权请求被拒绝: {auth.Error}",
                    auth.HttpStatus,
                    auth.RetryAfterSeconds,
                    auth.Error);
        }
    }

    private static bool IsTicketRejected(PunchException ex) =>
        ex.ServerError.Contains(TicketRejectedError, StringComparison.Ordinal);

    private static bool IsAuthServiceUnavailable(PunchException ex) =>
        ex.ServerError.Contains(AuthServiceUnavailableError, StringComparison.Ordinal);

    /// <summary>
    /// 作为被控设备等待远端发起（LAN 发现/连接优先，同时监听 Punch incoming）。
    /// punchWaitTimeout 为空时沿用默认 20 秒；常驻被控端可传较长/无限等待，保持同一 UDP socket 与 LAN 监听不中断。
    /// </summary>
    public async Task<ArqConnection> AcceptAsync(
        string deviceId,
        string deviceSecret,
        CancellationToken ct = default,
        TimeSpan? punchWaitTimeout = null)
    {
        _hostBusy = false;
        LastPath = null;
        LastPathKind = ConnectionPath.Unknown;
        LastAuthMode = null;
        LastControllerDeviceId = null;
        LastPeerEndPoint = null;
        LastSameOwner = null;
        LastRelayTransport = null;
        BeginDiag("host");
        var transport = new UnifiedUdpTransport(BuildUdpOptions(deviceId, isHost: true, out bool lanActive));
        Diag("accept_start", null,
            ("local_device", DiagnosticMask.DeviceId(deviceId)),
            ("local_endpoint", transport.LocalEndPoint.ToString()),
            ("lan_enabled", lanActive),
            ("lan_port", lanActive ? _lan?.Port : 0),
            ("network_profile", LanNetworkProfile.Detect().ToString()),
            ("punch", $"{_endpoints.PunchHost}:{_endpoints.PunchPort}"),
            ("relay", $"{_endpoints.RelayHost}:{_endpoints.RelayPort}"),
            ("relay_tcp", $"{_endpoints.RelayTcpHost}:{_endpoints.RelayTcpPort}"));
        bool handedOff = false;
        try
        {
            transport.RegisterRelayEndPoint(_endpoints.RelayEndPoint);
            _log?.Invoke($"[negotiate] 统一 UDP socket 已绑定 {transport.LocalEndPoint}（LAN={(lanActive ? "on" : "off")}）");

            var punchLink = transport.CreatePunchLink(_endpoints.PunchEndPoint);
            await using var punch = new PunchClient(punchLink, _endpoints, deviceId, deviceSecret, log: null, diagRole: _diagRole, diagSession: _diagSession);
            try
            {
                using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                LanHostListener? listener = null;
                Task<LanAcceptResult?>? lanTask = null;
                if (lanActive && _lan?.Identity is { } identity && _lan.AdmissionPolicy != LanAdmissionPolicy.Off)
                {
                    listener = new LanHostListener(transport, _lan, identity, _log, () => _hostBusy, _diagSession);
                    lanTask = Task.Run(() => listener.WaitForConnectionAsync(raceCts.Token), CancellationToken.None);
                }
                // LAN 监听不依赖 Punch 注册成功（离线局域网/服务端不可达时仍可直连）。
                Task<PunchOffer> punchTask = RegisterAndWaitPunchAsync(punch, deviceId, punchWaitTimeout ?? TimeSpan.FromSeconds(20), raceCts.Token);

                if (lanTask is not null)
                {
                    Task first = await Task.WhenAny(lanTask, punchTask).ConfigureAwait(false);
                    if (first == lanTask)
                    {
                        LanAcceptResult? las = await lanTask.ConfigureAwait(false);
                        if (las is not null)
                        {
                            return await CompleteLanAcceptAsync(transport, punch, punchTask, raceCts, las, ct, () => handedOff = true).ConfigureAwait(false);
                        }
                        ct.ThrowIfCancellationRequested();
                        PunchOffer fallbackOffer = await punchTask.ConfigureAwait(false);
                        _hostBusy = true;
                        try
                        {
                            return await EstablishAsync(transport, punch, fallbackOffer, initiator: false, deviceId, ct, () => handedOff = true).ConfigureAwait(false);
                        }
                        catch
                        {
                            _hostBusy = false;
                            throw;
                        }
                    }
                    else
                    {
                        PunchOffer? offer = null;
                        Exception? punchError = null;
                        try
                        {
                            offer = await punchTask.ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            punchError = ex;
                        }
                        if (offer is not null)
                        {
                            raceCts.Cancel();
                            _hostBusy = true;
                            try
                            {
                                return await EstablishAsync(transport, punch, offer, initiator: false, deviceId, ct, () => handedOff = true).ConfigureAwait(false);
                            }
                            catch
                            {
                                _hostBusy = false;
                                throw;
                            }
                        }
                        // Punch 注册/等待失败（例如仅局域网/服务端不可达）：继续等待 LAN 直连，不中断 LAN 监听。
                        _log?.Invoke($"[negotiate] 打洞注册/等待失败（{punchError?.Message ?? "未知"}），继续等待 LAN 直连（最长 15 秒）");
                        LanAcceptResult? las;
                        try
                        {
                            las = await lanTask.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            throw punchError ?? new TimeoutException("等待 LAN 直连超时");
                        }
                        if (las is not null)
                        {
                            return await CompleteLanAcceptAsync(transport, punch, punchTask: null, raceCts, las, ct, () => handedOff = true).ConfigureAwait(false);
                        }
                        ct.ThrowIfCancellationRequested();
                        throw punchError ?? new TimeoutException("等待 LAN 直连失败");
                    }
                }

                PunchOffer wanOffer = await punchTask.ConfigureAwait(false);
                return await EstablishAsync(transport, punch, wanOffer, initiator: false, deviceId, ct, () => handedOff = true).ConfigureAwait(false);
            }
            catch
            {
                await punch.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Diag("accept_cancelled", null, ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            throw;
        }
        catch (Exception ex)
        {
            DiagStage("accept_failed", DiagnosticCodes.FromException(ex), ex);
            throw;
        }
        finally
        {
            if (!handedOff)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 通过进程内常驻设备端点等待入站连接（Punch 常驻注册/心跳与 LAN 监听共用同一 socket）。
    /// 会话期间心跳持续；入站会话通过端点会话租约保证同进程内同一时刻只有一个活动会话。
    /// </summary>
    public async Task<ArqConnection> AcceptOnEndpointAsync(
        LocalDeviceEndpoint endpoint,
        string deviceId,
        string deviceSecret,
        CancellationToken ct = default,
        TimeSpan? punchWaitTimeout = null)
    {
        _hostBusy = false;
        LastPath = null;
        LastPathKind = ConnectionPath.Unknown;
        LastAuthMode = null;
        LastControllerDeviceId = null;
        LastPeerEndPoint = null;
        LastSameOwner = null;
        LanDirectOptions? lan = endpoint.LanOptions ?? _lan;
        bool lanActive = lan is { Enabled: true, AdmissionPolicy: not LanAdmissionPolicy.Off }
                         && lan.Identity is not null && lan.Identity.DeviceId == deviceId
                         && endpoint.Transport.LanEnabled;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            BeginDiag("host");
            Diag("accept_start", null,
                ("local_device", DiagnosticMask.DeviceId(deviceId)),
                ("local_endpoint", endpoint.LocalEndPoint.ToString()),
                ("lan_enabled", lanActive),
                ("lan_port", lanActive ? lan?.Port : 0),
                ("endpoint_registered", endpoint.IsRegistered),
                ("network_profile", LanNetworkProfile.Detect().ToString()),
                ("punch", $"{_endpoints.PunchHost}:{_endpoints.PunchPort}"),
                ("relay", $"{_endpoints.RelayHost}:{_endpoints.RelayPort}"),
            ("relay_tcp", $"{_endpoints.RelayTcpHost}:{_endpoints.RelayTcpPort}"));
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<LanAcceptResult?>? lanTask = null;
            if (lanActive)
            {
                try
                {
                    var listener = new LanHostListener(endpoint.Transport, lan!, lan!.Identity!, _log, () => endpoint.IsSessionBusy || _hostBusy, _diagSession);
                    lanTask = Task.Run(() => listener.WaitForConnectionAsync(attemptCts.Token), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[negotiate] 启动 LAN 监听失败，仅使用 WAN: {ex.Message}");
                    Diag("lan_listener_start_failed", DiagnosticCodes.LanNotFound,
                        ("error_type", ex.GetType().Name), ("message", DiagnosticMask.SafeText(ex.Message)));
                    lanActive = false;
                }
            }
            Task<PunchOffer> punchTask = endpoint.WaitIncomingAsync(punchWaitTimeout ?? TimeSpan.FromSeconds(20), attemptCts.Token);

            Task completed = lanTask is null ? punchTask : await Task.WhenAny(lanTask, punchTask).ConfigureAwait(false);
            if (lanTask is not null && ReferenceEquals(completed, lanTask))
            {
                LanAcceptResult? las = null;
                try
                {
                    las = await lanTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                if (las is null)
                {
                    attemptCts.Cancel();
                    if (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }
                    continue;
                }
                attemptCts.Cancel();
                IDisposable? lanLease = endpoint.TryAcquireSession();
                if (lanLease is null)
                {
                    _log?.Invoke("[negotiate] 本机会话占用中，丢弃 LAN 入站请求");
                    continue;
                }
                bool lanTransferred = false;
                try
                {
                    ArqConnection lanConn = await AcceptLanArqSharedAsync(endpoint, las, lanLease, () => lanTransferred = true, ct).ConfigureAwait(false);
                    return lanConn;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (!lanTransferred) lanLease.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[negotiate] LAN 入站建链失败，继续监听: {ex.Message}");
                    Diag("lan_inbound_failed", DiagnosticCodes.FromException(ex),
                        ("error_type", ex.GetType().Name), ("message", DiagnosticMask.SafeText(ex.Message)),
                        ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                    if (!lanTransferred) lanLease.Dispose();
                    continue;
                }
            }

            PunchOffer offer;
            try
            {
                offer = await punchTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attemptCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Diag("punch_wait_failed", DiagnosticCodes.FromException(ex),
                    ("error_type", ex.GetType().Name), ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                throw;
            }
            attemptCts.Cancel();
            IDisposable? sessionLease = endpoint.TryAcquireSession();
            if (sessionLease is null)
            {
                _log?.Invoke($"[negotiate] 本机会话占用中，丢弃入站连接 offer session={offer.Session}");
                Diag("accept_offer_dropped", DiagnosticCodes.EndpointBusy,
                    ("punch_session", offer.Session), ("reason", "session_busy"));
                continue;
            }
            bool transferred = false;
            try
            {
                ArqConnection conn = await EstablishAsync(
                    endpoint.Transport,
                    endpoint.Punch,
                    offer,
                    initiator: false,
                    deviceId,
                    ct,
                    () => { },
                    sharedMode: true,
                    attachLease: link =>
                    {
                        link.SetOnDisposed(sessionLease.Dispose);
                        transferred = true;
                    }).ConfigureAwait(false);
                return conn;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!transferred) sessionLease.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[negotiate] 入站连接建立失败，继续监听: {ex.Message}");
                Diag("accept_attempt_failed", DiagnosticCodes.FromException(ex),
                    ("punch_session", offer.Session),
                    ("error_type", ex.GetType().Name), ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                if (!transferred) sessionLease.Dispose();
                continue;
            }
        }
    }

    private async Task<ArqConnection> AcceptLanArqSharedAsync(
        LocalDeviceEndpoint endpoint,
        LanAcceptResult accepted,
        IDisposable lease,
        Action markTransferred,
        CancellationToken ct)
    {
        var transport = endpoint.Transport;
        LanDirectOptions? lan = endpoint.LanOptions ?? _lan;
        var link = transport.CreateDirectLink(accepted.PeerEndPoint);
        link.RemoteEndPoint = accepted.PeerEndPoint;
        int timeoutMs = Math.Max(500, lan?.ArqHandshakeTimeoutMs ?? LanConstants.ArqHandshakeTimeoutMs);
        TransportOptions options = WithConnectTimeout(_transportOptions, timeoutMs);
        using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        acceptCts.CancelAfter(timeoutMs);
        var arqSw = Stopwatch.StartNew();
        try
        {
            ArqConnection conn = await ArqConnection.AcceptAsync(link, options, acceptCts.Token).ConfigureAwait(false);
            link.SetOnDisposed(lease.Dispose);
            markTransferred();
            LastPath = "lan";
            LastPathKind = ConnectionPath.LanDirect;
            LastAuthMode = accepted.AuthMode;
            LastControllerDeviceId = accepted.ControllerDeviceId;
            LastPeerEndPoint = accepted.PeerEndPoint;
            LastSameOwner = accepted.AuthMode == LanConstants.AuthToken;
            _log?.Invoke($"[negotiate] LAN 直连成功（被控端） peer={accepted.ControllerDeviceId} @ {accepted.PeerEndPoint}");
            Diag("arq_handshake", null,
                ("path", "lan"), ("ok", true),
                ("peer_endpoint", DiagnosticMask.Endpoint(accepted.PeerEndPoint)),
                ("arq_session", $"0x{conn.SessionId:X8}"),
                ("elapsed_ms", arqSw.ElapsedMilliseconds));
            Diag("route_selected", null,
                ("path", "lan"),
                ("auth_mode", LastAuthMode),
                ("same_owner", LastSameOwner),
                ("controller_device", DiagnosticMask.DeviceId(accepted.ControllerDeviceId)),
                ("peer_endpoint", DiagnosticMask.Endpoint(accepted.PeerEndPoint)),
                ("arq_session", $"0x{conn.SessionId:X8}"),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            return conn;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Diag("arq_handshake", DiagnosticCodes.LanArqTimeout, ("path", "lan"), ("ok", false), ("elapsed_ms", arqSw.ElapsedMilliseconds));
            throw new TimeoutException($"LAN 直连 ARQ 握手超时（{timeoutMs} ms）");
        }
        catch (TimeoutException ex)
        {
            Diag("arq_handshake", DiagnosticCodes.LanArqTimeout, ("path", "lan"), ("ok", false),
                ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", arqSw.ElapsedMilliseconds));
            throw new TimeoutException($"LAN 直连 ARQ 握手失败: {ex.Message}");
        }
    }

    private async Task<ArqConnection> CompleteLanAcceptAsync(
        UnifiedUdpTransport transport,
        PunchClient punch,
        Task<PunchOffer>? punchTask,
        CancellationTokenSource raceCts,
        LanAcceptResult las,
        CancellationToken ct,
        Action markHandedOff)
    {
        raceCts.Cancel();
        if (punchTask is not null)
        {
            try
            {
                await punchTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        await punch.DetachLinkAsync().ConfigureAwait(false);
        _hostBusy = true;
        try
        {
            ArqConnection lanConn = await AcceptLanArqAsync(transport, las, ct).ConfigureAwait(false);
            LastPath = "lan";
            LastPathKind = ConnectionPath.LanDirect;
            LastAuthMode = las.AuthMode;
            LastControllerDeviceId = las.ControllerDeviceId;
            LastPeerEndPoint = las.PeerEndPoint;
            LastSameOwner = las.AuthMode == LanConstants.AuthToken;
            markHandedOff();
            Diag("route_selected", null,
                ("path", "lan"),
                ("auth_mode", LastAuthMode),
                ("same_owner", LastSameOwner),
                ("controller_device", DiagnosticMask.DeviceId(las.ControllerDeviceId)),
                ("peer_endpoint", DiagnosticMask.Endpoint(las.PeerEndPoint)),
                ("arq_session", $"0x{lanConn.SessionId:X8}"),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            return lanConn;
        }
        catch
        {
            _hostBusy = false;
            throw;
        }
    }

    private async Task<PunchOffer> RegisterAndWaitPunchAsync(PunchClient punch, string deviceId, TimeSpan waitTimeout, CancellationToken ct)
    {
        var registerSw = Stopwatch.StartNew();
        try
        {
            var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
            Diag("punch_register_result", null,
                ("ok", true),
                ("device", DiagnosticMask.DeviceId(deviceId)),
                ("observed", registration.Observed.ToString()),
                ("relay_endpoint", registration.Relay.ToString()),
                ("elapsed_ms", registerSw.ElapsedMilliseconds));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Diag("punch_register_result", DiagnosticCodes.FromException(ex),
                ("ok", false),
                ("device", DiagnosticMask.DeviceId(deviceId)),
                ("error_type", ex.GetType().Name),
                ("message", DiagnosticMask.SafeText(ex.Message)),
                ("elapsed_ms", registerSw.ElapsedMilliseconds));
            throw;
        }
        var waitSw = Stopwatch.StartNew();
        try
        {
            PunchOffer offer = await punch.WaitPunchAsync(waitTimeout, ct).ConfigureAwait(false);
            LogOfferReceived(offer, waitSw.ElapsedMilliseconds, offer.SameOwner ? "same_owner" : "ticket");
            return offer;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Diag("punch_wait_result", DiagnosticCodes.FromException(ex),
                ("ok", false),
                ("error_type", ex.GetType().Name),
                ("message", DiagnosticMask.SafeText(ex.Message)),
                ("elapsed_ms", waitSw.ElapsedMilliseconds));
            throw;
        }
    }

    private async Task<ArqConnection> AcceptLanArqAsync(UnifiedUdpTransport transport, LanAcceptResult accepted, CancellationToken ct)
    {
        var link = transport.CreateDirectLink(accepted.PeerEndPoint);
        link.RemoteEndPoint = accepted.PeerEndPoint;
        int timeoutMs = Math.Max(500, _lan?.ArqHandshakeTimeoutMs ?? LanConstants.ArqHandshakeTimeoutMs);
        TransportOptions options = WithConnectTimeout(_transportOptions, timeoutMs);
        using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        acceptCts.CancelAfter(timeoutMs);
        var arqSw = Stopwatch.StartNew();
        try
        {
            ArqConnection conn = await ArqConnection.AcceptAsync(link, options, acceptCts.Token).ConfigureAwait(false);
            link.TakeTransportOwnership();
            _log?.Invoke($"[negotiate] LAN 直连成功（被控端） peer={accepted.ControllerDeviceId} @ {accepted.PeerEndPoint}");
            Diag("arq_handshake", null,
                ("path", "lan"), ("ok", true),
                ("peer_endpoint", DiagnosticMask.Endpoint(accepted.PeerEndPoint)),
                ("arq_session", $"0x{conn.SessionId:X8}"),
                ("elapsed_ms", arqSw.ElapsedMilliseconds));
            return conn;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Diag("arq_handshake", DiagnosticCodes.LanArqTimeout, ("path", "lan"), ("ok", false), ("elapsed_ms", arqSw.ElapsedMilliseconds));
            throw new TimeoutException($"LAN 直连 ARQ 握手超时（{timeoutMs} ms）");
        }
        catch (TimeoutException ex)
        {
            Diag("arq_handshake", DiagnosticCodes.LanArqTimeout, ("path", "lan"), ("ok", false),
                ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", arqSw.ElapsedMilliseconds));
            throw new TimeoutException($"LAN 直连 ARQ 握手失败: {ex.Message}");
        }
    }

    /// <summary>端口预测扫描半径：注册端点 ±N。9 个目标 × 80ms 轮询在 8s 窗口内均匀覆盖，包量约 900 发/侧（12B/发），可忽略。</summary>
    private const int PunchProbePortSweep = 4;

    /// <summary>
    /// 构建打洞探测目标：对端注册端点（服务器观测的 NAT 映射）+ 端口预测扫描。
    /// 对称 NAT 场景下对端朝本侧的真实映射端口不在 offer 里，但其分配通常紧邻
    /// 朝打洞服务器的映射端口，向 ±N 扫描可显著提高"任一侧扫中"的概率。
    /// </summary>
    private static IReadOnlyList<IPEndPoint> BuildProbeTargets(IPEndPoint peer)
    {
        var targets = new List<IPEndPoint>(2 + PunchProbePortSweep * 2) { peer };
        // 对端公网 IP 的默认 LAN 端口：家里路由器若为被控端做了 UDP 47820 端口转发/UPnP/DMZ，
        // 探测包直接命中被控端（无需 NAT 双向会合），是端口映射场景下的必中直连路径。
        if (peer.Port != LanConstants.DefaultPort)
        {
            targets.Add(new IPEndPoint(peer.Address, LanConstants.DefaultPort));
        }
        for (int i = 1; i <= PunchProbePortSweep; i++)
        {
            targets.Add(new IPEndPoint(peer.Address, peer.Port + i));
            if (peer.Port - i > 0)
            {
                targets.Add(new IPEndPoint(peer.Address, peer.Port - i));
            }
        }
        return targets;
    }

    /// <summary>internal 供 SelfTest 注入假 offer/端点验证中继开关语义；正常流程仅由本类内部调用。</summary>
    internal async Task<ArqConnection> EstablishAsync(
        UnifiedUdpTransport transport,
        PunchClient punch,
        PunchOffer offer,
        bool initiator,
        string deviceId,
        CancellationToken ct,
        Action markHandedOff,
        bool sharedMode = false,
        Action<UdpMuxLink>? attachLease = null)
    {
        LastSameOwner = offer.SameOwner;
        LastAuthMode = offer.SameOwner ? "same_owner" : "ticket";
        LastControllerDeviceId = null;
        LastPeerEndPoint = offer.PeerEndPoint;
        Diag("punch_offer_apply", null,
            ("punch_session", offer.Session),
            ("same_owner", offer.SameOwner),
            ("direct_available", offer.Direct),
            ("is_initiator", initiator),
            ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
            ("relay_endpoint", offer.RelayEndPoint.ToString()));
        string relaySkipReason;
        if (offer.Direct && offer.PeerEndPoint is not null)
        {
            _log?.Invoke($"[negotiate] 会话 {offer.Session}，尝试打洞直连 {offer.PeerEndPoint}");
            ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在打洞探测…");
            var probeSw = Stopwatch.StartNew();
            // 探测窗口 8s：酒店/家宽 NAT 下双方探测包需在窗口内交叠；端口预测扫描覆盖对称 NAT
            // （对端朝本侧的映射端口通常紧邻其朝打洞服务器的分配，任一侧扫中即可会合）。
            IReadOnlyList<IPEndPoint> probeTargets = BuildProbeTargets(offer.PeerEndPoint);
            bool punched = await punch.ProbeAsync(probeTargets, SessionTag(offer.Session), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            Diag("punch_probe_result", punched ? null : DiagnosticCodes.PunchProbeFailed,
                ("punch_session", offer.Session),
                ("punched", punched),
                ("probe_targets", probeTargets.Count),
                ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
                ("is_initiator", initiator),
                ("elapsed_ms", probeSw.ElapsedMilliseconds));
            if (!sharedMode)
            {
                await punch.DetachLinkAsync().ConfigureAwait(false);
            }
            if (punched)
            {
                _log?.Invoke("[negotiate] 打洞探测成功，尝试建立直连 ARQ");
                ReportProgress(ConnectionStage.Direct, ConnectionPath.WanDirect, "正在建立直连…");
                // 以对端探测包的真实来源地址为直连目标（对称 NAT/端口变化时比注册端点更可靠）；无探测来源时回退注册端点。
                IPEndPoint directTarget = punch.LastProbePeerSource ?? offer.PeerEndPoint;
                if (!directTarget.Equals(offer.PeerEndPoint))
                {
                    _log?.Invoke($"[negotiate] 使用探测包真实来源地址直连：{directTarget}（注册端点 {offer.PeerEndPoint}）");
                }
                var directLink = transport.CreateDirectLink(directTarget);
                directLink.RemoteEndPoint = directTarget;
                var arqSw = Stopwatch.StartNew();
                try
                {
                    ArqConnection direct;
                    if (initiator)
                    {
                        direct = await ArqConnection.ConnectAsync(directLink, _directTransportOptions, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        directCts.CancelAfter(DirectHandshakeTimeoutMs);
                        direct = await ArqConnection.AcceptAsync(directLink, _transportOptions, directCts.Token).ConfigureAwait(false);
                    }
                    if (sharedMode)
                    {
                        attachLease?.Invoke(directLink);
                    }
                    else
                    {
                        directLink.TakeTransportOwnership();
                    }
                    markHandedOff();
                    LastPath = "direct";
                    LastPathKind = ConnectionPath.WanDirect;
                    _log?.Invoke("[negotiate] 打洞成功，建立直连 ARQ");
                    Diag("arq_handshake", null,
                        ("path", "direct"), ("ok", true),
                        ("punch_session", offer.Session),
                        ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
                        ("arq_session", $"0x{direct.SessionId:X8}"),
                        ("elapsed_ms", arqSw.ElapsedMilliseconds));
                    Diag("route_selected", null,
                        ("path", "direct"),
                        ("auth_mode", LastAuthMode),
                        ("same_owner", LastSameOwner),
                        ("punch_session", offer.Session),
                        ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
                        ("arq_session", $"0x{direct.SessionId:X8}"),
                        ("elapsed_ms", _diagSw.ElapsedMilliseconds));
                    return direct;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _log?.Invoke("[negotiate] 直连 ARQ 握手超时，回退中继");
                    Diag("arq_handshake", DiagnosticCodes.ArqHandshakeTimeout,
                        ("path", "direct"), ("ok", false), ("punch_session", offer.Session),
                        ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)), ("elapsed_ms", arqSw.ElapsedMilliseconds));
                    Diag("fallback_to_relay", DiagnosticCodes.ArqHandshakeTimeout, ("from_path", "direct"), ("reason", "arq_timeout"));
                    relaySkipReason = "arq_timeout";
                    ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
                }
                catch (TimeoutException ex)
                {
                    _log?.Invoke($"[negotiate] 直连 ARQ 握手失败（{ex.Message}），回退中继");
                    Diag("arq_handshake", DiagnosticCodes.ArqHandshakeTimeout,
                        ("path", "direct"), ("ok", false), ("punch_session", offer.Session),
                        ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
                        ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", arqSw.ElapsedMilliseconds));
                    Diag("fallback_to_relay", DiagnosticCodes.ArqHandshakeTimeout, ("from_path", "direct"), ("reason", "arq_timeout"));
                    relaySkipReason = "arq_timeout";
                    ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
                }
                catch (TransportException ex)
                {
                    _log?.Invoke($"[negotiate] 直连 ARQ 握手失败（{ex.Message}），回退中继");
                    Diag("arq_handshake", DiagnosticCodes.ArqHandshakeFailed,
                        ("path", "direct"), ("ok", false), ("punch_session", offer.Session),
                        ("peer_endpoint", DiagnosticMask.Endpoint(offer.PeerEndPoint)),
                        ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", arqSw.ElapsedMilliseconds));
                    Diag("fallback_to_relay", DiagnosticCodes.ArqHandshakeFailed, ("from_path", "direct"), ("reason", "arq_failed"));
                    relaySkipReason = "arq_failed";
                    ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
                }
            }
            else
            {
                _log?.Invoke("[negotiate] 打洞失败，回退中继");
                Diag("fallback_to_relay", DiagnosticCodes.PunchProbeFailed, ("from_path", "punch_probe"), ("reason", "probe_failed"));
                relaySkipReason = "punch_probe_failed";
                ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
            }
        }
        else
        {
            if (!sharedMode)
            {
                await punch.DetachLinkAsync().ConfigureAwait(false);
            }
            _log?.Invoke($"[negotiate] 会话 {offer.Session}，使用中继 {offer.RelayEndPoint}");
            Diag("relay_direct_unavailable", null, ("punch_session", offer.Session), ("reason", "offer_has_no_peer_endpoint"));
            relaySkipReason = "offer_has_no_peer_endpoint";
            ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "正在建立中继会话…");
        }

        // 中继开关（RelayEnabled=false，默认）：中继服务器带宽受限（frp 出口 ~1Mbps），直连失败不再回退中继，
        // 抛出明确错误码 RELAY_DISABLED；RelayEnabled=true 时保持 LAN > WAN > Relay 原有回退。
        if (!_relayEnabled)
        {
            _log?.Invoke($"[negotiate] 中继已禁用（RelayEnabled=false，reason={relaySkipReason}）：直连不可用，连接失败");
            Diag("relay_disabled", RelayDisabledException.Code,
                ("punch_session", offer.Session),
                ("reason", relaySkipReason),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            throw new RelayDisabledException("中继已禁用：当前网络无法直连，请检查网络后重试");
        }

        // 中继回退：按配置优先级依次尝试 TCP / UDP 中继（TcpFirst 默认，TCP 失败回退 UDP）。
        // 两种传输都由 RelayDatagramLink 适配为 IDatagramLink，ARQ 握手预算（5s）与失败语义保持一致。
        string[] relayAttempts = _relayTransportPreference switch
        {
            RelayTransportPreference.TcpFirst => new[] { "tcp", "udp" },
            RelayTransportPreference.UdpFirst => new[] { "udp", "tcp" },
            RelayTransportPreference.TcpOnly => new[] { "tcp" },
            RelayTransportPreference.UdpOnly => new[] { "udp" },
            _ => new[] { "tcp", "udp" },
        };
        Exception? relayFailure = null;
        Exception? firstRelayFailure = null;
        for (int i = 0; i < relayAttempts.Length; i++)
        {
            string relayTransport = relayAttempts[i];
            ArqConnection relayConn;
            try
            {
                relayConn = relayTransport == "tcp"
                    ? await EstablishRelayTcpAsync(offer, deviceId, initiator, markHandedOff, ct).ConfigureAwait(false)
                    : await EstablishRelayUdpAsync(transport, offer, deviceId, initiator, sharedMode, attachLease, markHandedOff, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                relayFailure = ex;
                firstRelayFailure ??= ex;
                _log?.Invoke($"[negotiate] {relayTransport.ToUpperInvariant()} 中继建立失败（{ex.Message}）" +
                             (i + 1 < relayAttempts.Length ? $"，回退 {relayAttempts[i + 1].ToUpperInvariant()} 中继" : "，无更多中继传输可用"));
                ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay,
                    i + 1 < relayAttempts.Length
                        ? $"{(relayTransport == "tcp" ? "TCP" : "UDP")} 中继不可用，尝试备用中继…"
                        : "中继会话建立失败…");
                continue;
            }
            return relayConn;
        }
        // 所有中继传输尝试均失败：重抛首个失败（根因，如"信令就绪超时=对端未到场"），
        // 末次失败（如 TCP 连接超时）只是备选路径的结果，对外展示会误导排查方向。
        if (!ReferenceEquals(firstRelayFailure, relayFailure))
        {
            _log?.Invoke($"[negotiate] 备选中继传输亦失败：{relayFailure!.Message}");
            Diag("relay_backup_attempt_failed", DiagnosticCodes.FromException(relayFailure!),
                ("error_type", relayFailure!.GetType().Name),
                ("message", DiagnosticMask.SafeText(relayFailure!.Message)),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
        }
        throw firstRelayFailure!;
    }

    /// <summary>TCP 中继建立：TcpRelayStreamLink（连接+就绪共享 5s 预算，socket 断开提前失败）+ ARQ 握手 5s。</summary>
    private async Task<ArqConnection> EstablishRelayTcpAsync(
        PunchOffer offer,
        string deviceId,
        bool initiator,
        Action markHandedOff,
        CancellationToken ct)
    {
        IPEndPoint tcpEndPoint = offer.RelayTcpEndPoint ?? _endpoints.RelayTcpEndPoint;
        var attemptSw = Stopwatch.StartNew();
        Diag("relay_tcp_attempt_start", null,
            ("punch_session", offer.Session),
            ("relay_tcp_endpoint", tcpEndPoint.ToString()),
            ("budget_ms", TcpRelayAttemptTimeoutMs));
        TcpRelayStreamLink tcpInner;
        try
        {
            int remainingMs = Math.Max(500, TcpRelayAttemptTimeoutMs - (int)attemptSw.ElapsedMilliseconds);
            tcpInner = await TcpRelayStreamLink.ConnectAsync(
                tcpEndPoint, TimeSpan.FromMilliseconds(remainingMs), _diagRole, _diagSession, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Diag("relay_tcp_connect_failed", DiagnosticCodes.RelayTcpConnectFailed,
                ("punch_session", offer.Session),
                ("relay_tcp_endpoint", tcpEndPoint.ToString()),
                ("error_type", ex.GetType().Name),
                ("message", DiagnosticMask.SafeText(ex.Message)),
                ("elapsed_ms", attemptSw.ElapsedMilliseconds));
            throw;
        }
        var relay = new RelayDatagramLink(tcpInner, tcpEndPoint, offer.Session, deviceId, ownsInner: true, diagRole: _diagRole, diagSession: _diagSession);
        try
        {
            ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "正在建立中继会话…");
            var readySw = Stopwatch.StartNew();
            Diag("relay_wait_ready_start", null,
                ("punch_session", offer.Session),
                ("relay_endpoint", tcpEndPoint.ToString()),
                ("relay_transport", "tcp"));
            int readyBudgetMs = Math.Max(500, TcpRelayAttemptTimeoutMs - (int)attemptSw.ElapsedMilliseconds);
            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readyCts.CancelAfter(readyBudgetMs);
            // TCP 在就绪前断开时立即结束等待（快速回退 UDP），不等满预算。
            _ = Task.Run(async () =>
            {
                try
                {
                    await tcpInner.WhenClosed.ConfigureAwait(false);
                    readyCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            });
            try
            {
                await relay.WaitReadyAsync(TimeSpan.FromMilliseconds(readyBudgetMs), readyCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Diag("relay_wait_ready_failed", DiagnosticCodes.RelayReadyTimeout,
                    ("punch_session", offer.Session),
                    ("relay_endpoint", tcpEndPoint.ToString()),
                    ("relay_transport", "tcp"),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("budget_ms", readyBudgetMs),
                    ("elapsed_ms", readySw.ElapsedMilliseconds));
                throw new ConnectionTimeoutException(
                    DiagnosticCodes.RelayReadyTimeout,
                    ConnectionPath.Relay,
                    readyBudgetMs,
                    $"中继信令就绪超时（{readyBudgetMs / 1000} 秒）：服务端未在预算内确认两侧已登记（0x03 ready=2）",
                    ex);
            }
            _log?.Invoke($"[negotiate] TCP 中继会话就绪 {tcpEndPoint} session={offer.Session}");
            Diag("relay_ready_confirmed", null,
                ("punch_session", offer.Session),
                ("relay_endpoint", tcpEndPoint.ToString()),
                ("relay_transport", "tcp"),
                ("initiator_side", relay.IsInitiatorSide),
                ("elapsed_ms", readySw.ElapsedMilliseconds));
            var relayArqSw = Stopwatch.StartNew();
            ArqConnection relayConn;
            try
            {
                relayConn = initiator
                    ? await ArqConnection.ConnectAsync(relay, _arqHandshakeOptions, ct).ConfigureAwait(false)
                    : await ArqConnection.AcceptAsync(relay, _arqHandshakeOptions, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                bool timeout = ex is TimeoutException ||
                               (ex is OperationCanceledException && !ct.IsCancellationRequested);
                string code = timeout ? DiagnosticCodes.RelayArqTimeout : DiagnosticCodes.RelayArqFailed;
                Diag("arq_handshake", code,
                    ("path", "relay"), ("ok", false), ("punch_session", offer.Session),
                    ("relay_endpoint", tcpEndPoint.ToString()),
                    ("relay_transport", "tcp"),
                    ("budget_ms", ArqHandshakeTimeoutMs),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", relayArqSw.ElapsedMilliseconds));
                if (timeout)
                {
                    throw new ConnectionTimeoutException(
                        DiagnosticCodes.RelayArqTimeout,
                        ConnectionPath.Relay,
                        ArqHandshakeTimeoutMs,
                        $"中继 ARQ 握手超时（{ArqHandshakeTimeoutMs / 1000} 秒）：中继信令已就绪（两侧 ready=2），但数据通道未完成可靠连接握手",
                        ex);
                }
                throw new ConnectionTimeoutException(code, ConnectionPath.Relay, ArqHandshakeTimeoutMs,
                    $"中继 ARQ 握手失败：{ex.Message}", ex);
            }
            // TCP 链路无共享 socket / 租约语义；RelayDatagramLink(ownsInner) 随 ARQ 连接释放时一并清理。
            markHandedOff();
            LastPath = "relay";
            LastPathKind = ConnectionPath.Relay;
            LastRelayTransport = "tcp";
            Diag("arq_handshake", null,
                ("path", "relay"), ("ok", true), ("punch_session", offer.Session),
                ("relay_endpoint", tcpEndPoint.ToString()),
                ("relay_transport", "tcp"),
                ("arq_session", $"0x{relayConn.SessionId:X8}"),
                ("elapsed_ms", relayArqSw.ElapsedMilliseconds));
            Diag("route_selected", null,
                ("path", "relay"),
                ("relay_transport", "tcp"),
                ("auth_mode", LastAuthMode),
                ("same_owner", LastSameOwner),
                ("punch_session", offer.Session),
                ("relay_endpoint", tcpEndPoint.ToString()),
                ("arq_session", $"0x{relayConn.SessionId:X8}"),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            return relayConn;
        }
        catch
        {
            await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>UDP 中继建立（原路径）：复用统一 UDP socket，ready 10s + ARQ 握手 5s 预算不变。</summary>
    private async Task<ArqConnection> EstablishRelayUdpAsync(
        UnifiedUdpTransport transport,
        PunchOffer offer,
        string deviceId,
        bool initiator,
        bool sharedMode,
        Action<UdpMuxLink>? attachLease,
        Action markHandedOff,
        CancellationToken ct)
    {
        // 中继回退复用同一 UDP socket（单 socket 统一承载）：路由按来源端点把中继服务端数据送入中继通道，
        // 与直连 ARQ 通道隔离，残留直连包不会混入中继载荷。
        var relayInner = transport.CreateRelayLink(offer.RelayEndPoint);
        relayInner.RemoteEndPoint = offer.RelayEndPoint;
        var relay = new RelayDatagramLink(relayInner, offer.RelayEndPoint, offer.Session, deviceId, ownsInner: true, diagRole: _diagRole, diagSession: _diagSession);
        try
        {
            ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "正在建立中继会话…");
            var readySw = Stopwatch.StartNew();
            Diag("relay_wait_ready_start", null,
                ("punch_session", offer.Session),
                ("relay_endpoint", offer.RelayEndPoint.ToString()),
                ("relay_transport", "udp"));
            try
            {
                await relay.WaitReadyAsync(TimeSpan.FromMilliseconds(RelayReadyTimeoutMs), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Diag("relay_wait_ready_failed", DiagnosticCodes.RelayReadyTimeout,
                    ("punch_session", offer.Session),
                    ("relay_endpoint", offer.RelayEndPoint.ToString()),
                    ("relay_transport", "udp"),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("budget_ms", RelayReadyTimeoutMs),
                    ("elapsed_ms", readySw.ElapsedMilliseconds));
                throw new ConnectionTimeoutException(
                    DiagnosticCodes.RelayReadyTimeout,
                    ConnectionPath.Relay,
                    RelayReadyTimeoutMs,
                    $"中继信令就绪超时（{RelayReadyTimeoutMs / 1000} 秒）：服务端未在预算内确认两侧已登记（0x03 ready=2）",
                    ex);
            }
            _log?.Invoke($"[negotiate] 中继会话就绪 {offer.RelayEndPoint} session={offer.Session}");
            Diag("relay_ready_confirmed", null,
                ("punch_session", offer.Session),
                ("relay_endpoint", offer.RelayEndPoint.ToString()),
                ("relay_transport", "udp"),
                ("initiator_side", relay.IsInitiatorSide),
                ("elapsed_ms", readySw.ElapsedMilliseconds));
            var relayArqSw = Stopwatch.StartNew();
            ArqConnection relayConn;
            try
            {
                relayConn = initiator
                    ? await ArqConnection.ConnectAsync(relay, _arqHandshakeOptions, ct).ConfigureAwait(false)
                    : await ArqConnection.AcceptAsync(relay, _arqHandshakeOptions, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                bool timeout = ex is TimeoutException ||
                               (ex is OperationCanceledException && !ct.IsCancellationRequested);
                string code = timeout ? DiagnosticCodes.RelayArqTimeout : DiagnosticCodes.RelayArqFailed;
                Diag("arq_handshake", code,
                    ("path", "relay"), ("ok", false), ("punch_session", offer.Session),
                    ("relay_endpoint", offer.RelayEndPoint.ToString()),
                    ("relay_transport", "udp"),
                    ("budget_ms", ArqHandshakeTimeoutMs),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", relayArqSw.ElapsedMilliseconds));
                if (timeout)
                {
                    throw new ConnectionTimeoutException(
                        DiagnosticCodes.RelayArqTimeout,
                        ConnectionPath.Relay,
                        ArqHandshakeTimeoutMs,
                        $"中继 ARQ 握手超时（{ArqHandshakeTimeoutMs / 1000} 秒）：中继信令已就绪（两侧 ready=2），但数据通道未完成可靠连接握手",
                        ex);
                }
                throw new ConnectionTimeoutException(code, ConnectionPath.Relay, ArqHandshakeTimeoutMs,
                    $"中继 ARQ 握手失败：{ex.Message}", ex);
            }
            if (sharedMode)
            {
                attachLease?.Invoke(relayInner);
            }
            else
            {
                relayInner.TakeTransportOwnership();
            }
            markHandedOff();
            LastPath = "relay";
            LastPathKind = ConnectionPath.Relay;
            LastRelayTransport = "udp";
            Diag("arq_handshake", null,
                ("path", "relay"), ("ok", true), ("punch_session", offer.Session),
                ("relay_endpoint", offer.RelayEndPoint.ToString()),
                ("relay_transport", "udp"),
                ("arq_session", $"0x{relayConn.SessionId:X8}"),
                ("elapsed_ms", relayArqSw.ElapsedMilliseconds));
            Diag("route_selected", null,
                ("path", "relay"),
                ("relay_transport", "udp"),
                ("auth_mode", LastAuthMode),
                ("same_owner", LastSameOwner),
                ("punch_session", offer.Session),
                ("relay_endpoint", offer.RelayEndPoint.ToString()),
                ("arq_session", $"0x{relayConn.SessionId:X8}"),
                ("elapsed_ms", _diagSw.ElapsedMilliseconds));
            return relayConn;
        }
        catch
        {
            await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private UnifiedUdpOptions BuildUdpOptions(string deviceId, bool isHost, out bool lanActive)
    {
        lanActive = _lan?.Enabled == true && _lan.Identity is not null && _lan.Identity.DeviceId == deviceId &&
                    (!isHost || _lan.AdmissionPolicy != LanAdmissionPolicy.Off);
        if (!lanActive)
        {
            if (_lan?.Enabled == true)
            {
                _log?.Invoke("[negotiate] LAN 配置与设备身份不匹配或策略为 Off，本次仅使用 WAN 路径");
            }
            return new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Any,
                Port = 0,
                EnableLan = false,
                ReuseAddress = true,
                SocketReceiveBufferBytes = _transportOptions.SocketReceiveBufferBytes,
                SocketSendBufferBytes = _transportOptions.SocketSendBufferBytes,
            };
        }
#pragma warning disable CS8602
        return new UnifiedUdpOptions
        {
            BindAddress = _lan.BindAddress,
            Port = _lan.Port,
            EnableLan = true,
            ReuseAddress = _lan.ReuseAddress,
            ExclusiveAddressUse = !_lan.ReuseAddress,
            MulticastLoopback = _lan.MulticastLoopback,
            IncludeLoopbackInterfaces = _lan.IncludeLoopbackInterfaces,
            LanPort = _lan.Port,
            ExtraDiscoveryEndpoints = _lan.ExtraDiscoveryEndpoints,
            SocketReceiveBufferBytes = _transportOptions.SocketReceiveBufferBytes,
            SocketSendBufferBytes = _transportOptions.SocketSendBufferBytes,
        };
#pragma warning restore CS8602
    }

    private static TransportOptions WithConnectTimeout(TransportOptions options, int connectTimeoutMs) => new()
    {
        ConnectTimeoutMs = Math.Min(options.ConnectTimeoutMs, connectTimeoutMs),
        ConnectRetryIntervalUs = options.ConnectRetryIntervalUs,
        InitialCwnd = options.InitialCwnd,
        MinCwnd = options.MinCwnd,
        MaxCwnd = options.MaxCwnd,
        InitialSsthresh = options.InitialSsthresh,
        MaxUnackedPerChannel = options.MaxUnackedPerChannel,
        InitialRtoUs = options.InitialRtoUs,
        MinRtoUs = options.MinRtoUs,
        MaxRtoUs = options.MaxRtoUs,
        MinRetransmitIntervalUs = options.MinRetransmitIntervalUs,
        MaxBurstPackets = options.MaxBurstPackets,
        PingIntervalMs = options.PingIntervalMs,
        IdleTimeoutMs = options.IdleTimeoutMs,
        SocketReceiveBufferBytes = options.SocketReceiveBufferBytes,
        SocketSendBufferBytes = options.SocketSendBufferBytes,
        MaxOutOfOrderPackets = options.MaxOutOfOrderPackets,
    };

    /// <summary>本机/LAN 直连调试入口（不经服务器）。</summary>
    public async Task<ArqConnection> ConnectDirectAsync(IPEndPoint remote, int localPort = 0, CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, localPort), remote, _transportOptions);
        return await ArqConnection.ConnectAsync(link, _transportOptions, ct).ConfigureAwait(false);
    }

    public async Task<ArqConnection> AcceptDirectAsync(int localPort, CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, localPort), options: _transportOptions);
        return await ArqConnection.AcceptAsync(link, _transportOptions, ct).ConfigureAwait(false);
    }

    private static byte[] SessionTag(string sessionId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId));
        return hash[..8];
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
