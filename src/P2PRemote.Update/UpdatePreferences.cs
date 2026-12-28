using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Update;

/// <summary>更新偏好（独立于 host.json/settings.json，GUI 与 headless 可共用同一数据目录下的 update/preferences.json）。</summary>
public sealed class UpdatePreferences
{
    [JsonPropertyName("manifest_base_url")]
    public string ManifestBaseUrl { get; set; } = UpdateTrustConfig.DefaultManifestBaseUrl;

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "stable";

    [JsonPropertyName("auto_check")]
    public bool AutoCheck { get; set; } = true;

    [JsonPropertyName("auto_install_idle")]
    public bool AutoInstallOptional { get; set; }
}

public sealed class UpdatePreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _path;

    public UpdatePreferencesStore(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("数据目录不能为空", nameof(dataDirectory));
        }
        _path = Path.Combine(Path.GetFullPath(dataDirectory), "update", "preferences.json");
    }

    public string FilePath => _path;

    public UpdatePreferences LoadOrCreate()
    {
        try
        {
            if (File.Exists(_path))
            {
                UpdatePreferences? loaded = JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                {
                    Normalize(loaded);
                    return loaded;
                }
            }
        }
        catch
        {
        }
        var created = new UpdatePreferences();
        Normalize(created);
        Save(created);
        return created;
    }

    public void Save(UpdatePreferences preferences)
    {
        Normalize(preferences);
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(preferences, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
        }
    }

    private static void Normalize(UpdatePreferences preferences)
    {
        if (string.IsNullOrWhiteSpace(preferences.ManifestBaseUrl)
            || !Uri.TryCreate(preferences.ManifestBaseUrl.Trim(), UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            preferences.ManifestBaseUrl = UpdateTrustConfig.DefaultManifestBaseUrl;
        }
        preferences.Channel = string.IsNullOrWhiteSpace(preferences.Channel)
            ? "stable"
            : preferences.Channel.Trim().ToLowerInvariant();
    }
}
