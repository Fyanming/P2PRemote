using System.Security.Cryptography;
using System.Text;

namespace P2PRemote.Update;

/// <summary>
/// 安装目录跨进程更新锁：文件独占锁（随进程退出自动释放，崩溃不留死锁）+ Windows 命名互斥；
/// 协调器在暂停/下载/安装事务开始时持有，辅助替换进程在父进程退出后获取，避免两个实例同时替换或竞争 .updater.exe。
/// </summary>
public sealed class UpdateInstallLock : IDisposable
{
    private readonly FileStream _stream;
    private Mutex? _mutex;
    private int _disposed;

    private UpdateInstallLock(string lockFilePath, FileStream stream, Mutex? mutex)
    {
        LockFilePath = lockFilePath;
        _stream = stream;
        _mutex = mutex;
    }

    public string LockFilePath { get; }

    public static UpdateInstallLock Acquire(string targetExe, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(targetExe))
        {
            throw new ArgumentException("目标可执行文件路径不能为空", nameof(targetExe));
        }
        string target = Path.GetFullPath(targetExe);
        string dir = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("无法解析安装目录");
        Directory.CreateDirectory(dir);
        string lockPath = target + ".update.lock";
        DateTime deadline = timeout is { } t && t > TimeSpan.Zero
            ? DateTime.UtcNow + t
            : DateTime.UtcNow;
        string lockHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(target.ToLowerInvariant())))[..16];
        string mutexName = "Global\\P2PRemote.Update." + lockHash;
        Exception? last = null;
        while (true)
        {
            Mutex? mutex = null;
            FileStream? stream = null;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        mutex = new Mutex(initiallyOwned: false, mutexName);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // 某些受限会话无法创建 Global 命名对象时回退到 Local；文件独占锁仍然跨进程生效。
                        mutex = new Mutex(initiallyOwned: false, mutexName.Replace("Global\\", "Local\\", StringComparison.Ordinal));
                    }
                    bool acquired;
                    try
                    {
                        acquired = mutex.WaitOne(0, false);
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                    }
                    if (!acquired)
                    {
                        mutex.Dispose();
                        throw new IOException("更新命名互斥被其它实例持有");
                    }
                }
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    stream.SetLength(0);
                    byte[] info = Encoding.UTF8.GetBytes($"pid={Environment.ProcessId} target={target} utc={DateTimeOffset.UtcNow:O}");
                    stream.Write(info);
                    stream.Flush();
                }
                catch
                {
                }
                return new UpdateInstallLock(lockPath, stream, mutex);
            }
            catch (UnauthorizedAccessException ex) when (lockPath.StartsWith(dir, PathComparison))
            {
                // 安装目录不可写（如受保护目录）：回退到临时目录的同哈希锁文件；命名互斥仍生效，
                // 受保护目录的更新由服务联动/UAC 流程负责，不应在此提前判失败。
                last = ex;
                try { stream?.Dispose(); } catch { }
                try { mutex?.Dispose(); } catch { }
                lockPath = Path.Combine(Path.GetTempPath(), $".p2p-update-{lockHash}.lock");
                if (DateTime.UtcNow >= deadline)
                {
                    throw new UpdateLockException($"另一个实例正在更新或安装目录被占用：{ex.Message}", ex);
                }
                Thread.Sleep(150);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                try { stream?.Dispose(); } catch { }
                try { mutex?.Dispose(); } catch { }
                if (DateTime.UtcNow >= deadline)
                {
                    throw new UpdateLockException($"另一个实例正在更新或安装目录被占用：{ex.Message}", ex);
                }
                Thread.Sleep(150);
            }
        }
    }

    public static bool TryAcquire(string targetExe, out UpdateInstallLock? handle, TimeSpan? timeout = null)
    {
        try
        {
            handle = Acquire(targetExe, timeout);
            return true;
        }
        catch (UpdateLockException)
        {
            handle = null;
            return false;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _stream.Dispose();
        }
        catch
        {
        }
        // 不删除锁文件：删除会与等待中的实例产生 unlink/新建 inode 竞争，导致 Unix 上两个实例同时持锁。
        Mutex? mutex = Interlocked.Exchange(ref _mutex, null);
        try
        {
            mutex?.ReleaseMutex();
        }
        catch
        {
        }
        try
        {
            mutex?.Dispose();
        }
        catch
        {
        }
    }
}

public sealed class UpdateLockException : Exception
{
    public UpdateLockException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
