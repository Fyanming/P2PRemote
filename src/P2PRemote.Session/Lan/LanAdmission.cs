using System.Net;
using P2PRemote.Session.Auth;

namespace P2PRemote.Session.Lan;

public sealed record LanAdmissionDecision(bool Allowed, string? Reason = null, string? Message = null)
{
    public static readonly LanAdmissionDecision Allow = new(true);
    public static LanAdmissionDecision Deny(string reason, string? message = null) => new(false, reason, message);
}

/// <summary>被控端 LAN 准入校验：同账号 token 校验 / 设备码+密码校验。</summary>
public interface ILanAdmissionVerifier
{
    Task<LanAdmissionDecision> VerifySameAccountAsync(string controllerDeviceId, string accountToken, CancellationToken ct = default);
    Task<LanAdmissionDecision> VerifyPasswordAsync(string controllerDeviceId, string password, CancellationToken ct = default);
}

/// <summary>LAN 直连配置（控制端与被控端共用）。</summary>
public sealed class LanDirectOptions
{
    /// <summary>是否启用 LAN 发现/直连；专用网络默认开、公用网络默认关由调用方（或自动检测）决定。</summary>
    public bool Enabled { get; init; } = true;

    public int Port { get; init; } = LanConstants.DefaultPort;
    public IPAddress BindAddress { get; init; } = IPAddress.Any;
    public LanAdmissionPolicy AdmissionPolicy { get; init; } = LanAdmissionPolicy.SameAccountAndDeviceCode;

    public int DiscoveryWindowMs { get; init; } = LanConstants.DiscoveryWindowMs;
    /// <summary>等待被控端 lan.accept 的独立预算（含被控端 Auth 校验），默认 5 秒。</summary>
    public int AcceptTimeoutMs { get; init; } = LanConstants.AcceptTimeoutMs;
    /// <summary>ARQ 可靠连接握手独立预算，默认 5 秒。</summary>
    public int ArqHandshakeTimeoutMs { get; init; } = LanConstants.ArqHandshakeTimeoutMs;
    public TimeSpan CacheTtl { get; init; } = LanConstants.CacheTtl;

    public IReadOnlyList<IPEndPoint> ExtraDiscoveryEndpoints { get; init; } = Array.Empty<IPEndPoint>();
    public bool IncludeLoopbackInterfaces { get; init; }
    public bool MulticastLoopback { get; init; } = true;
    /// <summary>为兼容测试可显式开启端口复用；生产默认 false（UDP 47820 独占绑定）。</summary>
    public bool ReuseAddress { get; init; }

    public LanTrustStore? TrustStore { get; init; }
    public LanPeerCache? Cache { get; init; }
    public LanIdentity? Identity { get; init; }

    /// <summary>控制端同账号认证 token（同账号 LAN 连接时发送；未提供且未提供密码时不尝试携带凭据）。</summary>
    public string? AccountToken { get; init; }

    public string? DeviceName { get; init; }

    /// <summary>被控端准入校验器；为空且策略需要校验时拒绝连接。</summary>
    public ILanAdmissionVerifier? Verifier { get; init; }
}

/// <summary>
/// 通过 Auth 服务校验 LAN 控制端身份：
/// 同账号使用 /api/verify（token → user，与本机账号名比较）；
/// 设备码+密码使用 /api/device/authorize（与跨账号授权相同的服务端密码校验与限速/锁定策略）。
/// </summary>
public sealed class AuthLanAdmissionVerifier : ILanAdmissionVerifier
{
    private readonly ServerEndpoints _endpoints;
    private readonly string _hostDeviceId;
    private readonly string? _hostUsername;
    private readonly string? _hostDeviceSecret;

    public AuthLanAdmissionVerifier(ServerEndpoints endpoints, string hostDeviceId, string? hostUsername, string? hostDeviceSecret = null)
    {
        _endpoints = endpoints;
        _hostDeviceId = hostDeviceId;
        _hostUsername = hostUsername;
        _hostDeviceSecret = hostDeviceSecret;
    }

    public async Task<LanAdmissionDecision> VerifySameAccountAsync(string controllerDeviceId, string accountToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountToken))
        {
            return LanAdmissionDecision.Deny("auth_failed", "缺少账号 token");
        }
        await using var auth = new AuthClient(_endpoints);
        try
        {
            string? hostUser = _hostUsername;
            if (string.IsNullOrEmpty(hostUser) && !string.IsNullOrEmpty(_hostDeviceSecret))
            {
                var self = await auth.VerifyDeviceAsync(_hostDeviceId, _hostDeviceSecret, ct).ConfigureAwait(false);
                if (self.Ok)
                {
                    hostUser = self.Owner;
                }
            }
            if (string.IsNullOrEmpty(hostUser))
            {
                return LanAdmissionDecision.Deny("auth_unavailable", "被控端缺少账号信息，无法校验同账号");
            }
            var verify = await auth.VerifyTokenAsync(accountToken, ct).ConfigureAwait(false);
            if (verify.Ok && string.Equals(verify.User, hostUser, StringComparison.Ordinal))
            {
                return LanAdmissionDecision.Allow;
            }
            return LanAdmissionDecision.Deny("auth_failed", "控制端账号与本机不一致");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return LanAdmissionDecision.Deny("auth_unavailable", $"账号校验服务不可用: {ex.Message}");
        }
    }

    public async Task<LanAdmissionDecision> VerifyPasswordAsync(string controllerDeviceId, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            return LanAdmissionDecision.Deny("auth_failed", "缺少连接密码");
        }
        await using var auth = new AuthClient(_endpoints);
        try
        {
            var result = await auth.AuthorizeAsync(_hostDeviceId, password, controllerDeviceId, ct).ConfigureAwait(false);
            if (result.Ok)
            {
                return LanAdmissionDecision.Allow;
            }
            if (result.HttpStatus == 429)
            {
                return LanAdmissionDecision.Deny("rate_limited", result.Error ?? "尝试过于频繁");
            }
            return LanAdmissionDecision.Deny("auth_failed", result.Error ?? "设备码或密码错误");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return LanAdmissionDecision.Deny("auth_unavailable", $"授权校验服务不可用: {ex.Message}");
        }
    }
}
