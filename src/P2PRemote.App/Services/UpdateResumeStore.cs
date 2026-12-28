using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.App.Services;

/// <summary>远控中本地更新后自动重连的临时交接信息（新进程读取一次后立即删除，TTL 180 秒）。</summary>
public sealed class UpdateResumeInfo
{
    public string SessionKey { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public bool IsViewOnly { get; set; }
    public bool IsAssist { get; set; }
    public string WallpaperKey { get; set; } = "home";

    /// <summary>切换时刻 Unix 毫秒（TTL 从此起算；下载阶段不写入/不计时）。</summary>
    public long CreatedUnixMs { get; set; }

    /// <summary>仅内存使用，不序列化明文；落盘时用 DPAPI CurrentUser 加密到 ProtectedPassword。</summary>
    [JsonIgnore]
    public string? ConnectionPassword { get; set; }

    [JsonPropertyName("protected_password")]
    public string? ProtectedPassword { get; set; }
}

/// <summary>
/// 恢复上下文存储：update/resume-&lt;sessionKey&gt;.bin（按远控窗口会话区分，避免并发互相覆盖），
/// 仅在下载校验通过、切换前写入；TTL 从切换（applying）时刻起算 180 秒；DPAPI CurrentUser 加密密码，不写日志。
/// </summary>
public sealed class UpdateResumeStore
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(180);
    private readonly string _directory;
    private readonly object _gate = new();
    private string? _activeSessionKey;

    public UpdateResumeStore(string dataDirectory)
    {
        _directory = Path.Combine(dataDirectory, "update");
    }

    public string FilePath
    {
        get
        {
            lock (_gate)
            {
                return _activeSessionKey is null
                    ? Path.Combine(_directory, "resume.bin")
                    : FileFor(_activeSessionKey);
            }
        }
    }

    public string DirectoryPath => _directory;

    private string FileFor(string sessionKey) =>
        Path.Combine(_directory, "resume-" + SanitizeKey(sessionKey) + ".bin");

    private static string SanitizeKey(string key)
    {
        char[] chars = key.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    /// <summary>写入/更新本会话交接信息（在下载校验通过后调用）；CreatedUnixMs 初始为写入时刻，切换前由 Touch 刷新。</summary>
    public void Save(UpdateResumeInfo info)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(info.SessionKey))
            {
                info.SessionKey = Guid.NewGuid().ToString("N");
            }
            info.CreatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!string.IsNullOrEmpty(info.ConnectionPassword))
            {
                byte[]? protectedBytes = DpapiProtect(System.Text.Encoding.UTF8.GetBytes(info.ConnectionPassword));
                info.ProtectedPassword = protectedBytes is null ? null : Convert.ToBase64String(protectedBytes);
            }
            else
            {
                info.ProtectedPassword = null;
            }
            lock (_gate)
            {
                _activeSessionKey = info.SessionKey;
            }
            WriteFile(FileFor(info.SessionKey), info);
        }
        catch
        {
        }
    }

    /// <summary>切换前刷新 TTL 起点（从切换时刻起算）。</summary>
    public void Touch()
    {
        try
        {
            string? key;
            lock (_gate)
            {
                key = _activeSessionKey;
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }
            string path = FileFor(key);
            if (!File.Exists(path))
            {
                return;
            }
            UpdateResumeInfo? info = JsonSerializer.Deserialize<UpdateResumeInfo>(File.ReadAllText(path));
            if (info is null)
            {
                return;
            }
            info.CreatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            WriteFile(path, info);
        }
        catch
        {
        }
    }

    private static void WriteFile(string path, UpdateResumeInfo info)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = false }));
        File.Move(tmp, path, overwrite: true);
    }

    public UpdateResumeInfo? TryTake(TimeSpan? maxAge = null)
    {
        IReadOnlyList<UpdateResumeInfo> all = TryTakeAll(maxAge);
        return all.Count == 0 ? null : all[0];
    }

    /// <summary>读取并消费全部会话交接文件（旧版 resume.bin + 按会话区分的 resume-*.bin），TTL 过期丢弃。</summary>
    public IReadOnlyList<UpdateResumeInfo> TryTakeAll(TimeSpan? maxAge = null)
    {
        var result = new List<UpdateResumeInfo>();
        try
        {
            if (!Directory.Exists(_directory))
            {
                return result;
            }
            foreach (string path in Directory.EnumerateFiles(_directory, "resume*.bin"))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    TryDeleteFile(path);
                    UpdateResumeInfo? info = JsonSerializer.Deserialize<UpdateResumeInfo>(json);
                    if (info is null || string.IsNullOrWhiteSpace(info.DeviceId))
                    {
                        continue;
                    }
                    long created = info.CreatedUnixMs;
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    TimeSpan age = maxAge ?? DefaultTtl;
                    if (created <= 0 || now - created > age.TotalMilliseconds)
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(info.ProtectedPassword))
                    {
                        try
                        {
                            byte[]? plain = DpapiUnprotect(Convert.FromBase64String(info.ProtectedPassword));
                            if (plain is not null)
                            {
                                info.ConnectionPassword = System.Text.Encoding.UTF8.GetString(plain);
                            }
                        }
                        catch
                        {
                            info.ConnectionPassword = null;
                        }
                    }
                    info.ProtectedPassword = null;
                    result.Add(info);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return result;
    }

    public void Clear()
    {
        string? key;
        lock (_gate)
        {
            key = _activeSessionKey;
        }
        if (!string.IsNullOrWhiteSpace(key))
        {
            TryDeleteFile(FileFor(key));
        }
        _activeSessionKey = null;
    }

    public void ClearSession(string sessionKey)
    {
        if (!string.IsNullOrWhiteSpace(sessionKey))
        {
            TryDeleteFile(FileFor(sessionKey));
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[]? DpapiProtect(byte[] plain)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        IntPtr inputPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            inputPtr = Marshal.AllocHGlobal(plain.Length);
            Marshal.Copy(plain, 0, inputPtr, plain.Length);
            var input = new DataBlob { Size = plain.Length, Data = inputPtr };
            if (!CryptProtectData(ref input, "P2PRemote update resume", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                || output.Data == IntPtr.Zero || output.Size <= 0)
            {
                return null;
            }
            byte[] result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }
        }
    }

    private static byte[]? DpapiUnprotect(byte[] protectedBytes)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        IntPtr inputPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            inputPtr = Marshal.AllocHGlobal(protectedBytes.Length);
            Marshal.Copy(protectedBytes, 0, inputPtr, protectedBytes.Length);
            var input = new DataBlob { Size = protectedBytes.Length, Data = inputPtr };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                || output.Data == IntPtr.Zero || output.Size <= 0)
            {
                return null;
            }
            byte[] result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }
        }
    }
}
