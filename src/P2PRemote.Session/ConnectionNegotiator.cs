using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;

namespace P2PRemote.Session;

/// <summary>
/// 会话连接建立：打洞优先，失败自动回退中继。
/// 流程：绑定 UDP → 向打洞服务登记（device_id/device_secret，拿到 NAT 映射）→ 请求/等待打洞指令
/// （服务端生成 session，下发对端地址与中继地址）→ 共享同一 socket 发探测包 → 成功则在 3 秒内尝试直连 ARQ；
/// 探测失败或直连握手失败则用服务端下发的 session 在新 socket 上向中继登记后建 ARQ（避免直连残留包混入）。
/// </summary>
public sealed class ConnectionNegotiator : IAsyncDisposable
{
    private const int DirectHandshakeTimeoutMs = 3000;

    private readonly ServerEndpoints _endpoints;
    private readonly TransportOptions _transportOptions;
    private readonly TransportOptions _directTransportOptions;
    private readonly Action<string>? _log;

    public ConnectionNegotiator(ServerEndpoints? endpoints = null, TransportOptions? transportOptions = null, Action<string>? log = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        _transportOptions = transportOptions ?? new TransportOptions();
        _directTransportOptions = WithConnectTimeout(_transportOptions, DirectHandshakeTimeoutMs);
        _log = log;
    }

    /// <summary>主动发起到目标设备（9 位设备码）的连接。</summary>
    public async Task<ArqConnection> ConnectAsync(string deviceId, string deviceSecret, string targetDeviceId, CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), options: _transportOptions);
        await using var punch = new PunchClient(link, _endpoints, deviceId, deviceSecret);
        try
        {
            var registration = await punch.RegisterAsync(ct).ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
            var offer = await punch.RequestPunchAsync(targetDeviceId, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            return await EstablishAsync(link, punch, offer, initiator: true, deviceId, ct).ConfigureAwait(false);
        }
        catch
        {
            await punch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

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
