using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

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

public static class HostLockNames
{
    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];

    /// <summary>沿用旧 P2PRemote.Host 的互斥锁命名，确保 App 与独立 Host/agent 不会同时占用同一 host.json。</summary>
    public static string ForHostConfig(string hostConfigPath) => "P2PRemote.Host." + Hash(Path.GetFullPath(hostConfigPath));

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
