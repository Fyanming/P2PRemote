using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using P2PRemote.Session.Input;

namespace P2PRemote.Media.Windows;

/// <summary>
/// SendInput 注入器短测（需在 Windows 交互桌面会话运行）：
/// 创建自带 EDIT 控件与鼠标消息跟踪的测试窗口，经真实 SendInput 注入键盘输入、Ctrl+A 组合键、
/// 点击/拖拽/滚轮，并回读验证；Session 0 下验证注入器拒绝注入。日志不输出按键内容以外的敏感信息。
/// </summary>
public static class InputInjectorSelfTest
{
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsBorder = 0x00800000;
    private const uint WsOverlappedWindow = 0x00CF0000;
    private const uint EsAutoHScroll = 0x0080;
    private const uint EsMultiLine = 0x0004;
    private const uint PmRemove = 0x0001;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;

    private const uint WmMouseMove = 0x0200;
    private const uint WmLeftButtonDown = 0x0201;
    private const uint WmLeftButtonUp = 0x0202;
    private const uint WmMouseWheel = 0x020A;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const ushort VkBack = 0x08;
    private const ushort VkControl = 0x11;
    private const ushort VkA = 0x41;
    private const ushort VkP = 0x50;
    private const ushort Vk2 = 0x32;

    private const int GwlWndProc = -4;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;

    private static readonly List<(string Name, bool Ok, string Detail)> Checks = new();
    private static IntPtr _window;
    private static IntPtr _edit;
    private static IntPtr _oldEditProc;
    private static WndProcDelegate? _wndProc;
    private static WndProcDelegate? _editProc;
    private static int _editKeyDown;
    private static int _editKeyUp;
    private static int _editChar;
    private static bool _sawCtrlA;
    private static readonly List<string> EditEvents = new();
    private static int _mouseMoves;
    private static int _leftDowns;
    private static int _leftUps;
    private static int _wheelDelta;
    private static int _downX;
    private static int _downY;
    private static int _upX;
    private static int _upY;
    private static int _dragMoves;

    public static int Run()
    {
        DpiAwareness.EnsurePerMonitorAware();
        Checks.Clear();
        using var injector = new SendInputInjector();
        if (!injector.IsAvailable)
        {
            // 非交互会话（如 SSH/服务 Session 0）：验证拒绝注入，不伪造成功。
            bool refused = !injector.TryInject(InputEvent.MouseMove(100, 100), out string? error) && !string.IsNullOrEmpty(error);
            Checks.Add(("non-interactive-refused", refused, injector.UnavailableReason ?? error ?? ""));
            return PrintResult();
        }

        Checks.Add(("interactive-available", true, $"session={Process.GetCurrentProcess().SessionId}"));

        GetCursorPos(out Point savedCursor);
        IntPtr hInstance = GetModuleHandleW(null);
        string className = "P2PInputSelfTestWindow_" + Environment.ProcessId;
        _wndProc = WindowProc;
        var wc = new WndClassEx
        {
            Size = (uint)Marshal.SizeOf<WndClassEx>(),
            Style = 0,
            WndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            Instance = hInstance,
            Background = (IntPtr)6, // COLOR_WINDOW + 1
            ClassName = className,
        };
        ushort atom = RegisterClassExW(ref wc);
        try
        {
            if (atom == 0)
            {
                Checks.Add(("register-window-class", false, $"Win32 {Marshal.GetLastWin32Error()}"));
                return PrintResult();
            }
            _window = CreateWindowExW(
                0, className, "P2PRemote 输入注入自检",
                WsOverlappedWindow | WsVisible,
                80, 80, 640, 420,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_window == IntPtr.Zero)
            {
                Checks.Add(("create-window", false, $"Win32 {Marshal.GetLastWin32Error()}"));
                return PrintResult();
            }
            _edit = CreateWindowExW(
                0, "EDIT", string.Empty,
                WsChild | WsVisible | WsBorder | EsAutoHScroll | EsMultiLine,
                10, 10, 600, 36,
                _window, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_edit == IntPtr.Zero)
            {
                Checks.Add(("create-edit", false, $"Win32 {Marshal.GetLastWin32Error()}"));
                return PrintResult();
            }
            _editProc = EditProc;
            _oldEditProc = SetWindowLongPtr(_edit, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_editProc));
            // 测试控件禁用输入法关联，避免中文 IME 拦截按键（真实远控按被控端当前输入法处理）。
            ImmAssociateContext(_edit, IntPtr.Zero);
            ShowWindow(_window, 5);
            UpdateWindow(_window);
            ActivateWindow(_window);
            Pump(100);
            SetFocus(_edit);
            Pump(100);
            Checks.Add(("keyboard-focus", GetFocus() == _edit && GetForegroundWindow() == _window,
                $"focusEdit={GetFocus() == _edit} foreground={GetForegroundWindow() == _window}"));

            TestKeyboard(injector);
            TestMouse(injector);
        }
        finally
        {
            if (_window != IntPtr.Zero)
            {
                DestroyWindow(_window);
                _window = IntPtr.Zero;
            }
            _edit = IntPtr.Zero;
            _editProc = null;
            _oldEditProc = IntPtr.Zero;
            if (atom != 0)
            {
                UnregisterClassW(className, hInstance);
            }
            _wndProc = null;
            SetCursorPos(savedCursor.X, savedCursor.Y);
        }
        return PrintResult();
    }

    private static void TestKeyboard(SendInputInjector injector)
    {
        ActivateWindow(_window);
        SetFocus(_edit);
        EditEvents.Clear();
        Pump(60);
        Checks.Add(("keyboard-foreground-before", GetForegroundWindow() == _window && GetFocus() == _edit,
            $"fg={GetForegroundWindow() == _window} focus={GetFocus() == _edit} fgHwnd=0x{GetForegroundWindow().ToInt64():X} win=0x{_window.ToInt64():X}"));

        // 普通字符：p2p（同时验证扫描码 + 虚拟键路径）
        bool ok = true;
        string? err = null;
        foreach (ushort vk in new[] { VkP, Vk2, VkP })
        {
            ushort scan = (ushort)MapVirtualKeyW(vk, 0);
            ok &= injector.TryInject(InputEvent.KeyEvent(true, vk, scan), out err);
            Pump(20);
            ok &= injector.TryInject(InputEvent.KeyEvent(false, vk, scan), out err);
            Pump(20);
        }
        Pump(80);
        string typed = ReadEditText();
        Checks.Add(("keyboard-type-p2p", ok && typed == "p2p", $"text='{typed}' kd={_editKeyDown} ku={_editKeyUp} ch={_editChar} events=[{string.Join(",", EditEvents)}] layout=0x{GetKeyboardLayout(0).ToInt64():X} error={err ?? "none"}"));

        // 修饰键组合：Ctrl 按下期间发送 A，验证目标收到带 Ctrl 状态的 WM_KEYDOWN（标准 EDIT 不实现 Ctrl+A 全选）
        EditEvents.Clear();
        _sawCtrlA = false;
        ushort ctrlScan = (ushort)MapVirtualKeyW(VkControl, 0);
        ushort aScan = (ushort)MapVirtualKeyW(VkA, 0);
        ok &= injector.TryInject(InputEvent.KeyEvent(true, VkControl, ctrlScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(true, VkA, aScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(false, VkA, aScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(false, VkControl, ctrlScan), out err);
        Pump(80);
        Checks.Add(("keyboard-ctrl-combo", ok && _sawCtrlA, $"sawCtrlA={_sawCtrlA} events=[{string.Join(",", EditEvents)}] error={err ?? "none"}"));

        // Shift 修饰键组合：Shift+P 应输入大写 P
        SetWindowTextW(_edit, string.Empty);
        Pump(30);
        ushort shiftScan = (ushort)MapVirtualKeyW(0x10, 0);
        ushort pScan = (ushort)MapVirtualKeyW(VkP, 0);
        ok &= injector.TryInject(InputEvent.KeyEvent(true, 0x10, shiftScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(true, VkP, pScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(false, VkP, pScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(false, 0x10, shiftScan), out err);
        Pump(80);
        string shifted = ReadEditText();
        Checks.Add(("keyboard-shift-modifier", ok && shifted == "P", $"text='{shifted}' error={err ?? "none"}"));

        // 退格：删除 P 后应为空
        ushort backScan = (ushort)MapVirtualKeyW(VkBack, 0);
        ok &= injector.TryInject(InputEvent.KeyEvent(true, VkBack, backScan), out err);
        Pump(15);
        ok &= injector.TryInject(InputEvent.KeyEvent(false, VkBack, backScan), out err);
        Pump(80);
        string afterBackspace = ReadEditText();
        Checks.Add(("keyboard-backspace", ok && afterBackspace.Length == 0, $"text='{afterBackspace}' error={err ?? "none"}"));
    }

    private static void TestMouse(SendInputInjector injector)
    {
        ActivateWindow(_window);
        SetFocus(_window);
        Pump(60);
        _mouseMoves = _leftDowns = _leftUps = _wheelDelta = _dragMoves = 0;

        // 点击：父窗口客户区 (120, 160)
        int clickX = 120;
        int clickY = 160;
        bool ok = TryNormalizeClientPoint(_window, clickX, clickY, out int nx, out int ny, out string? normErr);
        if (!ok)
        {
            Checks.Add(("mouse-coordinate-map", false, normErr ?? "坐标映射失败"));
            return;
        }
        Checks.Add(("mouse-coordinate-map", true, $"client=({clickX},{clickY}) normalized=({nx},{ny})"));

        bool injected = injector.TryInject(InputEvent.MouseMove(nx, ny), out string? err);
        Pump(40);
        GetCursorPos(out Point cursorNow);
        IntPtr underCursor = WindowFromPoint(cursorNow);
        string underClass = ClassOfWindow(underCursor);
        string underTitle = TitleOfWindow(underCursor);
        string topInfo = underClass == "Shell_SystemDim" ? DescribeTopWindows() : string.Empty;
        injected &= injector.TryInject(InputEvent.MouseButtonEvent(MouseButton.Left, true, nx, ny), out err);
        Pump(40);
        injected &= injector.TryInject(InputEvent.MouseButtonEvent(MouseButton.Left, false, nx, ny), out err);
        Pump(80);
        bool clickOk = injected && _leftDowns == 1 && _leftUps == 1 && Math.Abs(_downX - clickX) <= 2 && Math.Abs(_downY - clickY) <= 2;
        Checks.Add(("mouse-click", clickOk, $"downs={_leftDowns} ups={_leftUps} at=({_downX},{_downY}) expected=({clickX},{clickY}) cursor=({cursorNow.X},{cursorNow.Y}) under={underClass}|{underTitle} fg={GetForegroundWindow() == _window} error={err ?? "none"} top=[{topInfo}]"));

        // 拖拽：按下 (120,160) → 移动到 (260,220) → 抬起
        int endX = 260;
        int endY = 220;
        TryNormalizeClientPoint(_window, endX, endY, out int endNx, out int endNy, out _);
        _dragMoves = 0;
        injected = injector.TryInject(InputEvent.MouseButtonEvent(MouseButton.Left, true, nx, ny), out err);
        Pump(40);
        injected &= injector.TryInject(InputEvent.MouseMove((nx + endNx) / 2, (ny + endNy) / 2), out err);
        Pump(30);
        injected &= injector.TryInject(InputEvent.MouseMove(endNx, endNy), out err);
        Pump(30);
        injected &= injector.TryInject(InputEvent.MouseButtonEvent(MouseButton.Left, false, endNx, endNy), out err);
        Pump(80);
        bool dragOk = injected && _leftDowns == 2 && _leftUps == 2 && _dragMoves > 0 &&
                      Math.Abs(_upX - endX) <= 2 && Math.Abs(_upY - endY) <= 2;
        Checks.Add(("mouse-drag", dragOk, $"dragMoves={_dragMoves} up=({_upX},{_upY}) expected=({endX},{endY}) error={err ?? "无"}"));

        // 滚轮：在父窗口上滚动 +120
        SetFocus(_window);
        Pump(40);
        _wheelDelta = 0;
        injected = injector.TryInject(InputEvent.MouseWheelEvent(120, endNx, endNy), out err);
        Pump(100);
        Checks.Add(("mouse-wheel", injected && _wheelDelta == 120, $"wheel={_wheelDelta} error={err ?? "无"}"));
    }

    private static string ReadEditText()
    {
        if (_edit == IntPtr.Zero)
        {
            return string.Empty;
        }
        var sb = new StringBuilder(256);
        int len = GetWindowTextW(_edit, sb, sb.Capacity);
        return len >= 0 ? sb.ToString(0, Math.Min(len, sb.Length)) : string.Empty;
    }

    private static bool TryNormalizeClientPoint(IntPtr hwnd, int clientX, int clientY, out int nx, out int ny, out string? error)
    {
        nx = ny = 0;
        var point = new Point { X = clientX, Y = clientY };
        if (!ClientToScreen(hwnd, ref point))
        {
            error = $"ClientToScreen 失败（Win32 {Marshal.GetLastWin32Error()}）";
            return false;
        }
        int vx = GetSystemMetrics(SmXVirtualScreen);
        int vy = GetSystemMetrics(SmYVirtualScreen);
        int vw = GetSystemMetrics(SmCxVirtualScreen);
        int vh = GetSystemMetrics(SmCyVirtualScreen);
        if (vw <= 1 || vh <= 1)
        {
            error = $"虚拟桌面尺寸非法: {vw}x{vh}";
            return false;
        }
        double fx = (point.X - vx) * 65535.0 / (vw - 1);
        double fy = (point.Y - vy) * 65535.0 / (vh - 1);
        nx = (int)Math.Round(Math.Clamp(fx, 0, 65535));
        ny = (int)Math.Round(Math.Clamp(fy, 0, 65535));
        error = null;
        return true;
    }

    private static void ActivateWindow(IntPtr hwnd)
    {
        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = foreground != IntPtr.Zero ? GetWindowThreadProcessId(foreground, out _) : 0;
        uint currentThread = GetCurrentThreadId();
        bool attached = foregroundThread != 0 && foregroundThread != currentThread &&
                        AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            SetActiveWindow(hwnd);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    private static string DescribeTopWindows()
    {
        var parts = new List<string>();
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h)) return true;
            string cls = ClassOfWindow(h);
            if (cls is "Shell_TrayWnd" or "Progman" or "WorkerW") return true;
            GetWindowThreadProcessId(h, out uint pid);
            string proc = string.Empty;
            try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
            parts.Add($"{cls}|{proc}|{TitleOfWindow(h)}");
            return true;
        }, IntPtr.Zero);
        return string.Join(";", parts.Take(20));
    }

    private static string ClassOfWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(128);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string TitleOfWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(128);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static void Pump(int milliseconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            DrainMessages();
            Thread.Sleep(5);
        }
        DrainMessages();
    }

    private static void DrainMessages()
    {
        while (PeekMessageW(out Msg msg, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private static IntPtr EditProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmKeyDown)
        {
            _editKeyDown++;
            bool ctrlDown = (GetKeyState(VkControl) & 0x8000) != 0;
            if (wParam.ToInt64() == VkA && ctrlDown)
            {
                _sawCtrlA = true;
            }
            if (EditEvents.Count < 30) EditEvents.Add($"KD:{wParam.ToInt64():X}:{((lParam.ToInt64() >> 16) & 0xFF):X}:c{(ctrlDown ? 1 : 0)}");
        }
        else if (msg == WmKeyUp)
        {
            _editKeyUp++;
            if (EditEvents.Count < 30) EditEvents.Add($"KU:{wParam.ToInt64():X}");
        }
        else if (msg == WmChar)
        {
            _editChar++;
            if (EditEvents.Count < 30) EditEvents.Add($"CH:{wParam.ToInt64():X}");
        }
        return CallWindowProcW(_oldEditProc, hWnd, msg, wParam, lParam);
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmMouseMove:
                _mouseMoves++;
                if (_leftDowns > _leftUps)
                {
                    _dragMoves++;
                }
                break;
            case WmLeftButtonDown:
                _leftDowns++;
                _downX = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                _downY = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                break;
            case WmLeftButtonUp:
                _leftUps++;
                _upX = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                _upY = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                break;
            case WmMouseWheel:
                _wheelDelta += unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                break;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static int PrintResult()
    {
        foreach (var (name, ok, detail) in Checks)
        {
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
        }
        bool pass = Checks.Count > 0 && Checks.All(c => c.Ok);
        Console.WriteLine($"INPUT_SELFTEST {(pass ? "PASS" : "FAIL")}");
        return pass ? 0 : 1;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr IconSmall;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string className, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newLong);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CallWindowProcW(IntPtr prevWndFunc, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out Msg msg, IntPtr hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr hwnd, IntPtr hImc);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(IntPtr hwnd, string text);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder text, int maxCount);
}
