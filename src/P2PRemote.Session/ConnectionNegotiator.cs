using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Auth;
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
/// 会话连接建立：打洞优先，失败自动回退中继。
/// 流程：绑定 UDP → 向打洞服务登记（device_id/device_secret，拿到 NAT 映射）→ 请求/等待打洞指令
/// （服务端生成 session，下发对端地址与中继地址）→ 共享同一 socket 发探测包 → 成功则在 3 秒内尝试直连 ARQ；
/// 探测失败或直连握手失败则用服务端下发的 session 在新 socket 上向中继登记后建 ARQ（避免直连残留包混入）。
/// 跨账号场景：调用方提供目标设备连接密码时，先调用 Auth /api/device/authorize 取票（绑定本机 device_id），
/// 再在 Punch connect 携带 ticket；票据被拒/过期时自动重新取票重试一次。同账号不传密码即保持免密路径。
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

    /// <summary>最近一次连接/接受时服务端下发的同账号标记（同账号免密=true，跨账号授权=false），未知为 null。</summary>
    public bool? LastSameOwner { get; private set; }

    public ConnectionNegotiator(ServerEndpoints? endpoints = null, TransportOptions? transportOptions = null, Action<string>? log = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        _transportOptions = transportOptions ?? new TransportOptions();
        _directTransportOptions = WithConnectTimeout(_transportOptions, DirectHandshakeTimeoutMs);
        _log = log;
    }

    /// <summary>主动发起到目标设备（9 位设备码）的连接，免密路径（同账号或服务端不要求票据的场景）。</summary>
    public Task<ArqConnection> ConnectAsync(string deviceId, string deviceSecret, string targetDeviceId, CancellationToken ct = default)
        => ConnectAsync(deviceId, deviceSecret, targetDeviceId, connectionPassword: null, ct);

    /// <summary>
    /// 主动发起到目标设备（9 位设备码）的连接。
    /// connectionPassword 非空视为跨账号“设备码 + 密码”授权：先取票再在 connect 携带 ticket；
    /// 票据被拒/过期时自动重新取票重试一次；null/空保持免密路径。
    /// </summary>
    public async Task<ArqConnection> ConnectAsync(
        string deviceId,
        string deviceSecret,
        string targetDeviceId,
        string? connectionPassword,
        CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), options: _transportOptions);
        await using var punch = new PunchClient(link, _endpoints, deviceId, deviceSecret);
        try
        {
            var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
            var offer = await RequestPunchWithAuthorizationAsync(deviceId, targetDeviceId, connectionPassword, punch, ct).ConfigureAwait(false);
            return await EstablishAsync(link, punch, offer, initiator: true, deviceId, ct).ConfigureAwait(false);
        }
        catch
        {
            await punch.DisposeAsync().ConfigureAwait(false);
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
            AuthorizeResult auth = await AuthorizeAsync(deviceId, targetDeviceId, connectionPassword, ct).ConfigureAwait(false);
            if (!auth.Ok)
            {
                throw CreateAuthorizeException(auth);
            }
            _log?.Invoke($"[negotiate] 已获取连接授权票据 target={targetDeviceId} expires_in={auth.ExpiresInSeconds}s");
            try
            {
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

    /// <summary>作为被控设备等待远端发起（设备码+密码/同账号场景）。</summary>
    public async Task<ArqConnection> AcceptAsync(string deviceId, string deviceSecret, CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), options: _transportOptions);
        await using var punch = new PunchClient(link, _endpoints, deviceId, deviceSecret);
        try
        {
            var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
            var offer = await punch.WaitPunchAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            return await EstablishAsync(link, punch, offer, initiator: false, deviceId, ct).ConfigureAwait(false);
        }
        catch
        {
            await punch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<ArqConnection> EstablishAsync(
        UdpDatagramLink link,
        PunchClient punch,
        PunchOffer offer,
        bool initiator,
        string deviceId,
        CancellationToken ct)
    {
        LastSameOwner = offer.SameOwner;
        if (offer.Direct && offer.PeerEndPoint is not null)
        {
            _log?.Invoke($"[negotiate] 会话 {offer.Session}，尝试打洞直连 {offer.PeerEndPoint}");
            bool punched = await punch.ProbeAsync(offer.PeerEndPoint, SessionTag(offer.Session), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            await punch.DetachLinkAsync().ConfigureAwait(false);
            if (punched)
            {
                _log?.Invoke("[negotiate] 打洞探测成功，尝试建立直连 ARQ");
                try
                {
                    link.RemoteEndPoint = offer.PeerEndPoint;
                    ArqConnection direct;
                    if (initiator)
                    {
                        direct = await ArqConnection.ConnectAsync(link, _directTransportOptions, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        directCts.CancelAfter(DirectHandshakeTimeoutMs);
                        direct = await ArqConnection.AcceptAsync(link, _transportOptions, directCts.Token).ConfigureAwait(false);
                    }
                    _log?.Invoke("[negotiate] 打洞成功，建立直连 ARQ");
                    return direct;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _log?.Invoke("[negotiate] 直连 ARQ 握手超时，回退中继");
                }
                catch (TimeoutException ex)
                {
                    _log?.Invoke($"[negotiate] 直连 ARQ 握手失败（{ex.Message}），回退中继");
                }
                catch (TransportException ex)
                {
                    _log?.Invoke($"[negotiate] 直连 ARQ 握手失败（{ex.Message}），回退中继");
                }
            }
            else
            {
                _log?.Invoke("[negotiate] 打洞失败，回退中继");
            }
        }
        else
        {
            await punch.DetachLinkAsync().ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 会话 {offer.Session}，使用中继 {offer.RelayEndPoint}");
        }

        // 回退中继时改用独立的新 socket：避免对端仍在尝试的直连 ARQ 数据包打到旧 socket 上，
        // 被中继链路当成原始 payload 交给 ARQ（两侧会话/路径不一致时会互相卡死）。
        await link.DisposeAsync().ConfigureAwait(false);
        link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), options: _transportOptions);
        var relay = new RelayDatagramLink(link, offer.RelayEndPoint, offer.Session, deviceId, ownsInner: true);
        try
        {
            await relay.WaitReadyAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 中继会话就绪 {offer.RelayEndPoint} session={offer.Session}");
            return initiator
                ? await ArqConnection.ConnectAsync(relay, _transportOptions, ct).ConfigureAwait(false)
                : await ArqConnection.AcceptAsync(relay, _transportOptions, ct).ConfigureAwait(false);
        }
        catch
        {
            await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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
