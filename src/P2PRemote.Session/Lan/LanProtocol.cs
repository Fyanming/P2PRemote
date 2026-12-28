using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Lan;

/// <summary>LAN 直连固定参数（与产品要求一致）。</summary>
public static class LanConstants
{
    public const int DefaultPort = 47820;
    public const string MulticastGroup = "239.255.42.99";
    public const byte MulticastTtl = 1;
    public const int ProtocolVersion = 1;
    public const int DiscoveryWindowMs = 800;
    /// <summary>LAN 连接请求到被控端 lan.accept 的预算（含被控端 Auth 准入校验，独立于 ARQ 握手与旧 1200ms）。</summary>
    public const int AcceptTimeoutMs = 5000;
    /// <summary>LAN/WAN/中继 ARQ 可靠连接握手独立预算。</summary>
    public const int ArqHandshakeTimeoutMs = 5000;
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    public const int ClockSkewWindowMs = 120_000;

    public const string Query = "lan.query";
    public const string Reply = "lan.reply";
    public const string Connect = "lan.connect";
    public const string Accept = "lan.accept";
    public const string Reject = "lan.reject";

    public const string AuthToken = "token";
    public const string AuthPassword = "password";
}

public enum LanAdmissionPolicy
{
    /// <summary>关闭 LAN 发现与准入。</summary>
    Off = 0,

    /// <summary>仅允许同账号设备（控制端 token 经 Auth 校验同账号）。</summary>
    SameAccountOnly = 1,

    /// <summary>同账号免密，或跨账号设备码 + 连接密码。</summary>
    SameAccountAndDeviceCode = 2,
}

public static class LanAdmissionPolicyNames
{
    public static string ToWire(LanAdmissionPolicy policy) => policy switch
    {
        LanAdmissionPolicy.SameAccountOnly => "same_account_only",
        LanAdmissionPolicy.SameAccountAndDeviceCode => "same_account_and_device_code",
        _ => "off",
    };

    public static LanAdmissionPolicy Parse(string? value) => value switch
    {
        "same_account_only" => LanAdmissionPolicy.SameAccountOnly,
        "same_account_and_device_code" => LanAdmissionPolicy.SameAccountAndDeviceCode,
        _ => LanAdmissionPolicy.Off,
    };
}

/// <summary>LAN 显式拒绝/安全校验失败：按产品要求不自动回退 WAN/中继。</summary>
public class LanConnectException : InvalidOperationException
{
    public LanConnectException(string reason, string message) : base(message)
    {
        Reason = reason;
    }

    public string Reason { get; }
}

public sealed class LanRejectedException : LanConnectException
{
    public LanRejectedException(string reason, string message) : base(reason, message) { }
}

public sealed class LanSecurityException : LanConnectException
{
    public LanSecurityException(string reason, string message) : base(reason, message) { }
}

/// <summary>LAN 监听/直连 UDP 端口被占用或无法绑定（独占绑定冲突）。</summary>
public sealed class LanPortInUseException : InvalidOperationException
{
    public LanPortInUseException(int port, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Port = port;
    }

    public int Port { get; }
}

public sealed class LanQueryMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = LanConstants.Query;
    [JsonPropertyName("ver")] public int Version { get; set; } = LanConstants.ProtocolVersion;
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("target_device_id")] public string? TargetDeviceId { get; set; }
}

public sealed class LanReplyMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = LanConstants.Reply;
    [JsonPropertyName("ver")] public int Version { get; set; } = LanConstants.ProtocolVersion;
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    [JsonPropertyName("requester_device_id")] public string RequesterDeviceId { get; set; } = string.Empty;
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("pub_key")] public string PublicKey { get; set; } = string.Empty;
    [JsonPropertyName("policy")] public string Policy { get; set; } = string.Empty;
    [JsonPropertyName("busy")] public bool Busy { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
}

public sealed class LanConnectMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = LanConstants.Connect;
    [JsonPropertyName("ver")] public int Version { get; set; } = LanConstants.ProtocolVersion;
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    [JsonPropertyName("timestamp")] public long TimestampMs { get; set; }
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("target_device_id")] public string TargetDeviceId { get; set; } = string.Empty;
    [JsonPropertyName("pub_key")] public string PublicKey { get; set; } = string.Empty;
    [JsonPropertyName("auth_mode")] public string AuthMode { get; set; } = string.Empty;
    [JsonPropertyName("token")] public string? Token { get; set; }
    [JsonPropertyName("password")] public string? Password { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
}

public sealed class LanAcceptMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = LanConstants.Accept;
    [JsonPropertyName("ver")] public int Version { get; set; } = LanConstants.ProtocolVersion;
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("target_device_id")] public string TargetDeviceId { get; set; } = string.Empty;
    [JsonPropertyName("pub_key")] public string PublicKey { get; set; } = string.Empty;
    [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
}

public sealed class LanRejectMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = LanConstants.Reject;
    [JsonPropertyName("ver")] public int Version { get; set; } = LanConstants.ProtocolVersion;
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("target_device_id")] public string TargetDeviceId { get; set; } = string.Empty;
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string? ErrorMessage { get; set; }
}

public static class LanProtocol
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Serialize<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);

    public static T? Deserialize<T>(ReadOnlySpan<byte> payload) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryPeekType(ReadOnlySpan<byte> payload, out string type)
    {
        type = string.Empty;
        int i = 0;
        while (i < payload.Length && (payload[i] == (byte)' ' || payload[i] == (byte)'\t' || payload[i] == (byte)'\r' || payload[i] == (byte)'\n'))
        {
            i++;
        }
        if (i >= payload.Length || payload[i] != (byte)'{')
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(payload.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            if (doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
            {
                type = t.GetString() ?? string.Empty;
                return type.Length > 0;
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }

    public static string ReplySignPayload(int version, string nonce, string requesterDeviceId, string hostDeviceId, string publicKey, string policy, bool busy) =>
        $"lan.reply\n{version}\n{nonce}\n{requesterDeviceId}\n{hostDeviceId}\n{publicKey}\n{policy}\n{(busy ? "1" : "0")}";

    public static string ConnectSignPayload(int version, string nonce, long timestampMs, string requesterDeviceId, string targetDeviceId, string publicKey, string authMode, string credential) =>
        $"lan.connect\n{version}\n{nonce}\n{timestampMs}\n{requesterDeviceId}\n{targetDeviceId}\n{publicKey}\n{authMode}\n{credential}";

    public static string AcceptSignPayload(int version, string nonce, string hostDeviceId, string requesterDeviceId, string publicKey) =>
        $"lan.accept\n{version}\n{nonce}\n{hostDeviceId}\n{requesterDeviceId}\n{publicKey}";

    public static string SignToBase64(byte[] seed, string payload) => Convert.ToBase64String(Ed25519.Sign(seed, Encoding.UTF8.GetBytes(payload)));

    public static bool VerifyBase64(string publicKeyBase64, string payload, string signatureBase64)
    {
        try
        {
            byte[] publicKey = Convert.FromBase64String(publicKeyBase64);
            byte[] signature = Convert.FromBase64String(signatureBase64);
            if (publicKey.Length != Ed25519.PublicKeySize || signature.Length != Ed25519.SignatureSize)
            {
                return false;
            }
            return Ed25519.Verify(publicKey, Encoding.UTF8.GetBytes(payload), signature);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool IsValidPublicKeyBase64(string? publicKeyBase64)
    {
        if (string.IsNullOrEmpty(publicKeyBase64))
        {
            return false;
        }
        try
        {
            return Convert.FromBase64String(publicKeyBase64).Length == Ed25519.PublicKeySize;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
