using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using P2PRemote.Crypto;
using P2PRemote.Transport;

namespace P2PRemote.Session.Punch;

public sealed record PunchRegistration(IPEndPoint Observed, IPEndPoint Relay);

public sealed record PunchOffer(
    string Session,
    IPEndPoint? PeerEndPoint,
    IPEndPoint RelayEndPoint,
    bool IsInitiator,
    bool SameOwner,
    bool E2e = false,
    string? PeerDeviceId = null,
    string? PeerIdentity = null,
    string? SigKeyId = null,
    long Expires = 0)
{
    public bool Direct => PeerEndPoint is not null;
}

/// <summary>打洞服务返回 type:error 时抛出；<see cref="ServerError"/> 为服务端原始错误文本，<see cref="Code"/> 为服务端错误码（如有）。</summary>
public sealed class PunchException : InvalidOperationException
{
    public PunchException(string message, string serverError, string? code = null) : base(message)
    {
        ServerError = serverError;
        Code = code;
    }

    public string ServerError { get; }
    public string? Code { get; }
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
/// </summary>
public sealed class PunchClient : IAsyncDisposable
{
    private static byte[] ProbeMagic => "PPRB"u8.ToArray();
    private const int ProbeTagLength = 8;
    private const int RegisterRetryMs = 500;

    private readonly IDatagramLink _link;
    private readonly ServerEndpoints _endpoints;
    private readonly string _deviceId;
    private readonly string _deviceSecret;
    private readonly string? _identityPub;
    private readonly Channel<JsonDocument> _messages = Channel.CreateUnbounded<JsonDocument>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readTask;
    private readonly Task _heartbeatTask;
    private readonly TaskCompletionSource<bool> _probeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _probeTag;
    private readonly object _seenGate = new();
    private readonly HashSet<string> _seenSessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private IPEndPoint? _serverRelayEndPoint;
    private volatile bool _heartbeatEnabled = true;
    private int _onlineDevices = -1;
    private bool _detached;
    private int _disposed;

    public PunchClient(IDatagramLink link, ServerEndpoints endpoints, string deviceId, string deviceSecret, string? identityPub = null)
    {
        _link = link;
        _endpoints = endpoints;
        _deviceId = deviceId;
        _deviceSecret = deviceSecret;
        _identityPub = identityPub;
        _link.RemoteEndPoint = endpoints.PunchEndPoint;
        _readTask = Task.Run(ReadLoopAsync);
        _heartbeatTask = Task.Run(HeartbeatLoopAsync);
    }

    public IPEndPoint? ObservedEndPoint { get; private set; }

    /// <summary>服务端在 punch/incoming 中下发的中继地址；尚未收到时为配置默认值。</summary>
    public IPEndPoint RelayEndPoint => _serverRelayEndPoint ?? _endpoints.RelayEndPoint;

    /// <summary>最近一次 heartbeat_ack 中的在线设备数；-1 表示尚未收到。</summary>
    public int OnlineDevices => Volatile.Read(ref _onlineDevices);

    public async Task<PunchRegistration> RegisterAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                await SendRegisterAsync(timeout.Token).ConfigureAwait(false);
                JsonDocument? doc = await TryReadMessageAsync(RegisterRetryMs, timeout.Token).ConfigureAwait(false);
                if (doc is null)
                {
                    continue;
                }
                using (doc)
                {
                    var root = doc.RootElement;
                    string type = GetType(root);
                    if (type == "registered")
                    {
                        string? host = GetString(root, "your_ip");
                        int? port = GetInt(root, "your_port");
                        if (host is null || port is null || !IPAddress.TryParse(host, out var ip))
                        {
                            throw new InvalidDataException("注册响应缺少有效 your_ip/your_port");
                        }
                        var observed = new IPEndPoint(ip, port.Value);
                        ObservedEndPoint = observed;
                        return new PunchRegistration(observed, RelayEndPoint);
                    }
                    if (type == "error")
                    {
                        string error = GetString(root, "error") ?? "未知错误";
                        throw new PunchException($"打洞注册失败: {error}", error, GetString(root, "code"));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待打洞服务 registered 响应超时");
        }
    }

    /// <summary>主动发起方（免密路径）：同账号直接 connect，跨账号由服务端拒绝并抛出 <see cref="PunchException"/>。</summary>
    public Task<PunchOffer> RequestPunchAsync(string targetDeviceId, TimeSpan timeout, CancellationToken ct = default)
        => RequestPunchAsync(targetDeviceId, timeout, ticket: null, ct);

    /// <summary>
    /// 主动发起方：请求与目标设备打洞，等待服务端下发的 session 与对端/中继地址。
    /// ticket 非空时随 connect 携带，用于跨账号授权（同账号可传 null）。
    /// </summary>
    public async Task<PunchOffer> RequestPunchAsync(string targetDeviceId, TimeSpan timeout, string? ticket, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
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
        await SendJsonAsync(request, ct).ConfigureAwait(false);

        try
        {
            while (true)
            {
                var doc = await _messages.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                using (doc)
                {
                    var root = doc.RootElement;
                    string type = GetType(root);
                    if (type == "punch")
                    {
                        return ParseOffer(root, fallbackInitiator: true);
                    }
                    if (type == "error")
                    {
                        string error = GetString(root, "error") ?? "未知错误";
                        throw new PunchException($"打洞协调失败: {error}", error, GetString(root, "code"));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待打洞服务 punch 响应超时");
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
                var doc = await _messages.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                using (doc)
                {
                    var root = doc.RootElement;
                    string type = GetType(root);
                    if (type is "incoming" or "punch")
                    {
                        return ParseOffer(root, fallbackInitiator: false);
                    }
                    if (type == "error")
                    {
                        string error = GetString(root, "error") ?? "未知错误";
                        throw new PunchException($"打洞协调失败: {error}", error, GetString(root, "code"));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待对端 incoming 打洞指令超时");
        }
    }

    private PunchOffer ParseOffer(JsonElement root, bool fallbackInitiator)
    {
        string messageType = GetType(root);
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
        bool relayHostValidIp = relayHost is not null && IPAddress.TryParse(relayHost, out _);
        if (relayHost is not null && relayPort is int rp && IPAddress.TryParse(relayHost, out var relayIp))
        {
            relay = new IPEndPoint(relayIp, rp);
        }
        _serverRelayEndPoint = relay;

        bool sameOwner = root.TryGetProperty("same_owner", out var so) && so.ValueKind == JsonValueKind.True;
        bool isInitiator = fallbackInitiator;
        if (root.TryGetProperty("initiator", out var ini) &&
            (ini.ValueKind == JsonValueKind.True || ini.ValueKind == JsonValueKind.False))
        {
            isInitiator = ini.GetBoolean();
        }

        bool e2e = root.TryGetProperty("e2e", out var e2eEl) && e2eEl.ValueKind == JsonValueKind.True;
        if (!e2e)
        {
            if (_endpoints.RequireE2E)
            {
                throw new PeerE2eUnavailableException();
            }
            return new PunchOffer(session, peer, relay, isInitiator, sameOwner);
        }

        // E2E：按 AGENT_OPERATION_ARCH.md §9.2.4 校验签名与字段，任一失败中止连接（不探测、不建 ARQ）。
        string? peerDeviceId = GetString(root, "peer_device_id");
        string? peerIdentity = GetString(root, "peer_identity");
        string? sigAlg = GetString(root, "sig_alg");
        string? sigKeyId = GetString(root, "sig_key_id");
        string? serverSig = GetString(root, "server_sig");
        long? expires = root.TryGetProperty("expires", out var expEl) && expEl.ValueKind == JsonValueKind.Number && expEl.TryGetInt64(out long exp)
            ? exp
            : null;

        if (!IsLowerHex(session, 32))
        {
            throw new PunchOfferAuthenticationException("Punch session 非 32 位十六进制");
        }
        if (!string.IsNullOrEmpty(peerDeviceId) && peerDeviceId.Length == 9 && peerDeviceId.All(char.IsDigit) &&
            string.Equals(peerDeviceId, _deviceId, StringComparison.Ordinal))
        {
            throw new PunchOfferAuthenticationException("Punch 下发的对端设备 ID 为本机设备");
        }
        if (peerDeviceId is null || peerDeviceId.Length != 9 || !peerDeviceId.All(char.IsDigit))
        {
            throw new PunchOfferAuthenticationException("Punch 下发的 peer_device_id 无效");
        }
        if (peerIdentity is null || !Base64Url.TryDecode(peerIdentity, out byte[] peerPub) || peerPub.Length != Ed25519.PublicKeySize)
        {
            throw new PunchOfferAuthenticationException("Punch 下发的 peer_identity 无效");
        }
        if (string.IsNullOrEmpty(_identityPub))
        {
            throw new PunchOfferAuthenticationException("本机缺少设备身份公钥，无法校验 Punch 身份绑定");
        }
        if (!string.Equals(sigAlg, PunchIdentityVerifier.SigAlgEd25519, StringComparison.Ordinal))
        {
            throw new PunchOfferAuthenticationException("Punch 签名算法不受支持");
        }
        if (string.IsNullOrEmpty(sigKeyId) || string.IsNullOrEmpty(serverSig))
        {
            throw new PunchOfferAuthenticationException("Punch 身份字段缺少 sig_key_id/server_sig");
        }
        if (expires is null)
        {
            throw new PunchOfferAuthenticationException("Punch 身份字段缺少 expires");
        }
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (expires.Value < nowMs - _endpoints.PunchOfferClockSkewSeconds * 1000L)
        {
            throw new PunchOfferAuthenticationException("Punch 下发的身份绑定已过期");
        }
        long maxExpires = nowMs + (_endpoints.PunchOfferMaxTtlSeconds + _endpoints.PunchOfferClockSkewSeconds) * 1000L;
        if (expires.Value > maxExpires)
        {
            throw new PunchOfferAuthenticationException("Punch 下发的身份绑定有效期异常（超出允许上限）");
        }
        lock (_seenGate)
        {
            if (!_seenSessions.Add(session))
            {
                throw new PunchOfferAuthenticationException("Punch session 重复（疑似重放）");
            }
            _seenOrder.Enqueue(session);
            while (_seenOrder.Count > 1024)
            {
                string old = _seenOrder.Dequeue();
                _seenSessions.Remove(old);
            }
        }
        if (!root.TryGetProperty("same_owner", out var sameEl) || (sameEl.ValueKind != JsonValueKind.True && sameEl.ValueKind != JsonValueKind.False))
        {
            throw new PunchOfferAuthenticationException("Punch 响应缺少 same_owner");
        }
        if (!root.TryGetProperty("initiator", out var initEl) || (initEl.ValueKind != JsonValueKind.True && initEl.ValueKind != JsonValueKind.False))
        {
            throw new PunchOfferAuthenticationException("Punch 响应缺少 initiator");
        }
        bool initiatorField = initEl.GetBoolean();
        if (initiatorField != fallbackInitiator)
        {
            throw new PunchOfferAuthenticationException("Punch initiator 与本机角色不一致");
        }
        if (relayHost is null || relayPort is null)
        {
            throw new PunchOfferAuthenticationException("Punch 响应缺少 relay_host/relay_port");
        }
        if (!relayHostValidIp)
        {
            throw new PunchOfferAuthenticationException("Punch 下发的 relay_host 不是合法 IP 地址");
        }

        string initiatorDeviceId = isInitiator ? _deviceId : peerDeviceId;
        string responderDeviceId = isInitiator ? peerDeviceId : _deviceId;
        string initiatorIdentity = isInitiator ? _identityPub : peerIdentity;
        string responderIdentity = isInitiator ? peerIdentity : _identityPub;
        var fields = new PunchIdentityFields(
            messageType,
            session,
            initiatorDeviceId,
            responderDeviceId,
            initiatorIdentity,
            responderIdentity,
            sameOwner,
            peerDeviceId,
            peerIdentity,
            peerIpText,
            peerPort.Value,
            relayHost,
            relayPort.Value,
            isInitiator,
            E2e: true,
            expires.Value,
            sigAlg!,
            sigKeyId,
            serverSig);

        if (!PunchIdentityVerifier.VerifyCanonical(fields, _endpoints.PunchSigningPublicKeys))
        {
            throw new PunchOfferAuthenticationException("Punch 对端身份签名校验失败（可能被篡改、签名密钥未知或响应字段不一致）");
        }
        return new PunchOffer(session, peer, relay, isInitiator, sameOwner, E2e: true, peerDeviceId, peerIdentity, sigKeyId, expires.Value);
    }

    private static bool IsLowerHex(string text, int length)
    {
        if (text.Length != length)
        {
            return false;
        }
        foreach (char c in text)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 在共享链路上向对端地址发送打洞探测包（PPRB + 8 字节会话标签），
    /// 收到对端同标签探测包即认为 NAT 穿透成功。该探测格式为客户端之间约定，服务端不参与。
    /// </summary>
    public async Task<bool> ProbeAsync(IPEndPoint peer, byte[] sessionTag, TimeSpan timeout, CancellationToken ct = default)
    {
        if (sessionTag.Length != ProbeTagLength)
        {
            throw new ArgumentException("会话标签必须为 8 字节", nameof(sessionTag));
        }
        _heartbeatEnabled = false;
        _probeTag = sessionTag.ToArray();
        _link.RemoteEndPoint = peer;

        byte[] probe = new byte[ProbeMagic.Length + ProbeTagLength];
        ProbeMagic.CopyTo(probe, 0);
        sessionTag.CopyTo(probe, ProbeMagic.Length);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (!_probeSeen.Task.IsCompleted && !timeoutCts.IsCancellationRequested)
            {
                await _link.SendAsync(probe, timeoutCts.Token).ConfigureAwait(false);
                var delay = Task.Delay(80, timeoutCts.Token);
                var winner = await Task.WhenAny(_probeSeen.Task, delay).ConfigureAwait(false);
                if (winner == _probeSeen.Task)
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
        return _probeSeen.Task.IsCompletedSuccessfully;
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

    private Task SendRegisterAsync(CancellationToken ct) => SendJsonAsync(new Dictionary<string, object?>
    {
        ["type"] = "register",
        ["device_id"] = _deviceId,
        ["device_secret"] = _deviceSecret,
        ["client_version"] = P2PClientInfo.ClientVersion,
        ["caps"] = P2PClientInfo.Caps,
    }, ct);

    private async Task SendJsonAsync(Dictionary<string, object?> message, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        await _link.SendAsync(payload, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument?> TryReadMessageAsync(int timeoutMs, CancellationToken ct)
    {
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(timeoutMs);
        try
        {
            return await _messages.Reader.ReadAsync(pollCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested && _heartbeatEnabled)
            {
                await Task.Delay(10_000, _cts.Token).ConfigureAwait(false);
                if (!_heartbeatEnabled)
                {
                    break;
                }
                await SendJsonAsync(new Dictionary<string, object?>
                {
                    ["type"] = "heartbeat",
                    ["device_id"] = _deviceId,
                }, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReRegisterAfterNeedRegisterAsync()
    {
        if (_detached || !_heartbeatEnabled)
        {
            return;
        }
        try
        {
            await SendRegisterAsync(_cts.Token).ConfigureAwait(false);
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
                    var tag = _probeTag;
                    if (tag is not null && span.Slice(ProbeMagic.Length, ProbeTagLength).SequenceEqual(tag))
                    {
                        _probeSeen.TrySetResult(true);
                    }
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
                        bool needRegister = root.TryGetProperty("need_register", out var nr) && nr.ValueKind == JsonValueKind.True;
                        if (needRegister)
                        {
                            _ = Task.Run(ReRegisterAfterNeedRegisterAsync);
                        }
                    }
                    continue;
                }
                if (!_messages.Writer.TryWrite(doc))
                {
                    doc.Dispose();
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
            _messages.Writer.TryComplete();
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
        _messages.Writer.TryComplete();
        _probeSeen.TrySetCanceled();
        _cts.Dispose();
    }
}
