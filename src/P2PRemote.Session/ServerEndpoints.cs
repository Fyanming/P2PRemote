using System.Net;

namespace P2PRemote.Session;

/// <summary>客户端版本/协议信息（Auth/Punch 版本头与能力位）。</summary>
public static class P2PClientInfo
{
    /// <summary>客户端版本（需不低于服务端 E2E 门控版本 0.3.0）。</summary>
    public const string ClientVersion = "0.3.0";

    /// <summary>客户端协议版本（Auth 请求头 X-P2P-Client-Protocol）。</summary>
    public const int ClientProtocol = 2;

    /// <summary>Punch register 上报能力位。</summary>
    public static readonly string[] Caps = ["e2e"];
}

/// <summary>
/// 服务端地址与安全配置（与线上一致：8.163.29.60 提供 Auth TCP 10163 与中继 UDP 63187，47.114.87.165 提供打洞协调 UDP 3478）。
/// 新客户端默认要求 Auth HTTPS（自签证书 SHA-256 指纹固定，不回退明文）与 Punch 签名身份（PPE1 E2E）。
/// 本地 mock/旧服务端调试需显式设置 AuthUseTls/RequireE2E 等配置。
/// </summary>
public sealed class ServerEndpoints
{
    public string AuthHost { get; init; } = "8.163.29.60";
    public int AuthPort { get; init; } = 10163;

    public string PunchHost { get; init; } = "47.114.87.165";
    public int PunchPort { get; init; } = 3478;

    public string RelayHost { get; init; } = "8.163.29.60";
    public int RelayPort { get; init; } = 63187;

    /// <summary>线上 Auth 自签证书 SHA-256 指纹（2026-12-26 服务端 feat/e2e-server 部署，支持 1~2 个轮换）。</summary>
    public const string RealAuthCertSha256Pin = "08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c";

    /// <summary>线上 Punch 签名密钥 ID 与 Ed25519 公钥（base64url 无填充，支持 key_id 轮换）。</summary>
    public const string RealPunchSigningKeyId = "k1";
    public const string RealPunchSigningPublicKey = "X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ";

    /// <summary>Auth 使用 HTTPS（自签证书 + 指纹固定）。指纹不匹配或缺失时硬失败，不回退 HTTP。</summary>
    public bool AuthUseTls { get; init; } = true;

    /// <summary>可信的 Auth 自签证书 DER SHA-256 指纹（64 位小写 hex，默认内置线上指纹，支持 1~2 个轮换）。</summary>
    public IReadOnlyList<string> AuthCertSha256Pins { get; init; } = [RealAuthCertSha256Pin];

    /// <summary>内置 Punch Ed25519 验签公钥表：sig_key_id → base64url(32 字节公钥)（默认内置线上 k1，支持轮换）。</summary>
    public IReadOnlyDictionary<string, string> PunchSigningPublicKeys { get; init; } =
        new Dictionary<string, string> { [RealPunchSigningKeyId] = RealPunchSigningPublicKey };

    /// <summary>
    /// 是否要求 E2E（默认 true）：新端对 legacy 对端（e2e:false）fail-closed 返回 PEER_E2E_UNAVAILABLE。
    /// 仅本地调试/旧服务端兼容测试可设为 false；Agent 操作始终强制 E2E。
    /// </summary>
    public bool RequireE2E { get; init; } = true;

    /// <summary>Punch 下发身份/端点信息的时钟偏差容限（秒），默认 5 分钟。</summary>
    public int PunchOfferClockSkewSeconds { get; init; } = 300;

    /// <summary>Punch offer 允许的最大未来有效期（秒，默认 120s，服务端 now+120s）；用于拒绝异常/长期伪造 offer。</summary>
    public int PunchOfferMaxTtlSeconds { get; init; } = 120;

    /// <summary>直连路径总握手预算（PPE1 + ARQ），默认 5000ms。</summary>
    public int DirectHandshakeTimeoutMs { get; init; } = 5000;

    /// <summary>PPE1 单次握手超时（毫秒），默认 4000ms。</summary>
    public int E2EHandshakeTimeoutMs { get; init; } = 4000;

    public static ServerEndpoints Default { get; } = new();

    public IPEndPoint PunchEndPoint => new(IPAddress.Parse(PunchHost), PunchPort);
    public IPEndPoint RelayEndPoint => new(IPAddress.Parse(RelayHost), RelayPort);
}
