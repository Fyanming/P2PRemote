using System.IO;
using System.Text.Json;
using P2PRemote.App.Models;

namespace P2PRemote.App.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public SettingsService(SessionStore store)
    {
        DataDirectory = store.DataDirectory;
        _path = Path.Combine(DataDirectory, "settings.json");
        Current = Load();
    }

    public string DataDirectory { get; }

    public AppSettings Current { get; private set; }

    public event EventHandler? Changed;

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(Current, JsonOptions));
        }
        catch
        {
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Replace(AppSettings settings)
    {
        Current = settings;
        Save();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path));
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
        }
        return new AppSettings();
    }
}
