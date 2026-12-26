using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Lan;

/// <summary>设备在 LAN 上使用的 Ed25519 身份（种子持久化在本地文件，公钥随 lan.reply/lan.connect 发送）。</summary>
public sealed class LanIdentity
{
    public LanIdentity(string deviceId, byte[] seed)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("deviceId 不能为空", nameof(deviceId));
        }
        if (seed.Length != Ed25519.SeedSize)
        {
            throw new ArgumentException("Ed25519 种子必须为 32 字节", nameof(seed));
        }
        DeviceId = deviceId;
        Seed = seed.ToArray();
        PublicKeyBytes = Ed25519.GetPublicKey(Seed);
        PublicKeyBase64 = Convert.ToBase64String(PublicKeyBytes);
    }

    public string DeviceId { get; }
    public byte[] Seed { get; }
    public byte[] PublicKeyBytes { get; }
    public string PublicKeyBase64 { get; }

    public string SignToBase64(string payload) => LanProtocol.SignToBase64(Seed, payload);

    public bool Verify(string payload, string signatureBase64) =>
        LanProtocol.VerifyBase64(PublicKeyBase64, payload, signatureBase64);

    public static LanIdentity Create(string deviceId, byte[]? seed = null) => new(deviceId, seed ?? Ed25519.GenerateSeed());

    /// <summary>从本地 JSON 文件加载设备种子；不存在或损坏时为该设备生成新种子并持久化。</summary>
    public static LanIdentity LoadOrCreate(string path, string deviceId)
    {
        LanIdentityStore store = LanIdentityStore.Load(path);
        if (store.TryGetSeed(deviceId, out byte[] seed))
        {
            return new LanIdentity(deviceId, seed);
        }
        var created = Create(deviceId);
        store.SetSeed(deviceId, created.Seed);
        store.Save(path);
        return created;
    }
}

/// <summary>本地持久化多设备 LAN 种子（JSON：devices[deviceId]=base64(seed)）。</summary>
public sealed class LanIdentityStore
{
    [JsonPropertyName("devices")]
    public Dictionary<string, string> Devices { get; set; } = new(StringComparer.Ordinal);

    public static string DefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Path.GetTempPath(), "P2PRemote");
        }
        return Path.Combine(root, "P2PRemote", "lan_identity.json");
    }

    public static LanIdentityStore Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var store = JsonSerializer.Deserialize<LanIdentityStore>(File.ReadAllText(path));
                if (store is not null)
                {
                    store.Devices = new Dictionary<string, string>(store.Devices ?? new(), StringComparer.Ordinal);
                    return store;
                }
            }
        }
        catch
        {
        }
        return new LanIdentityStore();
    }

    public bool TryGetSeed(string deviceId, out byte[] seed)
    {
        seed = Array.Empty<byte>();
        if (!Devices.TryGetValue(deviceId, out string? text))
        {
            return false;
        }
        try
        {
            byte[] bytes = Convert.FromBase64String(text);
            if (bytes.Length != Ed25519.SeedSize)
            {
                return false;
            }
            seed = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public void SetSeed(string deviceId, byte[] seed) => Devices[deviceId] = Convert.ToBase64String(seed);

    public void Save(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 持久化失败不阻断 LAN 会话，本次使用内存种子。
        }
    }
}
