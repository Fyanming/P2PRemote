using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using P2PRemote.App.Autostart;

namespace P2PRemote.App.Host;

/// <summary>进程级命名互斥锁：用于 App 单实例与同一 host.json 的被控端独占。</summary>
public sealed class NamedMutexLock : IDisposable
{
    private Mutex? _mutex;

    public NamedMutexLock(string name)
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: true, name, out bool createdNew);
            if (createdNew)
            {
                _mutex = mutex;
                Acquired = true;
            }
            else
            {
                mutex.Dispose();
            }
        }
        catch
        {
            Acquired = false;
        }
    }

    public bool Acquired { get; }

    public void Dispose()
    {
        Mutex? mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null)
        {
            return;
        }
        try
        {
            mutex.ReleaseMutex();
        }
        catch
        {
        }
        try
        {
            mutex.Dispose();
        }
        catch
        {
        }
    }
}

/// <summary>
/// 跨会话 Host 锁：Global\P2PRemote.Host.&lt;hash&gt; 命名互斥（显式 ACL 授予 SYSTEM/Administrators/安装 owner SID），
/// 服务（Session 0）与 GUI（用户会话）互斥防止双 Host 同时监听 UDP 47820/Punch。
/// 不依赖线程亲和性（不 ReleaseMutex，释放即关闭句柄）；Global 创建失败时回退 ProgramData 独占锁文件。
/// </summary>
public sealed class CrossSessionHostLock : IDisposable
{
    private Mutex? _mutex;
    private FileStream? _fileLock;
    private int _disposed;

    public CrossSessionHostLock(string hostConfigPath, string? ownerSid = null)
    {
        Name = HostLockNames.ForGlobalHost(hostConfigPath);
        try
        {
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
            if (!string.IsNullOrWhiteSpace(ownerSid) && ownerSid.StartsWith("S-1-", StringComparison.Ordinal))
            {
                try
                {
                    security.AddAccessRule(new MutexAccessRule(
                        new SecurityIdentifier(ownerSid), MutexRights.FullControl, AccessControlType.Allow));
                }
                catch
                {
                }
            }
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                if (identity.User is not null)
                {
                    security.AddAccessRule(new MutexAccessRule(identity.User, MutexRights.FullControl, AccessControlType.Allow));
                }
            }
            catch
            {
            }
            Mutex mutex = MutexAcl.Create(initiallyOwned: false, Name, out bool createdNew, security);
            if (createdNew)
            {
                _mutex = mutex;
                Acquired = true;
            }
            else
            {
                mutex.Dispose();
                Acquired = false;
                return;
            }
            return;
        }
        catch (UnauthorizedAccessException)
        {
            // 已存在但无权限打开（由服务/其他用户持有）→ 视为被占用，不误判成功。
            Acquired = false;
            return;
        }
        catch
        {
        }

        // Global 命名空间受限策略时回退 ProgramData 锁文件（独占 FileShare.None，进程退出自动释放）。
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.GetTempPath();
            }
            string dir = Path.Combine(root, "P2PRemote", "instances");
            ProgramDataSecurity.EnsureRoot(ownerSid);
            ProgramDataSecurity.EnsureDirectory(dir, ownerSid, allowOwnerWriteToDirectory: true);
            string path = Path.Combine(dir, HostLockNames.Hash(Path.GetFullPath(hostConfigPath)) + ".lock");
            if (File.Exists(path) && ProgramDataSecurity.IsPathReparsePoint(path))
            {
                Acquired = false;
                return;
            }
            _fileLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            ProgramDataSecurity.SecureFile(path, ownerSid, allowOwnerWrite: true);
            Acquired = true;
        }
        catch
        {
            Acquired = false;
        }
    }

    public string Name { get; }
    public bool Acquired { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Mutex? mutex = Interlocked.Exchange(ref _mutex, null);
        mutex?.Dispose();
        FileStream? file = Interlocked.Exchange(ref _fileLock, null);
        try
        {
            file?.Dispose();
        }
        catch
        {
        }
    }
}

public static class HostLockNames
{
    internal static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];

    /// <summary>沿用旧 P2PRemote.Host 的互斥锁命名，确保 App 与独立 Host/agent 不会同时占用同一 host.json。</summary>
    public static string ForHostConfig(string hostConfigPath) => "P2PRemote.Host." + Hash(Path.GetFullPath(hostConfigPath));

    /// <summary>跨会话 Global 命名空间锁名（服务 Session 0 与用户 GUI 互斥）。</summary>
    public static string ForGlobalHost(string hostConfigPath) => "Global\\P2PRemote.Host." + Hash(Path.GetFullPath(hostConfigPath));

    public static string ForAppInstance(string key) => "P2PRemote.App." + Hash(key);

    public static string ForAppActivate(string instanceKey) => "P2PRemote.App.Activate." + Hash(instanceKey);

    public static void SignalActivation(string instanceKey)
    {
        try
        {
            using EventWaitHandle? handle = EventWaitHandle.OpenExisting(ForAppActivate(instanceKey));
            handle.Set();
        }
        catch
        {
        }
    }
}
