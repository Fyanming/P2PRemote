using System.IO;
using System.Text.Json;
using P2PRemote.App.Models;

namespace P2PRemote.App.Services;

public sealed class SessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _dir;
    private readonly string _sessionPath;

    public SessionStore(string? dataDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            _dir = Path.GetFullPath(dataDirectory);
        }
        else
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            _dir = Path.Combine(root, "P2PRemote");
        }
        _sessionPath = Path.Combine(_dir, "session.json");
    }

    public AccountSession? Current { get; private set; }

    public AccountSession? Load()
    {
        try
        {
            if (!File.Exists(_sessionPath))
            {
                return null;
            }
            var session = JsonSerializer.Deserialize<AccountSession>(File.ReadAllText(_sessionPath));
            Current = session;
            return session;
        }
        catch
        {
            return null;
        }
    }

    public void Save(AccountSession session, bool persist)
    {
        Current = session;
        if (!persist)
        {
            try
            {
                if (File.Exists(_sessionPath))
                {
                    File.Delete(_sessionPath);
                }
            }
            catch
            {
            }
            return;
        }
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(_sessionPath, JsonSerializer.Serialize(session, JsonOptions));
        }
        catch
        {
            // 本地存储失败不阻断登录；会话仍在内存中可用。
        }
    }

    public void Clear()
    {
        Current = null;
        try
        {
            if (File.Exists(_sessionPath))
            {
                File.Delete(_sessionPath);
            }
        }
        catch
        {
        }
    }

    public string DataDirectory => _dir;
}
