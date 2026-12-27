using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Auth;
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

/// <summary>
/// 会话连接建立：选路 LAN Direct &gt; WAN Direct &gt; Relay。
/// 单 UDP socket 统一承载 Punch 注册/心跳/探测、LAN 发现（UDP 47820 广播+组播 TTL=1）、
/// 直连 ARQ 与中继数据；LAN 发现窗口 800ms、LAN 建链 1200ms、发现缓存 10 分钟。
/// LAN 设备先校验 Ed25519 公钥（服务端注册值优先，否则 TOFU 固定）；被拒/忙/公钥不一致不回退 WAN/中继。
/// WAN 路径保持原有流程：打洞直连优先，探测或 ARQ 握手失败回退中继；跨账号自动取票并在票据被拒时重取一次。
/// </summary>
public sealed class ConnectionNegotiator : IAsyncDisposable
{
    private const int DirectHandshakeTimeoutMs = 3000;
    private static readonly TimeSpan PunchRequestTimeout = TimeSpan.FromSeconds(8);
    private const string CrossAccountTicketRequiredError = "跨账号连接需要设备密码授权票据";
    private const string TicketRejectedError = "连接授权无效或已过期";
    private const string AuthServiceUnavailableError = "授权服务暂不可用";

    private readonly ServerEndpoints _endpoints;
    private readonly TransportOptions _transportOptions;
    private readonly TransportOptions _directTransportOptions;
    private readonly Action<string>? _log;
    private readonly LanDirectOptions? _lan;
    private readonly Action<ConnectionProgress>? _onProgress;
    private long _progressSequence;
    private bool _hostBusy;

    /// <summary>最近一次连接/接受时服务端下发的同账号标记（同账号免密=true，跨账号授权=false），未知为 null。</summary>
    public bool? LastSameOwner { get; private set; }

    /// <summary>最近一次成功建立连接的实际路径：lan / direct / relay。</summary>
    public string? LastPath { get; private set; }

    /// <summary>最近一次成功建立连接的类型化路径（供 UI 与等待状态机使用，未知为 Unknown）。</summary>
    public ConnectionPath LastPathKind { get; private set; } = ConnectionPath.Unknown;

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
        Action<ConnectionProgress>? onProgress = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        _transportOptions = transportOptions ?? new TransportOptions();
        _directTransportOptions = WithConnectTimeout(_transportOptions, DirectHandshakeTimeoutMs);
        _log = log;
        _lan = lan;
        _onProgress = onProgress;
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
        var transport = new UnifiedUdpTransport(BuildUdpOptions(deviceId, isHost: false, out bool lanActive));
        bool handedOff = false;
        try
        {
            transport.RegisterRelayEndPoint(_endpoints.RelayEndPoint);
            _log?.Invoke($"[negotiate] 统一 UDP socket 已绑定 {transport.LocalEndPoint}（LAN={(lanActive ? "on" : "off")}）");
            ReportProgress(ConnectionStage.Preparing, ConnectionPath.Unknown, "正在准备连接…");

            if (lanActive && _lan?.Identity is { } identity && identity.DeviceId == deviceId)
            {
                var lanClient = new LanDiscoveryClient(transport, _lan, identity, _log);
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
                            return lanConnection;
                        }
                        _log?.Invoke("[negotiate] LAN 直连建链超时/失败，回退 WAN 打洞");
                        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网直连失败，切换 WAN 打洞…");
                    }
                    else
                    {
                        _log?.Invoke("[negotiate] LAN 未发现目标（800ms 窗口），回退 WAN 打洞");
                        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网未发现目标，切换 WAN 打洞…");
                    }
                }
                catch (LanConnectException)
                {
                    // 被拒/忙/公钥不一致/签名失败：按策略不回退 WAN/中继。
                    throw;
                }
            }

            var punchLink = transport.CreatePunchLink(_endpoints.PunchEndPoint);
            await using var punch = new PunchClient(punchLink, _endpoints, deviceId, deviceSecret);
            try
            {
                ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在向打洞服务器登记…");
                var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
                _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
                var offer = await RequestPunchWithAuthorizationAsync(deviceId, targetDeviceId, connectionPassword, punch, ct).ConfigureAwait(false);
                return await EstablishAsync(transport, punch, offer, initiator: true, deviceId, ct, () => handedOff = true).ConfigureAwait(false);
            }
            catch
            {
                await punch.DisposeAsync().ConfigureAwait(false);
                throw;
            }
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
        // 控制端优先使用自己的 LAN 选项（含同账号 AccountToken/DeviceName），与 v0.2.2 行为一致；
        // 未提供时回退到常驻端点上的选项，避免被被控端口令覆盖导致同账号 LAN 凭据缺失。
        LanDirectOptions? lan = _lan ?? endpoint.LanOptions;
        bool lanActive = lan is { Enabled: true } && lan.Identity is not null && lan.Identity.DeviceId == deviceId && endpoint.Transport.LanEnabled;
        if (lanActive && lan!.Identity is { } identity)
        {
            try
            {
                var lanClient = new LanDiscoveryClient(endpoint.Transport, lan, identity, _log);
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
                        return lanConnection;
                    }
                    _log?.Invoke("[negotiate] LAN 直连建链超时/失败，回退 WAN 打洞");
                    ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网直连失败，切换 WAN 打洞…");
                }
                else
                {
                    _log?.Invoke("[negotiate] LAN 未发现目标（800ms 窗口），回退 WAN 打洞");
                    ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "局域网未发现目标，切换 WAN 打洞…");
                }
            }
            catch (LanConnectException)
            {
                // 被拒/忙/公钥不一致/签名失败：按策略不回退 WAN/中继。
                throw;
            }
        }

        ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在向打洞服务器登记…");
        if (!await endpoint.WaitRegisteredAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
        {
            throw new TimeoutException("等待打洞服务 registered 响应超时");
        }
        _log?.Invoke($"[negotiate] 复用常驻设备端点发起连接 device={deviceId} local={endpoint.LocalEndPoint} registered={endpoint.IsRegistered}");
        PunchOffer offer = await RequestPunchWithAuthorizationAsync(deviceId, targetDeviceId, connectionPassword, endpoint.Punch, ct).ConfigureAwait(false);
        return await EstablishAsync(endpoint.Transport, endpoint.Punch, offer, initiator: true, deviceId, ct, () => { }, sharedMode: true).ConfigureAwait(false);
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
                return await punch.RequestPunchAsync(targetDeviceId, PunchRequestTimeout, ct).ConfigureAwait(false);
            }
            catch (PunchException ex) when (ex.ServerError.Contains(CrossAccountTicketRequiredError, StringComparison.Ordinal))
            {
                throw new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.PasswordRequired,
                    "跨账号连接需要设备密码，请提供目标设备的连接密码",
                    serverError: ex.ServerError);
            }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在获取连接授权…");
            AuthorizeResult auth = await AuthorizeAsync(deviceId, targetDeviceId, connectionPassword!, ct).ConfigureAwait(false);
            if (!auth.Ok)
            {
                throw CreateAuthorizeException(auth);
            }
            _log?.Invoke($"[negotiate] 已获取连接授权票据 target={targetDeviceId} expires_in={auth.ExpiresInSeconds}s");
            try
            {
                ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在请求打洞信息…");
                return await punch.RequestPunchAsync(targetDeviceId, PunchRequestTimeout, auth.Ticket, ct).ConfigureAwait(false);
            }
            catch (PunchException ex) when (IsTicketRejected(ex) && attempt == 0)
            {
                _log?.Invoke($"[negotiate] 连接授权票据被拒（{ex.ServerError}），重新取票重试");
            }
            catch (PunchException ex) when (IsTicketRejected(ex))
            {
                throw new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.Rejected,
                    $"连接授权票据被拒: {ex.ServerError}",
                    serverError: ex.ServerError);
            }
            catch (PunchException ex) when (IsAuthServiceUnavailable(ex))
            {
                throw new ConnectionAuthorizationException(
                    ConnectionAuthorizationFailure.AuthUnavailable,
                    $"连接授权校验暂不可用: {ex.ServerError}",
                    serverError: ex.ServerError);
            }
        }

        throw new ConnectionAuthorizationException(
            ConnectionAuthorizationFailure.Rejected,
            "连接授权票据被拒: 重新取票后仍未通过校验");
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
        var transport = new UnifiedUdpTransport(BuildUdpOptions(deviceId, isHost: true, out bool lanActive));
        bool handedOff = false;
        try
        {
            transport.RegisterRelayEndPoint(_endpoints.RelayEndPoint);
            _log?.Invoke($"[negotiate] 统一 UDP socket 已绑定 {transport.LocalEndPoint}（LAN={(lanActive ? "on" : "off")}）");

            var punchLink = transport.CreatePunchLink(_endpoints.PunchEndPoint);
            await using var punch = new PunchClient(punchLink, _endpoints, deviceId, deviceSecret);
            try
            {
                using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                LanHostListener? listener = null;
                Task<LanAcceptResult?>? lanTask = null;
                if (lanActive && _lan?.Identity is { } identity && _lan.AdmissionPolicy != LanAdmissionPolicy.Off)
                {
                    listener = new LanHostListener(transport, _lan, identity, _log, () => _hostBusy);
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
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<LanAcceptResult?>? lanTask = null;
            if (lanActive)
            {
                try
                {
                    var listener = new LanHostListener(endpoint.Transport, lan!, lan!.Identity!, _log, () => endpoint.IsSessionBusy || _hostBusy);
                    lanTask = Task.Run(() => listener.WaitForConnectionAsync(attemptCts.Token), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[negotiate] 启动 LAN 监听失败，仅使用 WAN: {ex.Message}");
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
            attemptCts.Cancel();
            IDisposable? sessionLease = endpoint.TryAcquireSession();
            if (sessionLease is null)
            {
                _log?.Invoke($"[negotiate] 本机会话占用中，丢弃入站连接 offer session={offer.Session}");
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
        int timeoutMs = Math.Max(100, lan?.EstablishTimeoutMs ?? LanConstants.EstablishTimeoutMs);
        TransportOptions options = WithConnectTimeout(_transportOptions, Math.Min(timeoutMs, LanConstants.EstablishTimeoutMs));
        using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        acceptCts.CancelAfter(timeoutMs);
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
            return conn;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"LAN 直连 ARQ 握手超时（{timeoutMs} ms）");
        }
        catch (TimeoutException ex)
        {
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
        var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
        _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
        return await punch.WaitPunchAsync(waitTimeout, ct).ConfigureAwait(false);
    }

    private async Task<ArqConnection> AcceptLanArqAsync(UnifiedUdpTransport transport, LanAcceptResult accepted, CancellationToken ct)
    {
        var link = transport.CreateDirectLink(accepted.PeerEndPoint);
        link.RemoteEndPoint = accepted.PeerEndPoint;
        int timeoutMs = Math.Max(100, _lan?.EstablishTimeoutMs ?? LanConstants.EstablishTimeoutMs);
        TransportOptions options = WithConnectTimeout(_transportOptions, Math.Min(timeoutMs, LanConstants.EstablishTimeoutMs));
        using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        acceptCts.CancelAfter(timeoutMs);
        try
        {
            ArqConnection conn = await ArqConnection.AcceptAsync(link, options, acceptCts.Token).ConfigureAwait(false);
            link.TakeTransportOwnership();
            _log?.Invoke($"[negotiate] LAN 直连成功（被控端） peer={accepted.ControllerDeviceId} @ {accepted.PeerEndPoint}");
            return conn;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"LAN 直连 ARQ 握手超时（{timeoutMs} ms）");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"LAN 直连 ARQ 握手失败: {ex.Message}");
        }
    }

    private async Task<ArqConnection> EstablishAsync(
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
        if (offer.Direct && offer.PeerEndPoint is not null)
        {
            _log?.Invoke($"[negotiate] 会话 {offer.Session}，尝试打洞直连 {offer.PeerEndPoint}");
            ReportProgress(ConnectionStage.Punching, ConnectionPath.Unknown, "正在打洞探测…");
            bool punched = await punch.ProbeAsync(offer.PeerEndPoint, SessionTag(offer.Session), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            if (!sharedMode)
            {
                await punch.DetachLinkAsync().ConfigureAwait(false);
            }
            if (punched)
            {
                _log?.Invoke("[negotiate] 打洞探测成功，尝试建立直连 ARQ");
                ReportProgress(ConnectionStage.Direct, ConnectionPath.WanDirect, "正在建立直连…");
                var directLink = transport.CreateDirectLink(offer.PeerEndPoint);
                directLink.RemoteEndPoint = offer.PeerEndPoint;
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
                    return direct;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _log?.Invoke("[negotiate] 直连 ARQ 握手超时，回退中继");
                    ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
                }
                catch (TimeoutException ex)
                {
                    _log?.Invoke($"[negotiate] 直连 ARQ 握手失败（{ex.Message}），回退中继");
                    ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
                }
                catch (TransportException ex)
                {
                    _log?.Invoke($"[negotiate] 直连 ARQ 握手失败（{ex.Message}），回退中继");
                    ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "直连不可用，切换中继…");
                }
            }
            else
            {
                _log?.Invoke("[negotiate] 打洞失败，回退中继");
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
            ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "正在建立中继会话…");
        }

        // 中继回退复用同一 UDP socket（单 socket 统一承载）：路由按来源端点把中继服务端数据送入中继通道，
        // 与直连 ARQ 通道隔离，残留直连包不会混入中继载荷。
        var relayInner = transport.CreateRelayLink(offer.RelayEndPoint);
        relayInner.RemoteEndPoint = offer.RelayEndPoint;
        var relay = new RelayDatagramLink(relayInner, offer.RelayEndPoint, offer.Session, deviceId, ownsInner: true);
        try
        {
            ReportProgress(ConnectionStage.Relay, ConnectionPath.Relay, "正在建立中继会话…");
            await relay.WaitReadyAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 中继会话就绪 {offer.RelayEndPoint} session={offer.Session}");
            ArqConnection relayConn = initiator
                ? await ArqConnection.ConnectAsync(relay, _transportOptions, ct).ConfigureAwait(false)
                : await ArqConnection.AcceptAsync(relay, _transportOptions, ct).ConfigureAwait(false);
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
