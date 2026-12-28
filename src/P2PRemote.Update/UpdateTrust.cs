using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace P2PRemote.Update;

/// <summary>
/// 更新信任配置唯一集中点：清单基址、自签名证书 SPKI SHA-256 固定指纹、清单 Ed25519 公钥（key_id → base64 公钥）。
/// 仅信任 HTTPS + SPKI 指纹匹配（仅对配置的清单主生效）+ 清单 Ed25519 签名 + expires_at；
/// 测试可通过构造参数注入，发布构建使用内置常量（由服务器构建师提供实际值后替换占位值）。
/// </summary>
public sealed class UpdateTrustConfig
{
    /// <summary>默认清单基址（服务端更新服务 HTTPS 入口；不得回退为 HTTP）。</summary>
    public const string DefaultManifestBaseUrl = "https://8.163.29.60:10443/";

    // ===== 发布内置信任根（真实值，由服务器构建师提供；测试可通过构造参数注入） =====
    // SPKI SHA-256 指纹（base64）：F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=
    // 对应 hex：1747d8814775975fbfa8eef3caafaae321f7faefc67f6b34e8289e8d3e5c58a6
    // 支持 base64 或 64 位 hex（可带冒号），支持多枚指纹便于轮换。
    public const string BuiltInManifestSpkiSha256Pin = "F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=";
    // 清单签名 Ed25519 公钥（base64，32 字节；支持多把公钥按 key_id 轮换）。
    public const string BuiltInKeyId = "p2p-update-20261228";
    public const string BuiltInEd25519PublicKeyBase64 = "05doTgqhWO0ugFz+Ex3PrMWBIgl1zlyapQ/Cf0pRIXU=";

    public Uri ManifestBaseUri { get; init; } = new(DefaultManifestBaseUrl);

    /// <summary>允许的下载地址主机白名单（始终额外允许清单基址主机）；拒绝未列入的下载主机。</summary>
    public IReadOnlyList<string> AllowedDownloadHosts { get; init; } = new[]
    {
        new Uri(DefaultManifestBaseUrl).Host,
    };

    public IReadOnlyList<string> SpkiSha256Pins { get; init; } = new[] { BuiltInManifestSpkiSha256Pin };

    public IReadOnlyDictionary<string, string> Ed25519PublicKeys { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [BuiltInKeyId] = BuiltInEd25519PublicKeyBase64,
    };

    /// <summary>内置默认信任配置（发布构建使用；占位值未替换时将 fail closed）。</summary>
    public static UpdateTrustConfig Default => new();

    public UpdateTrustConfig WithManifestBaseUri(Uri manifestBaseUri)
    {
        ArgumentNullException.ThrowIfNull(manifestBaseUri);
        return new UpdateTrustConfig
        {
            ManifestBaseUri = manifestBaseUri,
            SpkiSha256Pins = SpkiSha256Pins,
            Ed25519PublicKeys = Ed25519PublicKeys,
            AllowedDownloadHosts = AllowedDownloadHosts,
        };
    }

    /// <summary>是否仍包含未替换的占位值（用于给出明确错误，仍然 fail closed）。</summary>
    public bool HasPlaceholderValues()
    {
        return SpkiSha256Pins.Any(IsPlaceholder)
            || Ed25519PublicKeys.Count == 0
            || Ed25519PublicKeys.Any(kv => IsPlaceholder(kv.Key) || IsPlaceholder(kv.Value));
    }

    private static bool IsPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || value.Contains("REPLACE_WITH", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 SPKI SHA-256 指纹（base64 或 hex 统一为 32 字节）。</summary>
    public static bool TryDecodeSpkiPin(string? text, out byte[] hash)
    {
        hash = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string trimmed = text.Trim();
        // hex：允许冒号/空格/连字符分隔
        string compact = new string(trimmed.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '-').ToArray());
        if (compact.Length == 64 && compact.All(Uri.IsHexDigit))
        {
            try
            {
                hash = Convert.FromHexString(compact);
                return hash.Length == 32;
            }
            catch
            {
                return false;
            }
        }
        try
        {
            byte[] decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length == 32)
            {
                hash = decoded;
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    public static bool TryDecodeEd25519PublicKey(string? text, out byte[] publicKey)
    {
        publicKey = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string trimmed = text.Trim();
        string compact = new string(trimmed.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '-').ToArray());
        if (compact.Length == 64 && compact.All(Uri.IsHexDigit))
        {
            try
            {
                byte[] decodedHex = Convert.FromHexString(compact);
                if (decodedHex.Length == Ed25519.PublicKeySize)
                {
                    publicKey = decodedHex;
                    return true;
                }
            }
            catch
            {
            }
        }
        try
        {
            byte[] decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length == Ed25519.PublicKeySize)
            {
                publicKey = decoded;
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>计算证书 DER SubjectPublicKeyInfo 的 SHA-256（32 字节）。</summary>
    public static byte[] ComputeSpkiSha256(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());
    }

    public static string ComputeSpkiSha256Base64(X509Certificate2 certificate) =>
        Convert.ToBase64String(ComputeSpkiSha256(certificate));

    public static string ComputeSpkiSha256Hex(X509Certificate2 certificate) =>
        Convert.ToHexString(ComputeSpkiSha256(certificate)).ToLowerInvariant();

    /// <summary>创建带 TLS 固定的 HttpClientHandler：仅对配置的清单主使用 SPKI 指纹校验，其它主机保持系统 CA 严格校验。</summary>
    public HttpClientHandler CreateHttpClientHandler()
    {
        if (!string.Equals(ManifestBaseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateServiceException("更新清单基址必须为 HTTPS");
        }
        var pins = new List<byte[]>();
        foreach (string pin in SpkiSha256Pins)
        {
            if (TryDecodeSpkiPin(pin, out byte[] decoded))
            {
                pins.Add(decoded);
            }
        }
        string manifestHost = ManifestBaseUri.Host;
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        handler.ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
        {
            Uri? uri = request?.RequestUri;
            if (uri is null || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            bool isManifestHost = string.Equals(uri.Host, manifestHost, StringComparison.OrdinalIgnoreCase);
            if (!isManifestHost)
            {
                // 非清单主（下载/重定向主机）不放宽：必须系统 CA 校验通过且主机名匹配。
                return errors == SslPolicyErrors.None;
            }
            if (certificate is null || pins.Count == 0)
            {
                return false;
            }
            if ((errors & (SslPolicyErrors.RemoteCertificateNameMismatch
                | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
            {
                return false;
            }
            // 证书链错误因自签固定允许，但仍必须校验证书在有效期内。
            DateTime now = DateTime.UtcNow;
            if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() < now)
            {
                return false;
            }
            byte[] hash;
            try
            {
                hash = ComputeSpkiSha256(certificate);
            }
            catch
            {
                return false;
            }
            foreach (byte[] pin in pins)
            {
                if (pin.Length == hash.Length && CryptographicOperations.FixedTimeEquals(pin, hash))
                {
                    return true;
                }
            }
            return false;
        };
        return handler;
    }
}
