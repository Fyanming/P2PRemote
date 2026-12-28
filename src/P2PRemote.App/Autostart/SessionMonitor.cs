using System.Runtime.InteropServices;

namespace P2PRemote.App.Autostart;

public enum WtsSessionChangeKind
{
    ConsoleConnect = 0x1,
    ConsoleDisconnect = 0x2,
    RemoteConnect = 0x3,
    RemoteDisconnect = 0x4,
    SessionLogon = 0x5,
    SessionLogoff = 0x6,
    SessionLock = 0x7,
    SessionUnlock = 0x8,
    SessionCreate = 0x10,
    SessionTerminate = 0x11,
    Other = 0,
}

/// <summary>需要重启助手的“控制台会话切换”事件集合；锁屏/解锁/登录/注销同一会话只做桌面刷新不重启助手。</summary>
public sealed class SessionMonitor : IDisposable
{
    public const int NotifyForThisSession = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct WtsSessionNotification
    {
        public int Size;
        public int SessionId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly object _dispatchGate = new();
    private readonly Action<string>? _log;
    private Task? _pollTask;
    private uint _lastActiveSession;
    private long _activeVersion;
    private long _lastDispatchedVersion;
    private bool _started;
    private int _disposed;

    public SessionMonitor(Action<string>? log = null)
    {
        _log = log;
        _lastActiveSession = GetActiveConsoleSessionIdSafe();
    }

    public event Action<uint>? ActiveConsoleSessionChanged;
    public event Action<WtsSessionChangeKind, int>? SessionEvent;

    public uint ActiveConsoleSessionId => _lastActiveSession;

    public static uint QueryActiveConsoleSessionId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }
        uint sid = WTSGetActiveConsoleSessionId();
        return IsValidConsoleSession(sid) ? sid : 0;
    }

    public static bool IsValidConsoleSession(uint sid)
    {
        return sid != 0 && sid != 0xFFFFFFFF;
    }

    private static uint GetActiveConsoleSessionIdSafe() => QueryActiveConsoleSessionId();

    /// <summary>判断会话是否处于可交互连接态（查询失败时保守返回 true，由助手抓屏再确认）。</summary>
    public static bool IsSessionInteractive(uint sessionId)
    {
        if (!IsValidConsoleSession(sessionId) || !OperatingSystem.IsWindows())
        {
            return false;
        }
        // WTSConnectState = 8; WTSActive=0 / WTSConnected=1 / WTSShadow=3 视为控制台可用。
        if (!WTSQuerySessionInformationW(IntPtr.Zero, (int)sessionId, 8, out IntPtr buffer, out int bytes))
        {
            return true;
        }
        try
        {
            int state = bytes >= 4 ? Marshal.ReadInt32(buffer) : -1;
            return state is 0 or 1 or 3;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }
        _started = true;
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>SCM SERVICE_CONTROL_SESSIONCHANGE 回调入口（事件）与 1s 轮询兜底共用同一套判定。</summary>
    public void OnSessionChange(int eventType, int sessionId)
    {
        WtsSessionChangeKind kind = eventType switch
        {
            0x1 => WtsSessionChangeKind.ConsoleConnect,
            0x2 => WtsSessionChangeKind.ConsoleDisconnect,
            0x3 => WtsSessionChangeKind.RemoteConnect,
            0x4 => WtsSessionChangeKind.RemoteDisconnect,
            0x5 => WtsSessionChangeKind.SessionLogon,
            0x6 => WtsSessionChangeKind.SessionLogoff,
            0x7 => WtsSessionChangeKind.SessionLock,
            0x8 => WtsSessionChangeKind.SessionUnlock,
            0x10 => WtsSessionChangeKind.SessionCreate,
            0x11 => WtsSessionChangeKind.SessionTerminate,
            _ => WtsSessionChangeKind.Other,
        };
        try
        {
            SessionEvent?.Invoke(kind, sessionId);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[session] 事件订阅者异常: {ex.Message}");
        }
        if (kind is WtsSessionChangeKind.SessionTerminate)
        {
            // 控制台会话终止需立即重查，不能等待 1s 轮询。
            RecheckActiveSession();
            return;
        }
        if (kind is WtsSessionChangeKind.SessionCreate or WtsSessionChangeKind.Other)
        {
            return;
        }
        // 事件只做提示，最终以 WTSGetActiveConsoleSessionId 轮询/重查为准。
        RecheckActiveSession();
    }

    private void RecheckActiveSession()
    {
        uint active = GetActiveConsoleSessionIdSafe();
        uint previous;
        long version;
        lock (_gate)
        {
            previous = _lastActiveSession;
            if (active == previous)
            {
                return;
            }
            _lastActiveSession = active;
            version = ++_activeVersion;
        }
        // 串行投递并按版本丢弃过期事件，避免 SCM 回调与轮询并发乱序。
        lock (_dispatchGate)
        {
            if (version <= _lastDispatchedVersion)
            {
                return;
            }
            _lastDispatchedVersion = version;
            _log?.Invoke($"[session] 活动控制台会话变化: {previous} -> {active}");
            try
            {
                ActiveConsoleSessionChanged?.Invoke(active);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[session] ActiveConsoleSessionChanged 订阅者异常: {ex.Message}");
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            try
            {
                RecheckActiveSession();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[session] 轮询异常: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        _cts.Dispose();
    }
}
