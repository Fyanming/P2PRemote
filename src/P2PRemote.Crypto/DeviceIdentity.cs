using System.Security.Cryptography;

namespace P2PRemote.Crypto;

/// <summary>PPE1 / 对端认证相关异常。</summary>
public class PeerAuthenticationException : Exception
{
    public const string ErrorCode = "PEER_AUTH_FAILED";

    public PeerAuthenticationException(string message) : base(message)
    {
    }

    public PeerAuthenticationException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>对端为旧客户端（legacy，无 E2E），新客户端 fail-closed 拒绝。</summary>
public sealed class PeerE2eUnavailableException : PeerAuthenticationException
{
    public new const string ErrorCode = "PEER_E2E_UNAVAILABLE";

    public PeerE2eUnavailableException(string message = "对端不支持端到端认证（旧客户端），已拒绝连接") : base(message)
    {
    }
}

/// <summary>服务端下发身份/签名缺失、过期、未知签名密钥或不匹配时抛出。</summary>
public sealed class PunchOfferAuthenticationException : PeerAuthenticationException
{
    public PunchOfferAuthenticationException(string message) : base(message)
    {
    }
}

/// <summary>Auth HTTPS 自签证书指纹不匹配（硬失败，不回退明文 HTTP）。</summary>
public sealed class AuthTlsPinMismatchException : Exception
{
    public const string ErrorCode = "AUTH_TLS_PIN_MISMATCH";

    public AuthTlsPinMismatchException(string message = "认证服务 TLS 证书指纹不匹配") : base(message)
    {
    }
}

/// <summary>
/// 设备长期身份：Ed25519 密钥对。私钥种子由调用方安全存储（Windows 默认 DPAPI CurrentUser）。
/// 公钥登记到 Auth /api/device/identity（base64url 无填充，32 字节）。
/// </summary>
public sealed class DeviceIdentity
{
    private readonly byte[] _seed;
    private readonly byte[] _publicKey;

    private DeviceIdentity(byte[] seed, byte[] publicKey)
    {
        _seed = seed;
        _publicKey = publicKey;
    }

    public static DeviceIdentity Create()
    {
        var (seed, pub) = Ed25519.GenerateKeyPair();
        return new DeviceIdentity(seed, pub);
    }

    public static DeviceIdentity FromSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != Ed25519.SeedSize)
        {
            throw new ArgumentException("Ed25519 私钥种子必须为 32 字节", nameof(seed));
        }
        byte[] seedCopy = seed.ToArray();
        return new DeviceIdentity(seedCopy, Ed25519.GetPublicKey(seedCopy));
    }

    /// <summary>仅供 DeviceIdentityStore 持久化使用；调用方不得写入日志/审计/网络。</summary>
    public byte[] ExportSeed() => _seed.ToArray();

    public byte[] PublicKey => _publicKey.ToArray();

    public string PublicKeyBase64Url => Base64Url.Encode(_publicKey);

    /// <summary>对端身份指纹：SHA-256(公钥) 小写 hex（审计中用于标识对端身份，不泄露密钥）。</summary>
    public string FingerprintHex => Convert.ToHexString(SHA256.HashData(_publicKey)).ToLowerInvariant();

    public byte[] Sign(ReadOnlySpan<byte> message) => Ed25519.Sign(_seed, message);

    public string SignBase64Url(ReadOnlySpan<byte> message) => Base64Url.Encode(Sign(message));

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        Ed25519.Verify(publicKey, message, signature);

    public static bool VerifyBase64Url(string publicKeyBase64Url, ReadOnlySpan<byte> message, string signatureBase64Url)
    {
        if (!Base64Url.TryDecode(publicKeyBase64Url, out byte[] pub) || pub.Length != Ed25519.PublicKeySize)
        {
            return false;
        }
        if (!Base64Url.TryDecode(signatureBase64Url, out byte[] sig) || sig.Length != Ed25519.SignatureSize)
        {
            return false;
        }
        return Ed25519.Verify(pub, message, sig);
    }

    public static string FingerprintOf(string publicKeyBase64Url)
    {
        if (!Base64Url.TryDecode(publicKeyBase64Url, out byte[] pub) || pub.Length != Ed25519.PublicKeySize)
        {
            return string.Empty;
        }
        return Convert.ToHexString(SHA256.HashData(pub)).ToLowerInvariant();
    }
}
