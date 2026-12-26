using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;

namespace P2PRemote.Session;

/// <summary>
/// 会话连接建立：打洞优先，失败自动回退中继。
/// 流程：绑定 UDP → 向打洞服务登记（拿到 NAT 映射与中继地址）→ 请求/等待打洞指令 →
/// 共享同一 socket 发探测包 → 成功则直连 ARQ；失败或服务端直接下发中继地址则套中继封装后建 ARQ。
/// </summary>
public sealed class ConnectionNegotiator : IAsyncDisposable
{
    private readonly ServerEndpoints _endpoints;
    private readonly TransportOptions _transportOptions;
    private readonly Action<string>? _log;

    public ConnectionNegotiator(ServerEndpoints? endpoints = null, TransportOptions? transportOptions = null, Action<string>? log = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        _transportOptions = transportOptions ?? new TransportOptions();
        _log = log;
    }

    /// <summary>主动发起到目标设备（9 位设备码）的连接。</summary>
    public async Task<ArqConnection> ConnectAsync(string deviceId, string token, string targetDeviceId, string sessionId, CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), options: _transportOptions);
        await using var punch = new PunchClient(link, _endpoints, deviceId, token);
        try
        {
            await punch.RegisterAsync(ct).ConfigureAwait(false);
            var offer = await punch.RequestPunchAsync(targetDeviceId, sessionId, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            return await EstablishAsync(link, punch, offer, initiator: true, sessionId, ct).ConfigureAwait(false);
        }
        catch
        {
            await punch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>作为被控设备等待远端发起（设备码+密码/同账号场景）。</summary>
    public async Task<ArqConnection> AcceptAsync(string deviceId, string token, string sessionId, CancellationToken ct = default)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), options: _transportOptions);
        await using var punch = new PunchClient(link, _endpoints, deviceId, token);
        try
        {
            await punch.RegisterAsync(ct).ConfigureAwait(false);
            var offer = await punch.WaitPunchAsync(sessionId, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            return await EstablishAsync(link, punch, offer, initiator: false, sessionId, ct).ConfigureAwait(false);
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
        string sessionId,
        CancellationToken ct)
    {
        if (offer.Direct && offer.PeerEndPoint is not null)
        {
            _log?.Invoke($"[negotiate] 尝试打洞直连 {offer.PeerEndPoint}");
            bool punched = await punch.ProbeAsync(offer.PeerEndPoint, SessionTag(sessionId), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            await punch.DetachLinkAsync().ConfigureAwait(false);
            if (punched)
            {
                _log?.Invoke("[negotiate] 打洞成功，建立直连 ARQ");
                link.RemoteEndPoint = offer.PeerEndPoint;
                return initiator
                    ? await ArqConnection.ConnectAsync(link, _transportOptions, ct).ConfigureAwait(false)
                    : await ArqConnection.AcceptAsync(link, _transportOptions, ct).ConfigureAwait(false);
            }
            _log?.Invoke("[negotiate] 打洞失败，回退中继");
        }
        else
        {
            await punch.DetachLinkAsync().ConfigureAwait(false);
            _log?.Invoke($"[negotiate] 使用中继 {offer.RelayEndPoint}");
        }

        var relay = new RelayDatagramLink(link, offer.RelayEndPoint, SessionGuid(sessionId), ownsInner: true);
        return initiator
            ? await ArqConnection.ConnectAsync(relay, _transportOptions, ct).ConfigureAwait(false)
            : await ArqConnection.AcceptAsync(relay, _transportOptions, ct).ConfigureAwait(false);
    }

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

    private static Guid SessionGuid(string sessionId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId));
        return new Guid(hash.AsSpan(0, 16));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
