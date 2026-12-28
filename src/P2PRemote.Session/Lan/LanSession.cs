using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Transport;

namespace P2PRemote.Session.Lan;

public sealed record LanAcceptResult(IPEndPoint PeerEndPoint, string ControllerDeviceId, string ControllerPublicKey, string AuthMode);

/// <summary>
/// 被控端 LAN 监听：响应 lan.query（含公钥自签名），校验 lan.connect 的控制端 Ed25519 签名/TOFU、
/// 时间戳与 nonce 防重放，按准入策略校验同账号 token 或设备码+密码，返回 lan.accept/lan.reject。
/// </summary>
public sealed class LanHostListener
{
    private readonly UnifiedUdpTransport _transport;
    private readonly LanDirectOptions _options;
    private readonly LanIdentity _identity;
    private readonly LanTrustStore _trust;
    private readonly ILanAdmissionVerifier? _verifier;
    private readonly Func<bool> _isBusy;
    private readonly Action<string>? _log;
    private readonly string? _diagSession;
    private readonly Dictionary<string, long> _seenNonces = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public LanHostListener(
        UnifiedUdpTransport transport,
        LanDirectOptions options,
        LanIdentity identity,
        Action<string>? log = null,
        Func<bool>? isBusy = null,
        string? diagSession = null)
    {
        _transport = transport;
        _options = options;
        _identity = identity;
        _trust = options.TrustStore ?? LanTrustStore.Shared;
        _verifier = options.Verifier;
        _isBusy = isBusy ?? (() => false);
        _log = log;
        _diagSession = diagSession;
    }

    public async Task<LanAcceptResult?> WaitForConnectionAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var datagram in _transport.LanHostIncoming.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (datagram.Source is not IPEndPoint source)
                {
                    continue;
                }
                byte[] data = datagram.Data.ToArray();
                if (!LanProtocol.TryPeekType(data, out string type))
                {
                    continue;
                }
                if (type == LanConstants.Query)
                {
                    await HandleQueryAsync(data, source, ct).ConfigureAwait(false);
                }
                else if (type == LanConstants.Connect)
                {
                    var accepted = await HandleConnectAsync(data, source, ct).ConfigureAwait(false);
                    if (accepted is not null)
                    {
                        return accepted;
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
        return null;
    }

    private async Task HandleQueryAsync(byte[] data, IPEndPoint source, CancellationToken ct)
    {
        if (_options.AdmissionPolicy == LanAdmissionPolicy.Off || _isBusy())
        {
            // Off 不响应；忙时仍回复 busy=true，让控制端明确不回退 WAN/中继。
            if (_options.AdmissionPolicy == LanAdmissionPolicy.Off)
            {
                return;
            }
        }
        var query = LanProtocol.Deserialize<LanQueryMessage>(data);
        if (query is null || query.Version != LanConstants.ProtocolVersion || string.IsNullOrEmpty(query.Nonce) || string.IsNullOrEmpty(query.DeviceId))
        {
            return;
        }
        if (!string.IsNullOrEmpty(query.TargetDeviceId) && query.TargetDeviceId != _identity.DeviceId)
        {
            return;
        }

        bool busy = _isBusy();
        string policyWire = LanAdmissionPolicyNames.ToWire(_options.AdmissionPolicy);
        string signPayload = LanProtocol.ReplySignPayload(
            LanConstants.ProtocolVersion,
            query.Nonce,
            query.DeviceId,
            _identity.DeviceId,
            _identity.PublicKeyBase64,
            policyWire,
            busy);
        var reply = new LanReplyMessage
        {
            Version = LanConstants.ProtocolVersion,
            Nonce = query.Nonce,
            RequesterDeviceId = query.DeviceId,
            DeviceId = _identity.DeviceId,
            PublicKey = _identity.PublicKeyBase64,
            Policy = policyWire,
            Busy = busy,
            Name = _options.DeviceName,
            Signature = _identity.SignToBase64(signPayload),
        };
        await _transport.SendToAsync(LanProtocol.Serialize(reply), source, ct).ConfigureAwait(false);
        _log?.Invoke($"[lan] 回复 lan.query -> {source} requester={query.DeviceId} busy={busy}");
        DiagnosticLog.Write("host", "lan_query_reply", _diagSession, null,
            ("local_device", DiagnosticMask.DeviceId(_identity.DeviceId)),
            ("requester_device", DiagnosticMask.DeviceId(query.DeviceId)),
            ("peer_endpoint", DiagnosticMask.Endpoint(source)),
            ("busy", busy),
            ("policy", policyWire));
    }

    private async Task<LanAcceptResult?> HandleConnectAsync(byte[] data, IPEndPoint source, CancellationToken ct)
    {
        if (_options.AdmissionPolicy == LanAdmissionPolicy.Off)
        {
            return null;
        }
        var connect = LanProtocol.Deserialize<LanConnectMessage>(data);
        if (connect is null || connect.Version != LanConstants.ProtocolVersion ||
            connect.TargetDeviceId != _identity.DeviceId || string.IsNullOrEmpty(connect.DeviceId) ||
            string.IsNullOrEmpty(connect.Nonce))
        {
            return null;
        }
        string controllerId = connect.DeviceId;
        DiagnosticLog.Write("host", "lan_connect_request", _diagSession, null,
            ("controller_device", DiagnosticMask.DeviceId(controllerId)),
            ("peer_endpoint", DiagnosticMask.Endpoint(source)),
            ("auth_mode", connect.AuthMode));
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Math.Abs(now - connect.TimestampMs) > LanConstants.ClockSkewWindowMs)
        {
            LogReject(source, controllerId, "stale", "连接请求时间戳超出允许窗口");
            await SendRejectAsync(connect, source, "stale", "连接请求时间戳超出允许窗口", ct).ConfigureAwait(false);
            return null;
        }
        if (!LanProtocol.IsValidPublicKeyBase64(connect.PublicKey))
        {
            LogReject(source, controllerId, "auth_failed", "控制端公钥无效");
            await SendRejectAsync(connect, source, "auth_failed", "控制端公钥无效", ct).ConfigureAwait(false);
            return null;
        }
        string credential = connect.AuthMode switch
        {
            LanConstants.AuthToken => connect.Token ?? string.Empty,
            LanConstants.AuthPassword => connect.Password ?? string.Empty,
            _ => string.Empty,
        };
        if (string.IsNullOrEmpty(credential))
        {
            LogReject(source, controllerId, "auth_failed", "缺少认证凭据");
            await SendRejectAsync(connect, source, "auth_failed", "缺少认证凭据", ct).ConfigureAwait(false);
            return null;
        }

        string signPayload = LanProtocol.ConnectSignPayload(
            connect.Version,
            connect.Nonce,
            connect.TimestampMs,
            controllerId,
            connect.TargetDeviceId,
            connect.PublicKey,
            connect.AuthMode,
            credential);
        if (!LanProtocol.VerifyBase64(connect.PublicKey, signPayload, connect.Signature))
        {
            LogReject(source, controllerId, "signature_invalid", "控制端签名校验失败");
            await SendRejectAsync(connect, source, "signature_invalid", "控制端签名校验失败", ct).ConfigureAwait(false);
            return null;
        }

        var trustResult = _trust.VerifyOrPin(controllerId, connect.PublicKey);
        if (trustResult == LanTrustResult.Mismatch)
        {
            _log?.Invoke($"[lan] 拒绝 {controllerId}@{source}: 控制端公钥与固定值不一致");
            LogReject(source, controllerId, "trust_mismatch", "控制端公钥与已固定值不一致");
            await SendRejectAsync(connect, source, "trust_mismatch", "控制端公钥与已固定值不一致", ct).ConfigureAwait(false);
            return null;
        }
        if (trustResult == LanTrustResult.PinnedFirstUse)
        {
            _log?.Invoke($"[lan] TOFU 固定控制端公钥 device={controllerId}");
        }

        if (IsReplay(controllerId, connect.Nonce, now))
        {
            LogReject(source, controllerId, "replay", "重复的连接请求");
            await SendRejectAsync(connect, source, "replay", "重复的连接请求", ct).ConfigureAwait(false);
            return null;
        }

        if (_isBusy())
        {
            _log?.Invoke($"[lan] 拒绝 {controllerId}@{source}: 被控端正忙");
            LogReject(source, controllerId, "busy", "被控端正忙（已有远程会话）");
            await SendRejectAsync(connect, source, "busy", "被控端正忙（已有远程会话）", ct).ConfigureAwait(false);
            return null;
        }

        if (_verifier is null)
        {
            LogReject(source, controllerId, "auth_unavailable", "被控端未配置准入校验器");
            await SendRejectAsync(connect, source, "auth_unavailable", "被控端未配置准入校验器", ct).ConfigureAwait(false);
            return null;
        }

        LanAdmissionDecision decision;
        if (connect.AuthMode == LanConstants.AuthToken)
        {
            decision = await _verifier.VerifySameAccountAsync(controllerId, connect.Token ?? string.Empty, ct).ConfigureAwait(false);
        }
        else if (connect.AuthMode == LanConstants.AuthPassword)
        {
            if (_options.AdmissionPolicy != LanAdmissionPolicy.SameAccountAndDeviceCode)
            {
                LogReject(source, controllerId, "policy", "当前准入策略不允许设备码+密码连接");
                await SendRejectAsync(connect, source, "policy", "当前准入策略不允许设备码+密码连接", ct).ConfigureAwait(false);
                return null;
            }
            decision = await _verifier.VerifyPasswordAsync(controllerId, connect.Password ?? string.Empty, ct).ConfigureAwait(false);
        }
        else
        {
            LogReject(source, controllerId, "auth_failed", "未知认证方式");
            await SendRejectAsync(connect, source, "auth_failed", "未知认证方式", ct).ConfigureAwait(false);
            return null;
        }

        if (!decision.Allowed)
        {
            string reason = decision.Reason ?? "rejected";
            _log?.Invoke($"[lan] 准入拒绝 {controllerId}@{source} mode={connect.AuthMode} reason={reason}");
            LogReject(source, controllerId, reason, decision.Message ?? "准入校验未通过");
            await SendRejectAsync(connect, source, reason, decision.Message ?? "准入校验未通过", ct).ConfigureAwait(false);
            return null;
        }

        string acceptPayload = LanProtocol.AcceptSignPayload(
            LanConstants.ProtocolVersion,
            connect.Nonce,
            _identity.DeviceId,
            controllerId,
            _identity.PublicKeyBase64);
        var accept = new LanAcceptMessage
        {
            Version = LanConstants.ProtocolVersion,
            Nonce = connect.Nonce,
            DeviceId = _identity.DeviceId,
            TargetDeviceId = controllerId,
            PublicKey = _identity.PublicKeyBase64,
            Signature = _identity.SignToBase64(acceptPayload),
        };
        await _transport.SendToAsync(LanProtocol.Serialize(accept), source, ct).ConfigureAwait(false);
        _log?.Invoke($"[lan] 接受 LAN 连接来自 {controllerId}@{source}（{connect.AuthMode}）");
        DiagnosticLog.Write("host", "lan_connect_accepted", _diagSession, null,
            ("local_device", DiagnosticMask.DeviceId(_identity.DeviceId)),
            ("controller_device", DiagnosticMask.DeviceId(controllerId)),
            ("peer_endpoint", DiagnosticMask.Endpoint(source)),
            ("auth_mode", connect.AuthMode));
        return new LanAcceptResult(source, controllerId, connect.PublicKey, connect.AuthMode);
    }

    private void LogReject(IPEndPoint source, string controllerId, string reason, string message)
    {
        DiagnosticLog.Write("host", "lan_connect_rejected", _diagSession,
            string.Equals(reason, "busy", StringComparison.OrdinalIgnoreCase) ? DiagnosticCodes.LanBusy : DiagnosticCodes.LanRejected,
            ("local_device", DiagnosticMask.DeviceId(_identity.DeviceId)),
            ("controller_device", DiagnosticMask.DeviceId(controllerId)),
            ("peer_endpoint", DiagnosticMask.Endpoint(source)),
            ("reason", reason),
            ("message", DiagnosticMask.SafeText(message)));
    }

    private bool IsReplay(string deviceId, string nonce, long nowMs)
    {
        string key = deviceId + "\n" + nonce;
        lock (_gate)
        {
            var expired = _seenNonces.Where(kv => nowMs - kv.Value > LanConstants.ClockSkewWindowMs).Select(kv => kv.Key).ToList();
            foreach (string old in expired)
            {
                _seenNonces.Remove(old);
            }
            if (_seenNonces.TryGetValue(key, out long seen) && nowMs - seen <= LanConstants.ClockSkewWindowMs)
            {
                return true;
            }
            _seenNonces[key] = nowMs;
            return false;
        }
    }

    private Task SendRejectAsync(LanConnectMessage connect, IPEndPoint source, string reason, string message, CancellationToken ct)
    {
        var reject = new LanRejectMessage
        {
            Version = LanConstants.ProtocolVersion,
            Nonce = connect.Nonce,
            DeviceId = _identity.DeviceId,
            TargetDeviceId = connect.DeviceId,
            Reason = reason,
            ErrorMessage = message,
        };
        return _transport.SendToAsync(LanProtocol.Serialize(reject), source, ct).AsTask();
    }
}

/// <summary>
/// 控制端 LAN 发现与建链：广播+组播 lan.query 收集 lan.reply（800ms 窗口）→ 校验 Ed25519 公钥/TOFU →
/// 发送签名 lan.connect（携带 token 或密码）→ 收到 lan.accept（校验被控端签名）→ 在 1200ms 内完成直连 ARQ。
/// </summary>
public sealed class LanDiscoveryClient
{
    private readonly UnifiedUdpTransport _transport;
    private readonly LanDirectOptions _options;
    private readonly LanIdentity _identity;
    private readonly LanTrustStore _trust;
    private readonly LanPeerCache _cache;
    private readonly Action<string>? _log;
    private readonly string? _diagSession;

    public LanDiscoveryClient(UnifiedUdpTransport transport, LanDirectOptions options, LanIdentity identity, Action<string>? log = null, string? diagSession = null)
    {
        _transport = transport;
        _options = options;
        _identity = identity;
        _trust = options.TrustStore ?? LanTrustStore.Shared;
        _cache = options.Cache ?? LanPeerCache.Shared;
        _log = log;
        _diagSession = diagSession;
    }

    public async Task<LanPeerInfo?> DiscoverAsync(string targetDeviceId, bool allowCache, CancellationToken ct = default)
    {
        if (!_transport.LanEnabled)
        {
            return null;
        }
        if (allowCache && _cache.TryGet(targetDeviceId, out LanPeerInfo cached))
        {
            VerifyPinnedOrPin(cached.PublicKeyBase64, targetDeviceId);
            _log?.Invoke($"[lan] 缓存命中 {targetDeviceId} @ {cached.EndPoint}（TTL 10 分钟）");
            DiagnosticLog.Write("controller", "lan_discovery_cache_hit", _diagSession, null,
                ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                ("peer_endpoint", DiagnosticMask.Endpoint(cached.EndPoint)),
                ("policy", LanAdmissionPolicyNames.ToWire(cached.Policy)));
            return cached;
        }

        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var query = new LanQueryMessage
        {
            Version = LanConstants.ProtocolVersion,
            Nonce = nonce,
            DeviceId = _identity.DeviceId,
            TargetDeviceId = targetDeviceId,
        };
        byte[] payload = LanProtocol.Serialize(query);
        using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        windowCts.CancelAfter(Math.Max(50, _options.DiscoveryWindowMs));
        var sw = Stopwatch.StartNew();
        int sentQueries = 0;
        int repliesReceived = 0;
        IReadOnlyList<string> targets = _transport.BuildDiscoveryEndPoints().Select(ep => ep.ToString()).ToList();
        IReadOnlyList<string> conflicts = _transport.FindSameSubnetConflicts();
        DiagnosticLog.Write("controller", "lan_discovery_start", _diagSession, null,
            ("local_device", DiagnosticMask.DeviceId(_identity.DeviceId)),
            ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
            ("local_endpoint", _transport.LocalEndPoint.ToString()),
            ("lan_port", _options.Port),
            ("window_ms", _options.DiscoveryWindowMs),
            ("targets", string.Join(";", targets)),
            ("subnets", string.Join(";", _transport.DescribeSubnets())),
            ("subnet_conflicts", string.Join(";", conflicts)));
        if (conflicts.Count > 0)
        {
            DiagnosticLog.Write("controller", "lan_subnet_conflict", _diagSession, null,
                ("local_device", DiagnosticMask.DeviceId(_identity.DeviceId)),
                ("conflicts", string.Join(";", conflicts)),
                ("note", "同网段多网卡可能只从主接口收到广播，已按接口发送定向广播/组播"));
        }
        Task senderTask = SendQueriesLoopAsync(payload, windowCts.Token, () => Interlocked.Increment(ref sentQueries));
        try
        {
            await foreach (var datagram in _transport.LanClientIncoming.ReadAllAsync(windowCts.Token).ConfigureAwait(false))
            {
                if (datagram.Source is not IPEndPoint source)
                {
                    continue;
                }
                byte[] data = datagram.Data.ToArray();
                if (!LanProtocol.TryPeekType(data, out string type) || type != LanConstants.Reply)
                {
                    continue;
                }
                Interlocked.Increment(ref repliesReceived);
                var reply = LanProtocol.Deserialize<LanReplyMessage>(data);
                if (reply is null || reply.Version != LanConstants.ProtocolVersion ||
                    reply.DeviceId != targetDeviceId || reply.RequesterDeviceId != _identity.DeviceId ||
                    reply.Nonce != nonce || !LanProtocol.IsValidPublicKeyBase64(reply.PublicKey))
                {
                    continue;
                }
                string signPayload = LanProtocol.ReplySignPayload(
                    reply.Version,
                    reply.Nonce,
                    reply.RequesterDeviceId,
                    reply.DeviceId,
                    reply.PublicKey,
                    reply.Policy,
                    reply.Busy);
                if (!LanProtocol.VerifyBase64(reply.PublicKey, signPayload, reply.Signature))
                {
                    _log?.Invoke($"[lan] 忽略签名无效的 lan.reply 来自 {source}");
                    DiagnosticLog.Write("controller", "lan_reply_invalid_signature", _diagSession, DiagnosticCodes.LanSecurity,
                        ("peer_endpoint", DiagnosticMask.Endpoint(source)),
                        ("target_device", DiagnosticMask.DeviceId(targetDeviceId)));
                    continue;
                }

                VerifyPinnedOrPin(reply.PublicKey, targetDeviceId);
                LanAdmissionPolicy policy = LanAdmissionPolicyNames.Parse(reply.Policy);
                if (policy == LanAdmissionPolicy.Off)
                {
                    continue;
                }
                if (reply.Busy)
                {
                    DiagnosticLog.Write("controller", "lan_reply_received", _diagSession, DiagnosticCodes.LanBusy,
                        ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                        ("peer_endpoint", DiagnosticMask.Endpoint(source)),
                        ("policy", reply.Policy),
                        ("busy", true),
                        ("replies", Volatile.Read(ref repliesReceived)),
                        ("elapsed_ms", sw.ElapsedMilliseconds));
                    throw new LanRejectedException("busy", "目标设备正忙（已有远程会话），按策略不回退 WAN/中继");
                }
                var info = new LanPeerInfo(targetDeviceId, source, reply.PublicKey, policy, Busy: false, DateTimeOffset.UtcNow);
                _cache.Put(info);
                _log?.Invoke($"[lan] 发现目标 {targetDeviceId} @ {source} policy={reply.Policy}");
                DiagnosticLog.Write("controller", "lan_discovery_result", _diagSession, null,
                    ("found", true),
                    ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
                    ("peer_endpoint", DiagnosticMask.Endpoint(source)),
                    ("policy", reply.Policy),
                    ("sent_queries", Volatile.Read(ref sentQueries)),
                    ("replies_received", Volatile.Read(ref repliesReceived)),
                    ("elapsed_ms", sw.ElapsedMilliseconds));
                return info;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                await senderTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        DiagnosticLog.Write("controller", "lan_discovery_result", _diagSession, DiagnosticCodes.LanNotFound,
            ("found", false),
            ("target_device", DiagnosticMask.DeviceId(targetDeviceId)),
            ("sent_queries", Volatile.Read(ref sentQueries)),
            ("replies_received", Volatile.Read(ref repliesReceived)),
            ("elapsed_ms", sw.ElapsedMilliseconds));
        return null;
    }

    public async Task<ArqConnection?> ConnectAsync(
        LanPeerInfo peer,
        string? connectionPassword,
        TransportOptions transportOptions,
        CancellationToken ct = default,
        bool takeTransportOwnership = true)
    {
        string authMode;
        string credential;
        if (!string.IsNullOrEmpty(connectionPassword))
        {
            authMode = LanConstants.AuthPassword;
            credential = connectionPassword;
        }
        else if (!string.IsNullOrEmpty(_options.AccountToken))
        {
            authMode = LanConstants.AuthToken;
            credential = _options.AccountToken!;
        }
        else
        {
            _log?.Invoke("[lan] 未提供 token 或连接密码，跳过 LAN 凭据发送并回退 WAN");
            return null;
        }

        // 发凭据前再次校验公钥固定值，确保绝不向未通过校验的设备发送 token/密码。
        VerifyPinnedOrPin(peer.PublicKeyBase64, peer.DeviceId);

        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string signPayload = LanProtocol.ConnectSignPayload(
            LanConstants.ProtocolVersion,
            nonce,
            timestamp,
            _identity.DeviceId,
            peer.DeviceId,
            _identity.PublicKeyBase64,
            authMode,
            credential);
        var connect = new LanConnectMessage
        {
            Version = LanConstants.ProtocolVersion,
            Nonce = nonce,
            TimestampMs = timestamp,
            DeviceId = _identity.DeviceId,
            TargetDeviceId = peer.DeviceId,
            PublicKey = _identity.PublicKeyBase64,
            AuthMode = authMode,
            Token = authMode == LanConstants.AuthToken ? credential : null,
            Password = authMode == LanConstants.AuthPassword ? credential : null,
            Name = _options.DeviceName,
            Signature = _identity.SignToBase64(signPayload),
        };
        byte[] payload = LanProtocol.Serialize(connect);

        var sw = Stopwatch.StartNew();
        DiagnosticLog.Write("controller", "lan_connect_start", _diagSession, null,
            ("target_device", DiagnosticMask.DeviceId(peer.DeviceId)),
            ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
            ("auth_mode", authMode),
            ("accept_timeout_ms", _options.AcceptTimeoutMs),
            ("arq_handshake_timeout_ms", _options.ArqHandshakeTimeoutMs));
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(Math.Max(100, _options.AcceptTimeoutMs));
        // 重复发送几次（同一 nonce 由被控端去重），避免单个 UDP 包丢失。
        Task senderTask = ResendConnectLoopAsync(payload, peer.EndPoint, waitCts.Token);
        try
        {
            await foreach (var datagram in _transport.LanClientIncoming.ReadAllAsync(waitCts.Token).ConfigureAwait(false))
            {
                if (datagram.Source is not IPEndPoint source)
                {
                    continue;
                }
                byte[] data = datagram.Data.ToArray();
                if (!LanProtocol.TryPeekType(data, out string type))
                {
                    continue;
                }
                if (type == LanConstants.Reject)
                {
                    var reject = LanProtocol.Deserialize<LanRejectMessage>(data);
                    if (reject is null || reject.Nonce != nonce || reject.DeviceId != peer.DeviceId ||
                        reject.TargetDeviceId != _identity.DeviceId)
                    {
                        continue;
                    }
                    string reason = string.IsNullOrEmpty(reject.Reason) ? "rejected" : reject.Reason;
                    DiagnosticLog.Write("controller", "lan_connect_rejected", _diagSession,
                        string.Equals(reason, "busy", StringComparison.OrdinalIgnoreCase) ? DiagnosticCodes.LanBusy : DiagnosticCodes.LanRejected,
                        ("target_device", DiagnosticMask.DeviceId(peer.DeviceId)),
                        ("peer_endpoint", DiagnosticMask.Endpoint(source)),
                        ("auth_mode", authMode),
                        ("reason", reason),
                        ("message", DiagnosticMask.SafeText(reject.ErrorMessage)),
                        ("elapsed_ms", sw.ElapsedMilliseconds));
                    throw new LanRejectedException(
                        reason,
                        $"LAN 连接被拒绝（{reject.Reason}）：{reject.ErrorMessage ?? "被控端拒绝"}；按策略不回退 WAN/中继");
                }
                if (type != LanConstants.Accept)
                {
                    continue;
                }
                var accept = LanProtocol.Deserialize<LanAcceptMessage>(data);
                if (accept is null || accept.Version != LanConstants.ProtocolVersion ||
                    accept.Nonce != nonce || accept.DeviceId != peer.DeviceId ||
                    accept.TargetDeviceId != _identity.DeviceId)
                {
                    continue;
                }
                string acceptPayload = LanProtocol.AcceptSignPayload(
                    accept.Version,
                    accept.Nonce,
                    accept.DeviceId,
                    accept.TargetDeviceId,
                    accept.PublicKey);
                if (accept.PublicKey != peer.PublicKeyBase64 ||
                    !LanProtocol.VerifyBase64(peer.PublicKeyBase64, acceptPayload, accept.Signature))
                {
                    DiagnosticLog.Write("controller", "lan_accept_invalid", _diagSession, DiagnosticCodes.LanSecurity,
                        ("target_device", DiagnosticMask.DeviceId(peer.DeviceId)),
                        ("peer_endpoint", DiagnosticMask.Endpoint(source)),
                        ("elapsed_ms", sw.ElapsedMilliseconds));
                    throw new LanSecurityException("accept_signature", "lan.accept 被控端签名校验失败，已终止 LAN 建链");
                }
                DiagnosticLog.Write("controller", "lan_accept_received", _diagSession, null,
                    ("target_device", DiagnosticMask.DeviceId(peer.DeviceId)),
                    ("peer_endpoint", DiagnosticMask.Endpoint(source)),
                    ("auth_mode", authMode),
                    ("elapsed_ms", sw.ElapsedMilliseconds));
                waitCts.Cancel();
                // ARQ 握手使用独立 5s 预算，不与 lan.accept（含被控端 Auth 准入校验）共用 1200ms。
                return await ConnectArqAsync(peer, transportOptions, _options.ArqHandshakeTimeoutMs, ct, takeTransportOwnership).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke($"[lan] 等待 lan.accept 超时（{_options.AcceptTimeoutMs}ms，含被控端准入校验）");
            DiagnosticLog.Write("controller", "lan_connect_result", _diagSession, DiagnosticCodes.LanAcceptTimeout,
                ("target_device", DiagnosticMask.DeviceId(peer.DeviceId)),
                ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
                ("ok", false),
                ("accept_timeout_ms", _options.AcceptTimeoutMs),
                ("elapsed_ms", sw.ElapsedMilliseconds));
            return null;
        }
        finally
        {
            try
            {
                await senderTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        return null;
    }

    private async Task<ArqConnection?> ConnectArqAsync(LanPeerInfo peer, TransportOptions transportOptions, int timeoutMs, CancellationToken ct, bool takeTransportOwnership)
    {
        var link = _transport.CreateDirectLink(peer.EndPoint);
        link.RemoteEndPoint = peer.EndPoint;
        int budgetMs = Math.Max(500, timeoutMs > 0 ? timeoutMs : _options.ArqHandshakeTimeoutMs);
        TransportOptions options = WithConnectTimeout(transportOptions, budgetMs);
        var sw = Stopwatch.StartNew();
        try
        {
            ArqConnection conn = await ArqConnection.ConnectAsync(link, options, ct).ConfigureAwait(false);
            if (takeTransportOwnership)
            {
                link.TakeTransportOwnership();
            }
            _log?.Invoke($"[negotiate] LAN 直连成功 {peer.DeviceId} @ {peer.EndPoint}");
            DiagnosticLog.Write("controller", "arq_handshake", _diagSession, null,
                ("path", "lan"),
                ("ok", true),
                ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
                ("arq_session", $"0x{conn.SessionId:X8}"),
                ("elapsed_ms", sw.ElapsedMilliseconds));
            return conn;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke("[lan] LAN 直连 ARQ 握手超时，回退 WAN");
            DiagnosticLog.Write("controller", "arq_handshake", _diagSession, DiagnosticCodes.LanArqTimeout,
                ("path", "lan"), ("ok", false), ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)), ("elapsed_ms", sw.ElapsedMilliseconds));
            return null;
        }
        catch (TimeoutException ex)
        {
            _log?.Invoke($"[lan] LAN 直连 ARQ 握手失败（{ex.Message}），回退 WAN");
            DiagnosticLog.Write("controller", "arq_handshake", _diagSession, DiagnosticCodes.LanArqTimeout,
                ("path", "lan"), ("ok", false), ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
                ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", sw.ElapsedMilliseconds));
            return null;
        }
        catch (TransportException ex)
        {
            _log?.Invoke($"[lan] LAN 直连 ARQ 握手失败（{ex.Message}），回退 WAN");
            DiagnosticLog.Write("controller", "arq_handshake", _diagSession, DiagnosticCodes.LanArqFailed,
                ("path", "lan"), ("ok", false), ("peer_endpoint", DiagnosticMask.Endpoint(peer.EndPoint)),
                ("message", DiagnosticMask.SafeText(ex.Message)), ("elapsed_ms", sw.ElapsedMilliseconds));
            return null;
        }
    }

    private async Task SendQueriesLoopAsync(byte[] payload, CancellationToken ct, Action? onSent = null)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _transport.SendLanDiscoveryAsync(payload, ct).ConfigureAwait(false);
                onSent?.Invoke();
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ResendConnectLoopAsync(byte[] payload, IPEndPoint target, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _transport.SendToAsync(payload, target, ct).ConfigureAwait(false);
                await Task.Delay(120, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void VerifyPinnedOrPin(string publicKeyBase64, string deviceId)
    {
        LanTrustResult result = _trust.VerifyOrPin(deviceId, publicKeyBase64);
        if (result == LanTrustResult.Mismatch)
        {
            throw new LanSecurityException("trust_mismatch", $"LAN 设备 {deviceId} 公钥与本机固定值不一致（可能被冒充），已拒绝发送 token/密码");
        }
        if (result == LanTrustResult.PinnedFirstUse)
        {
            _log?.Invoke($"[lan] TOFU 固定被控端公钥 device={deviceId}");
        }
    }

    internal static TransportOptions WithConnectTimeout(TransportOptions options, int connectTimeoutMs) => new()
    {
        ConnectTimeoutMs = Math.Max(1, connectTimeoutMs),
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
}
