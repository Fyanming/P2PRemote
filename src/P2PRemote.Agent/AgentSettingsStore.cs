using System.Text;
using System.Text.Json;

namespace P2PRemote.Agent;

/// <summary>控制端 Agent 设置持久化（仅本地；不保存 Token/账号密码/设备密钥）。</summary>
public sealed class AgentSettingsStore
{
    private sealed class Model
    {
        public bool ApiEnabled { get; set; }
        public List<string> AllowedDeviceIds { get; set; } = new();
        public bool AllowAdminRequest { get; set; }
        public int? MaxConcurrentSessions { get; set; }
        public int? DefaultTimeoutMs { get; set; }
        public int? MaxOutputBytes { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public AgentSettingsStore(string path)
    {
        _path = path;
    }

    public string FilePath => _path;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "P2PRemote",
        "agent",
        "settings.json");

    public void ApplyTo(AgentSettings settings)
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }
            Model? model = JsonSerializer.Deserialize<Model>(File.ReadAllText(_path, Encoding.UTF8), JsonOptions);
            if (model is null)
            {
                return;
            }
            settings.ApiEnabled = model.ApiEnabled;
            lock (settings.AllowedDeviceIds)
            {
                settings.AllowedDeviceIds.Clear();
                settings.AllowedDeviceIds.AddRange(model.AllowedDeviceIds
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.Ordinal));
            }
            settings.AllowAdminRequest = model.AllowAdminRequest;
            if (model.MaxConcurrentSessions is >= 1 and <= 64)
            {
                settings.MaxConcurrentSessions = model.MaxConcurrentSessions.Value;
            }
            if (model.DefaultTimeoutMs is >= 1 and <= 3_600_000)
            {
                settings.DefaultTimeoutMs = model.DefaultTimeoutMs.Value;
            }
            if (model.MaxOutputBytes is >= 1 and <= 64 * 1024 * 1024)
            {
                settings.MaxOutputBytes = model.MaxOutputBytes.Value;
            }
        }
        catch
        {
        }
    }

    public void Save(AgentSettings settings)
    {
        try
        {
            var model = new Model
            {
                ApiEnabled = settings.ApiEnabled,
                AllowedDeviceIds = settings.AllowedDeviceIds.ToList(),
                AllowAdminRequest = settings.AllowAdminRequest,
                MaxConcurrentSessions = settings.MaxConcurrentSessions,
                DefaultTimeoutMs = settings.DefaultTimeoutMs,
                MaxOutputBytes = settings.MaxOutputBytes,
            };
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(model, JsonOptions), Encoding.UTF8);
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
        }
    }
}
