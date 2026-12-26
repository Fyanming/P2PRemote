using System.Runtime.InteropServices;

namespace P2PRemote.Media.Windows;

/// <summary>最小 Win32 预览窗口（固定大小、非缩放），用于回环自测时呈现 D3D11 渲染结果。</summary>
public sealed class Win32Window : IDisposable
{
    private const uint WsCaption = 0x00C00000;
    private const uint WsSysMenu = 0x00080000;
    private const uint WsMinimizeBox = 0x00020000;
    private const uint WsVisible = 0x10000000;
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint PmRemove = 0x0001;
    private const int SwShow = 5;
    private const string WindowClassName = "P2PRemoteRenderWindow";

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    private static readonly WndProcDelegate StaticWndProc = WndProc;
    private static bool _classRegistered;

    private IntPtr _hwnd;
    private bool _quitReceived;
    private int _disposed;

    public Win32Window(string title, int clientWidth, int clientHeight)
    {
        EnsureClassRegistered();

        uint style = WsCaption | WsSysMenu | WsMinimizeBox;
        var rect = new RECT { Left = 0, Top = 0, Right = clientWidth, Bottom = clientHeight };
        AdjustWindowRectEx(ref rect, style, false, 0);

        _hwnd = CreateWindowExW(
            0,
            WindowClassName,
            title,
            style,
            unchecked((int)0x80000000), // CW_USEDEFAULT
            unchecked((int)0x80000000),
            rect.Right - rect.Left,
            rect.Bottom - rect.Top,
            IntPtr.Zero,
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"CreateWindowEx 失败: {Marshal.GetLastWin32Error()}");
        }

        ShowWindow(_hwnd, SwShow);
        UpdateWindow(_hwnd);
    }

    public IntPtr Handle => _hwnd;

    public bool IsClosed => _quitReceived;

    private static void EnsureClassRegistered()
    {
        if (_classRegistered)
        {
            return;
        }
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = GetModuleHandleW(null),
            hIcon = IntPtr.Zero,
            hCursor = LoadCursorW(IntPtr.Zero, (IntPtr)32512), // IDC_ARROW
            hbrBackground = (IntPtr)(16 + 1), // COLOR_WINDOW + 1
            lpszMenuName = null,
            lpszClassName = WindowClassName,
            hIconSm = IntPtr.Zero,
        };
        ushort atom = RegisterClassExW(ref wc);
        if (atom == 0 && Marshal.GetLastWin32Error() != 1410) // ERROR_CLASS_ALREADY_EXISTS
        {
            throw new InvalidOperationException($"RegisterClassEx 失败: {Marshal.GetLastWin32Error()}");
        }
        _classRegistered = true;
    }

    private static nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WmDestroy)
        {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>处理当前线程消息队列中的所有消息，返回 false 表示窗口已关闭。</summary>
    public bool ProcessPendingMessages()
    {
        while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, PmRemove))
        {
            if (msg.message == 0x0012) // WM_QUIT
            {
                _quitReceived = true;
                return false;
            }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        return !_quitReceived;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectEx(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);
}
