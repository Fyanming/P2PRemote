using System.IO;
using System.Text.Json;

namespace P2PRemote.App.Services;

public sealed class DeviceLocalEntry
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Favorite { get; set; }
}

public sealed class LocalHistoryEntry
{
    public string DeviceId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public long TimestampUnixMs { get; set; }
}

/// <summary>
/// 设备元数据本地持久化（%LocalAppData%\P2PRemote\devices.json）：
/// 自定义名称、收藏、已移除（本地隐藏）与连接历史。服务端可达时优先服务端，
/// 不可达（Offline）时降级本文件，联网成功后下次操作会再次尝试服务端同步。
/// </summary>
public sealed class DeviceLocalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();

    public DeviceLocalStore(string? dataDirectory = null)
    {
        string dir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "P2PRemote");
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Path.Combine(Path.GetTempPath(), "P2PRemote");
        }
        _path = Path.Combine(dir, "devices.json");
        Data = Load();
    }

    public DeviceLocalStoreData Data { get; private set; }

    public string FilePath => _path;

    // ----- 名称 -----
    public string GetName(string deviceId)
        => Data.Names.TryGetValue(deviceId, out string? name) ? name : string.Empty;

    public void SetName(string deviceId, string name)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                Data.Names.Remove(deviceId);
            }
            else
            {
                Data.Names[deviceId] = name;
            }
            Save();
        }
    }

    // ----- 收藏 -----
    public bool IsFavorite(string deviceId) => Data.Favorites.Contains(deviceId);

    public void SetFavorite(string deviceId, bool on)
    {
        lock (_gate)
        {
            bool changed = on ? !Data.Favorites.Contains(deviceId) : Data.Favorites.Contains(deviceId);
            if (changed)
            {
                if (on)
                {
                    Data.Favorites.Add(deviceId);
                }
                else
                {
                    Data.Favorites.Remove(deviceId);
                }
                Save();
            }
        }
    }

    // ----- 本地隐藏（服务端移除但服务端不可达时的降级） -----
    public bool IsHidden(string deviceId) => Data.Hidden.Contains(deviceId);

    public void SetHidden(string deviceId, bool hidden)
    {
        lock (_gate)
        {
            bool changed = hidden ? !Data.Hidden.Contains(deviceId) : Data.Hidden.Contains(deviceId);
            if (changed)
            {
                if (hidden)
                {
                    Data.Hidden.Add(deviceId);
                }
                else
                {
                    Data.Hidden.Remove(deviceId);
                }
                Save();
            }
        }
    }

    // ----- 连接历史 -----
    public void AppendHistory(string deviceId, string action, long timestampUnixMs)
    {
        lock (_gate)
        {
            Data.History.Add(new LocalHistoryEntry
            {
                DeviceId = deviceId,
                Action = action,
                TimestampUnixMs = timestampUnixMs,
            });
            if (Data.History.Count > 200)
            {
                Data.History.RemoveRange(0, Data.History.Count - 200);
            }
            Save();
        }
    }

    public IReadOnlyList<LocalHistoryEntry> GetHistory(int max = 100)
    {
        lock (_gate)
        {
            return Data.History
                .OrderByDescending(h => h.TimestampUnixMs)
                .Take(max)
                .ToList();
        }
    }

    private DeviceLocalStoreData Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<DeviceLocalStoreData>(File.ReadAllText(_path));
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
        }
        return new DeviceLocalStoreData();
    }

    private void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(_path, JsonSerializer.Serialize(Data, JsonOptions));
        }
        catch
        {
        }
    }
}

public sealed class DeviceLocalStoreData
{
    public Dictionary<string, string> Names { get; set; } = new();
    public List<string> Favorites { get; set; } = new();
    public List<string> Hidden { get; set; } = new();
    public List<LocalHistoryEntry> History { get; set; } = new();

    public void Normalize()
    {
        Favorites = Favorites.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        Hidden = Hidden.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        History = History.Where(h => h is not null).ToList();
    }
}
