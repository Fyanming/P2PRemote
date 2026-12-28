using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.App.Services;

/// <summary>远控中本地更新后自动重连的临时交接信息（新进程读取一次后立即删除，TTL 180 秒）。</summary>
public sealed class UpdateResumeInfo
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public bool IsViewOnly { get; set; }
    public bool IsAssist { get; set; }
    public string WallpaperKey { get; set; } = "home";
    public long CreatedUnixMs { get; set; }

    /// <summary>仅内存使用，不序列化明文；落盘时用 DPAPI CurrentUser 加密到 ProtectedPassword。</summary>
    [JsonIgnore]
    public string? ConnectionPassword { get; set; }

    [JsonPropertyName("protected_password")]
    public string? ProtectedPassword { get; set; }
}

/// <summary>
/// 恢复上下文存储：update/resume.bin，DPAPI CurrentUser 加密跨账号连接密码，180s TTL、读取即删、不写日志。
/// 加密不可用时绝不降级写明文（同账号会话重启后仍可自动重连，跨账号需重新输入密码）。
/// </summary>
public sealed class UpdateResumeStore
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(180);
    private readonly string _path;

    public UpdateResumeStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "update", "resume.bin");
    }

    public string FilePath => _path;

    public void Save(UpdateResumeInfo info)
    {
        try
        {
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
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = false }));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
        }
    }

    public UpdateResumeInfo? TryTake(TimeSpan? maxAge = null)
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }
            string json = File.ReadAllText(_path);
            TryDelete();
            UpdateResumeInfo? info = JsonSerializer.Deserialize<UpdateResumeInfo>(json);
            if (info is null || string.IsNullOrWhiteSpace(info.DeviceId))
            {
                return null;
            }
            long created = info.CreatedUnixMs;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TimeSpan age = maxAge ?? DefaultTtl;
            if (created > 0 && now - created > age.TotalMilliseconds)
            {
                return null;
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
            return info;
        }
        catch
        {
            return null;
        }
    }

    public void Clear() => TryDelete();

    private void TryDelete()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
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
