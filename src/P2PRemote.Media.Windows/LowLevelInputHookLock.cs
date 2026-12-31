using System.Runtime.InteropServices;
using P2PRemote.Session.Audio;

namespace P2PRemote.Media.Windows;

/// <summary>
/// 被控端键鼠锁原语：WH_KEYBOARD_LL / WH_MOUSE_LL 低级钩子拦截本地键盘与鼠标输入。
/// 要求 UI 访问权限：钩子仅作用于安装进程所在交互桌面（Session 0 服务下不可用/无效）；
/// 钩子回调始终立即返回（超时会被系统移除），Ctrl+Alt+Del 等系统热键无法拦截（Windows 安全边界）。
/// 看门狗（心跳超时/会话结束强制释放）由 Session 层 HostInputLockController 负责。
/// </summary>
public sealed class LowLevelInputHookLock : IHostInputLockPrimitive
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 7;
    private const int WmQuit = 0x0012;

    private readonly object _gate = new();
    private LowLevelHookProc? _keyboardProc;
    private LowLevelHookProc? _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private uint _hookThreadId;
    private bool _acquired;

    private delegate IntPtr LowLevelHookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint threadId, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out NativeMessage lpMsg, IntPtr hWnd, uint minFilter, uint maxFilter);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr handle;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pointX;
        public int pointY;
    }

    public string Name => "低级键鼠钩子（WH_KEYBOARD_LL/WH_MOUSE_LL）";

    public bool IsAcquired
    {
        get { lock (_gate) { return _acquired; } }
    }

    public bool TryAcquire(out string? error)
    {
        lock (_gate)
        {
            if (_acquired)
            {
                error = null;
                return true;
            }
            if (!Environment.UserInteractive || Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                error = "键鼠锁需要交互式桌面会话（服务/Session 0 下不可用）";
                return false;
            }
            // 钩子回调需在有消息循环的线程上保持；专用线程安装钩子并泵消息。
            _keyboardProc = HookProc;
            _mouseProc = HookProc;
            IntPtr hMod = GetModuleHandleW(null);
            var ready = new ManualResetEventSlim(false);
            bool acquired = false;
            string? acquireError = null;
            var thread = new Thread(() =>
            {
                try
                {
                    _keyboardHook = SetWindowsHookExW(WhKeyboardLl, _keyboardProc, hMod, 0);
                    _mouseHook = SetWindowsHookExW(WhMouseLl, _mouseProc, hMod, 0);
                    if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
                    {
                        acquireError = $"安装低级钩子失败 (keyboard=0x{_keyboardHook:X} mouse=0x{_mouseHook:X}, err={Marshal.GetLastWin32Error()})";
                        UnhookQuiet();
                        ready.Set();
                        return;
                    }
                    _hookThreadId = GetCurrentThreadId();
                    acquired = true;
                    ready.Set();
                    // 消息泵：保持钩子存活；WM_QUIT 退出
                    while (GetMessageW(out NativeMessage _, IntPtr.Zero, 0, 0) > 0)
                    {
                    }
                }
                catch (Exception ex)
                {
                    acquireError = $"钩子线程异常: {ex.Message}";
                    UnhookQuiet();
                    ready.Set();
                }
            })
            {
                IsBackground = true,
                Name = "P2PRemote-InputLock",
            };
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(2));
            if (!acquired)
            {
                error = acquireError ?? "安装低级钩子超时";
                _keyboardProc = null;
                _mouseProc = null;
                return false;
            }
            _acquired = true;
            error = null;
            return true;
        }
    }

    /// <summary>拦截回调：返回 1 阻断事件继续传递；立即返回以避免被系统按无响应移除。</summary>
    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            return new IntPtr(1);
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int code, IntPtr wParam, IntPtr lParam);

    public void Release()
    {
        lock (_gate)
        {
            if (!_acquired)
            {
                return;
            }
            _acquired = false;
            if (_hookThreadId != 0)
            {
                PostThreadMessageW(_hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            }
            UnhookQuiet();
            _keyboardProc = null;
            _mouseProc = null;
            _hookThreadId = 0;
        }
    }

    private void UnhookQuiet()
    {
        try
        {
            if (_keyboardHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_keyboardHook);
            }
        }
        catch
        {
        }
        try
        {
            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
            }
        }
        catch
        {
        }
        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
    }
}
