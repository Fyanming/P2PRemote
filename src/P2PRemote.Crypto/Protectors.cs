using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace P2PRemote.Crypto;

/// <summary>本地密钥/token 保护器抽象：Windows 默认 DPAPI CurrentUser，测试/非 Windows 使用显式实现。</summary>
public interface IKeyProtector
{
    string Name { get; }
    byte[] Protect(ReadOnlySpan<byte> plaintext);
    byte[] Unprotect(ReadOnlySpan<byte> protectedData);
}

/// <summary>Windows DPAPI（CurrentUser）保护器，P/Invoke crypt32，不引入额外 NuGet 依赖。</summary>
public sealed class DpapiProtector : IKeyProtector
{
    private const int CryptProtectUiForbidden = 0x01;

    public string Name => "dpapi-current-user";

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        return Transform(plaintext.ToArray(), protect: true);
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        return Transform(protectedData.ToArray(), protect: false);
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI 仅在 Windows 可用");
        }
        IntPtr inPtr = IntPtr.Zero;
        IntPtr outPtr = IntPtr.Zero;
        IntPtr descPtr = IntPtr.Zero;
        try
        {
            inPtr = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inPtr, input.Length);
            var inputBlob = new DataBlob { cbData = input.Length, pbData = inPtr };
            var outputBlob = new DataBlob();
            bool ok = protect
                ? CryptProtectData(ref inputBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outputBlob);
            if (!ok)
            {
                throw new CryptographicException($"DPAPI 调用失败 (Win32 {Marshal.GetLastWin32Error()})");
            }
            try
            {
                byte[] result = new byte[outputBlob.cbData];
                Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
                return result;
            }
            finally
            {
                if (outputBlob.pbData != IntPtr.Zero)
                {
                    LocalFree(outputBlob.pbData);
                }
            }
        }
        finally
        {
            if (inPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inPtr);
            }
            if (descPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(descPtr);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

/// <summary>非保护直通保护器：仅用于 Linux 测试/开发环境（显式选择，Windows 生产默认 DPAPI）。</summary>
public sealed class PassThroughProtector : IKeyProtector
{
    public string Name => "plain-test-only";
    public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();
    public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => protectedData.ToArray();
}

/// <summary>测试用可替换保护器（不持久化）。</summary>
public sealed class DelegateProtector : IKeyProtector
{
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;

    public DelegateProtector(Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect, string name = "delegate")
    {
        _protect = protect;
        _unprotect = unprotect;
        Name = name;
    }

    public string Name { get; }
    public byte[] Protect(ReadOnlySpan<byte> plaintext) => _protect(plaintext.ToArray());
    public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => _unprotect(protectedData.ToArray());
}

/// <summary>
/// 设备身份密钥存取：%LocalAppData%\P2PRemote\keys\device_identity.key。
/// 私钥经 IKeyProtector（Windows 默认 DPAPI CurrentUser）加密后写入 JSON；不写日志。
/// </summary>
public sealed class DeviceIdentityStore
{
    private sealed class KeyFileModel
    {
        public int Version { get; set; } = 1;
        public string Alg { get; set; } = "ed25519";
        public string Protector { get; set; } = string.Empty;
        public string ProtectedSeed { get; set; } = string.Empty;
        public string PublicKey { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = string.Empty;
    }

    public static string DefaultKeyPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2PRemote", "keys", "device_identity.key");

    /// <summary>默认保护器：Windows 使用 DPAPI CurrentUser；非 Windows 必须显式传入保护器（fail-closed）。</summary>
    public static IKeyProtector DefaultProtector =>
        OperatingSystem.IsWindows()
            ? new DpapiProtector()
            : throw new PlatformNotSupportedException("非 Windows 环境请显式传入测试用 IKeyProtector");

    public static DeviceIdentity LoadOrCreate(string? path = null, IKeyProtector? protector = null)
    {
        string keyPath = path ?? DefaultKeyPath;
        IKeyProtector effective = protector ?? DefaultProtector;
        if (File.Exists(keyPath))
        {
            return Load(keyPath, effective);
        }
        DeviceIdentity identity = DeviceIdentity.Create();
        Save(keyPath, identity, effective);
        return identity;
    }

    public static DeviceIdentity Load(string path, IKeyProtector protector)
    {
        string json = File.ReadAllText(path, Encoding.UTF8);
        KeyFileModel? model = JsonSerializer.Deserialize<KeyFileModel>(json);
        if (model is null || model.Version != 1 || model.Alg != "ed25519" || string.IsNullOrEmpty(model.ProtectedSeed))
        {
            throw new InvalidDataException("设备身份密钥文件格式无效");
        }
        byte[] protectedSeed = Convert.FromBase64String(model.ProtectedSeed);
        byte[] seed = protector.Unprotect(protectedSeed);
        DeviceIdentity identity = DeviceIdentity.FromSeed(seed);
        CryptographicOperations.ZeroMemory(seed);
        if (!string.IsNullOrEmpty(model.PublicKey) &&
            !string.Equals(model.PublicKey, identity.PublicKeyBase64Url, StringComparison.Ordinal))
        {
            throw new InvalidDataException("设备身份密钥文件公钥与私钥不匹配");
        }
        return identity;
    }

    public static void Save(string path, DeviceIdentity identity, IKeyProtector protector)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        byte[] seed = identity.ExportSeed();
        byte[] protectedSeed;
        try
        {
            protectedSeed = protector.Protect(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
        var model = new KeyFileModel
        {
            Version = 1,
            Alg = "ed25519",
            Protector = protector.Name,
            ProtectedSeed = Convert.ToBase64String(protectedSeed),
            PublicKey = identity.PublicKeyBase64Url,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
        };
        string json = JsonSerializer.Serialize(model);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json, Encoding.UTF8);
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
        File.Move(tmp, path, overwrite: true);
    }
}
