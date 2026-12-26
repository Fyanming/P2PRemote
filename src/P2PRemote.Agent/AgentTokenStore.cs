using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using P2PRemote.Crypto;

namespace P2PRemote.Agent;

/// <summary>
/// 本机 API Bearer token 存储：32 字节随机数 → 64 位 hex；Windows 默认 DPAPI(CurrentUser) 保护后落盘；
/// 支持轮换/关闭；常量时间校验；不写日志、不放入 URL。
/// </summary>
public sealed class AgentTokenStore
{
    private sealed class TokenFileModel
    {
        public int Version { get; set; } = 1;
        public string Protector { get; set; } = string.Empty;
        public string ProtectedToken { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = string.Empty;
    }

    private readonly object _gate = new();
    private readonly string _path;
    private readonly IKeyProtector _protector;
    private string? _token;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "P2PRemote",
        "agent",
        "api-token.dat");

    public AgentTokenStore(string? path = null, IKeyProtector? protector = null)
    {
        _path = path ?? DefaultPath;
        _protector = protector ?? (OperatingSystem.IsWindows()
            ? new DpapiProtector()
            : throw new PlatformNotSupportedException("非 Windows 环境请显式传入 token 保护器"));
        TryLoad();
    }

    public string FilePath => _path;

    /// <summary>仅设置页/测试可读取当前 token（用于复制/测试连接）；不写日志。</summary>
    public string? CurrentToken
    {
        get { lock (_gate) return _token; }
    }

    public bool IsConfigured
    {
        get { lock (_gate) return !string.IsNullOrEmpty(_token); }
    }

    public bool TryLoad()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
            {
                _token = null;
                return false;
            }
            try
            {
                TokenFileModel? model = JsonSerializer.Deserialize<TokenFileModel>(File.ReadAllText(_path, Encoding.UTF8));
                if (model is null || model.Version != 1 || string.IsNullOrEmpty(model.ProtectedToken))
                {
                    _token = null;
                    return false;
                }
                byte[] protectedBytes = Convert.FromBase64String(model.ProtectedToken);
                byte[] tokenBytes = _protector.Unprotect(protectedBytes);
                bool valid = tokenBytes.Length == 32;
                string? token = valid ? Convert.ToHexString(tokenBytes).ToLowerInvariant() : null;
                CryptographicOperations.ZeroMemory(tokenBytes);
                _token = token;
                return token is not null;
            }
            catch (Exception ex)
            {
                _token = null;
                throw new InvalidDataException($"API token 文件损坏或无法解密（{_path}），已拒绝静默重建；请由用户显式轮换 token: {ex.Message}", ex);
            }
        }
    }

    /// <summary>生成并保存新 token（轮换/首次启用）。返回 64 位 hex。</summary>
    public string Rotate()
    {
        lock (_gate)
        {
            byte[] tokenBytes = RandomNumberGenerator.GetBytes(32);
            string token = Convert.ToHexString(tokenBytes).ToLowerInvariant();
            byte[] protectedBytes = _protector.Protect(tokenBytes);
            CryptographicOperations.ZeroMemory(tokenBytes);
            SaveLocked(protectedBytes);
            _token = token;
            return token;
        }
    }

    /// <summary>首次启用时生成 token；已有则复用。</summary>
    public string EnsureToken()
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(_token))
            {
                return _token;
            }
        }
        return Rotate();
    }

    /// <summary>关闭 API 时清除 token 文件与内存值（旧 token 立即失效）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _token = null;
            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public bool Verify(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }
        lock (_gate)
        {
            if (string.IsNullOrEmpty(_token) || token.Length != _token.Length)
            {
                return false;
            }
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(token.ToLowerInvariant()),
                Encoding.ASCII.GetBytes(_token));
        }
    }

    private void SaveLocked(byte[] protectedBytes)
    {
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var model = new TokenFileModel
        {
            Version = 1,
            Protector = _protector.Name,
            ProtectedToken = Convert.ToBase64String(protectedBytes),
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
        };
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(model), Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
            }
        }
        File.Move(tmp, _path, overwrite: true);
    }
}
