using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Lan;

public enum LanTrustResult
{
    /// <summary>已知设备且公钥一致。</summary>
    Matched,

    /// <summary>首次见到该设备，已按 TOFU 固定公钥。</summary>
    PinnedFirstUse,

    /// <summary>已知设备但公钥不一致：必须拒绝且不得发送凭据。</summary>
    Mismatch,
}

/// <summary>
/// LAN 设备公钥信任存储（TOFU：首次见面固定公钥；后续不一致直接拒绝）。
/// 若服务端将来提供设备注册公钥，可通过 <see cref="ServerKeyLookup"/> 优先比对服务端值。
/// </summary>
public sealed class LanTrustStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TrustEntry> _keys;

    public LanTrustStore(string? path = null, LanServerKeyLookup? serverKeyLookup = null)
    {
        FilePath = path;
        ServerKeyLookup = serverKeyLookup;
        _keys = LoadEntries(path);
    }

    public string? FilePath { get; }
    public LanServerKeyLookup? ServerKeyLookup { get; }

    public static LanTrustStore Shared { get; } = new(DefaultPath());

    public static string DefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Path.GetTempPath(), "P2PRemote");
        }
        return Path.Combine(root, "P2PRemote", "lan_trust.json");
    }

    public LanTrustResult VerifyOrPin(string deviceId, string publicKeyBase64)
    {
        if (!LanProtocol.IsValidPublicKeyBase64(publicKeyBase64))
        {
            return LanTrustResult.Mismatch;
        }

        // 服务端注册值优先（若后续服务端接口提供）；当前服务端未注册公钥时回落 TOFU。
        string? serverKey = null;
        try
        {
            serverKey = ServerKeyLookup?.Invoke(deviceId);
        }
        catch
        {
        }
        if (!string.IsNullOrEmpty(serverKey))
        {
            return KeysEqual(serverKey, publicKeyBase64) ? LanTrustResult.Matched : LanTrustResult.Mismatch;
        }

        bool changed = false;
        lock (_gate)
        {
            if (_keys.TryGetValue(deviceId, out TrustEntry? existing) && !string.IsNullOrEmpty(existing.PublicKey))
            {
                return KeysEqual(existing.PublicKey, publicKeyBase64) ? LanTrustResult.Matched : LanTrustResult.Mismatch;
            }
            _keys[deviceId] = new TrustEntry
            {
                PublicKey = publicKeyBase64,
                FirstSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            changed = true;
        }
        if (changed)
        {
            Save();
        }
        return LanTrustResult.PinnedFirstUse;
    }

    public bool TryGetPinned(string deviceId, out string publicKeyBase64)
    {
        lock (_gate)
        {
            if (_keys.TryGetValue(deviceId, out TrustEntry? entry) && !string.IsNullOrEmpty(entry.PublicKey))
            {
                publicKeyBase64 = entry.PublicKey;
                return true;
            }
        }
        publicKeyBase64 = string.Empty;
        return false;
    }

    /// <summary>移除某设备固定公钥（设备重装/重置后由用户显式操作）。</summary>
    public bool Remove(string deviceId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _keys.Remove(deviceId);
        }
        if (removed)
        {
            Save();
        }
        return removed;
    }

    private static bool KeysEqual(string a, string b)
    {
        try
        {
            byte[] left = Convert.FromBase64String(a);
            byte[] right = Convert.FromBase64String(b);
            return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void Save()
    {
        string? path = FilePath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            TrustFile file;
            lock (_gate)
            {
                file = new TrustFile { Keys = new Dictionary<string, TrustEntry>(_keys, StringComparer.Ordinal) };
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }

    private static Dictionary<string, TrustEntry> LoadEntries(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return new Dictionary<string, TrustEntry>(StringComparer.Ordinal);
        }
        try
        {
            if (!File.Exists(path))
            {
                return new Dictionary<string, TrustEntry>(StringComparer.Ordinal);
            }
            var file = JsonSerializer.Deserialize<TrustFile>(File.ReadAllText(path));
            return new Dictionary<string, TrustEntry>(file?.Keys ?? new(), StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, TrustEntry>(StringComparer.Ordinal);
        }
    }
}

public delegate string? LanServerKeyLookup(string deviceId);

public sealed class TrustFile
{
    [JsonPropertyName("keys")]
    public Dictionary<string, TrustEntry> Keys { get; set; } = new();
}

public sealed class TrustEntry
{
    [JsonPropertyName("pub_key")]
    public string PublicKey { get; set; } = string.Empty;

    [JsonPropertyName("first_seen")]
    public long FirstSeen { get; set; }
}
