using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using P2PRemote.App.Models;

namespace P2PRemote.App.Infrastructure;

/// <summary>主窗口紧凑尺寸基线（DIP）。</summary>
public static class MainWindowMetrics
{
    public const double DefaultWidth = 1024;
    public const double DefaultHeight = 700;
    public const double MinWidth = 900;
    public const double MinHeight = 600;
    public const string LoginTitle = "P2PRemote · 登录";
    public const string ShellTitle = "P2PRemote";
}

/// <summary>显示器工作区（物理像素 + 有效 DPI）。</summary>
public readonly record struct MonitorWorkArea(string DeviceName, int Left, int Top, int Right, int Bottom, uint Dpi)
{
    public double Scale => Dpi > 0 ? Dpi / 96.0 : 1.0;
    public double WidthDip => (Right - Left) / Scale;
    public double HeightDip => (Bottom - Top) / Scale;
}

public readonly record struct PixelBounds(int Left, int Top, int Width, int Height);

/// <summary>窗口位置/尺寸换算（纯函数，便于跨 DPI/多屏与单元测试）。</summary>
public static class WindowPlacementMath
{
    public static PixelBounds Resolve(
        WindowPlacement? saved,
        double defaultWidthDip,
        double defaultHeightDip,
        double minWidthDip,
        double minHeightDip,
        MonitorWorkArea workArea)
    {
        double scale = workArea.Scale;
        double workWidthDip = (workArea.Right - workArea.Left) / scale;
        double workHeightDip = (workArea.Bottom - workArea.Top) / scale;
        double minW = Math.Min(minWidthDip, workWidthDip);
        double minH = Math.Min(minHeightDip, workHeightDip);

        double widthDip;
        double heightDip;
        double leftDip;
        double topDip;
        if (saved is { Saved: true } && saved.Width > 0 && saved.Height > 0)
        {
            widthDip = Clamp(saved.Width, minW, workWidthDip);
            heightDip = Clamp(saved.Height, minH, workHeightDip);
            leftDip = Clamp(saved.Left, 0, Math.Max(0, workWidthDip - widthDip));
            topDip = Clamp(saved.Top, 0, Math.Max(0, workHeightDip - heightDip));
        }
        else
        {
            widthDip = Clamp(defaultWidthDip, minW, workWidthDip);
            heightDip = Clamp(defaultHeightDip, minH, workHeightDip);
            leftDip = Math.Max(0, (workWidthDip - widthDip) / 2);
            topDip = Math.Max(0, (workHeightDip - heightDip) / 2);
        }

        int workPxWidth = workArea.Right - workArea.Left;
        int workPxHeight = workArea.Bottom - workArea.Top;
        int pixelWidth = Math.Min((int)Math.Round(widthDip * scale), workPxWidth);
        int pixelHeight = Math.Min((int)Math.Round(heightDip * scale), workPxHeight);
        int pixelLeft = (int)Math.Round(leftDip * scale);
        int pixelTop = (int)Math.Round(topDip * scale);
        pixelLeft = Math.Clamp(pixelLeft, 0, Math.Max(0, workPxWidth - pixelWidth));
        pixelTop = Math.Clamp(pixelTop, 0, Math.Max(0, workPxHeight - pixelHeight));
        return new PixelBounds(workArea.Left + pixelLeft, workArea.Top + pixelTop, pixelWidth, pixelHeight);
    }

    public static WindowPlacement Capture(MonitorWorkArea workArea, PixelBounds normalBounds, bool maximized)
    {
        double scale = workArea.Scale;
        return new WindowPlacement
        {
            Saved = true,
            Maximized = maximized,
            MonitorDevice = workArea.DeviceName,
            Left = (normalBounds.Left - workArea.Left) / scale,
            Top = (normalBounds.Top - workArea.Top) / scale,
            Width = normalBounds.Width / scale,
            Height = normalBounds.Height / scale,
            SavedDpi = workArea.Dpi,
        };
    }

    public static (double WidthDip, double HeightDip) FitToWorkArea(
        double widthDip,
        double heightDip,
        double minWidthDip,
        double minHeightDip,
        double workWidthDip,
        double workHeightDip)
    {
        double minW = Math.Min(minWidthDip, workWidthDip);
        double minH = Math.Min(minHeightDip, workHeightDip);
        return (Clamp(widthDip, minW, workWidthDip), Clamp(heightDip, minH, workHeightDip));
    }

    private static double Clamp(double value, double min, double max)
    {
        if (max < min)
        {
            max = min;
        }
        return value < min ? min : value > max ? max : value;
    }
}

/// <summary>Win32 显示器/窗口定位，Per-Monitor V2 DPI 感知下全部使用物理像素坐标。</summary>
public static class MainWindowPlacement
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const int MdtEffectiveDpi = 0;

    public static bool ApplyInitial(Window window, WindowPlacement? saved)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        MonitorWorkArea monitor = GetWorkAreaForWindow(hwnd, saved?.MonitorDevice);
        PixelBounds bounds = WindowPlacementMath.Resolve(
            saved,
            MainWindowMetrics.DefaultWidth,
            MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth,
            MainWindowMetrics.MinHeight,
            monitor);
        double scale = monitor.Scale;
        window.MinWidth = Math.Min(MainWindowMetrics.MinWidth, monitor.WidthDip);
        window.MinHeight = Math.Min(MainWindowMetrics.MinHeight, monitor.HeightDip);
        window.Width = bounds.Width / scale;
        window.Height = bounds.Height / scale;
        SetWindowPos(hwnd, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Width, bounds.Height, SwpNoZOrder | SwpNoActivate);
        if (saved is { Saved: true, Maximized: true })
        {
            window.WindowState = WindowState.Maximized;
        }
        return true;
    }

    /// <summary>DPI 变化或工作区变化后，确保窗口不超出当前显示器工作区（不裁切）。</summary>
    public static void FitToCurrentMonitor(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        MonitorWorkArea monitor = GetWorkAreaForWindow(hwnd, null);
        window.MinWidth = Math.Min(MainWindowMetrics.MinWidth, monitor.WidthDip);
        window.MinHeight = Math.Min(MainWindowMetrics.MinHeight, monitor.HeightDip);
        if (window.WindowState != WindowState.Normal)
        {
            return;
        }
        if (!GetWindowRect(hwnd, out NativeRect rect))
        {
            return;
        }
        double scale = monitor.Scale;
        int widthPx = rect.Right - rect.Left;
        int heightPx = rect.Bottom - rect.Top;
        var (widthDip, heightDip) = WindowPlacementMath.FitToWorkArea(
            widthPx / scale,
            heightPx / scale,
            MainWindowMetrics.MinWidth,
            MainWindowMetrics.MinHeight,
            monitor.WidthDip,
            monitor.HeightDip);
        int newWidth = Math.Min((int)Math.Round(widthDip * scale), monitor.Right - monitor.Left);
        int newHeight = Math.Min((int)Math.Round(heightDip * scale), monitor.Bottom - monitor.Top);
        int newLeft = Math.Clamp(rect.Left, monitor.Left, Math.Max(monitor.Left, monitor.Right - newWidth));
        int newTop = Math.Clamp(rect.Top, monitor.Top, Math.Max(monitor.Top, monitor.Bottom - newHeight));
        if (newLeft == rect.Left && newTop == rect.Top && newWidth == widthPx && newHeight == heightPx)
        {
            return;
        }
        window.Width = newWidth / scale;
        window.Height = newHeight / scale;
        SetWindowPos(hwnd, IntPtr.Zero, newLeft, newTop, newWidth, newHeight, SwpNoZOrder | SwpNoActivate);
    }

    public static void Save(Window window, WindowPlacement target, bool maximized)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        MonitorWorkArea monitor = GetWorkAreaForWindow(hwnd, null);
        PixelBounds normal = GetNormalBounds(hwnd);
        WindowPlacement captured = WindowPlacementMath.Capture(monitor, normal, maximized);
        target.Saved = captured.Saved;
        target.Maximized = captured.Maximized;
        target.MonitorDevice = captured.MonitorDevice;
        target.Left = captured.Left;
        target.Top = captured.Top;
        target.Width = captured.Width;
        target.Height = captured.Height;
        target.SavedDpi = captured.SavedDpi;
    }

    private static PixelBounds GetNormalBounds(IntPtr hwnd)
    {
        var placement = new WindowPlacement32 { length = Marshal.SizeOf<WindowPlacement32>() };
        if (GetWindowPlacement(hwnd, ref placement))
        {
            NativeRect rect = placement.rcNormalPosition;
            return new PixelBounds(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
        if (GetWindowRect(hwnd, out NativeRect current))
        {
            return new PixelBounds(current.Left, current.Top, current.Right - current.Left, current.Bottom - current.Top);
        }
        return new PixelBounds(0, 0, (int)MainWindowMetrics.DefaultWidth, (int)MainWindowMetrics.DefaultHeight);
    }

    public static MonitorWorkArea GetWorkAreaForWindow(IntPtr hwnd, string? preferredDevice)
    {
        List<MonitorWorkArea> monitors = EnumerateMonitors();
        if (!string.IsNullOrWhiteSpace(preferredDevice))
        {
            for (int i = 0; i < monitors.Count; i++)
            {
                if (string.Equals(monitors[i].DeviceName, preferredDevice, StringComparison.OrdinalIgnoreCase))
                {
                    return monitors[i];
                }
            }
        }
        if (hwnd != IntPtr.Zero)
        {
            IntPtr monitorHandle = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitorHandle != IntPtr.Zero)
            {
                var info = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };
                if (GetMonitorInfoW(monitorHandle, ref info))
                {
                    uint dpi = GetDpiForMonitor(monitorHandle);
                    return new MonitorWorkArea(info.szDevice, info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom, dpi);
                }
            }
        }
        if (monitors.Count > 0)
        {
            return monitors[0];
        }
        int width = Math.Max(640, GetSystemMetrics(0));
        int height = Math.Max(480, GetSystemMetrics(1));
        return new MonitorWorkArea(string.Empty, 0, 0, width, height, 96);
    }

    private static List<MonitorWorkArea> EnumerateMonitors()
    {
        var monitors = new List<MonitorWorkArea>();
        MonitorEnumProc callback = (IntPtr monitor, IntPtr hdc, ref NativeRect rect, IntPtr data) =>
        {
            var info = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                uint dpi = GetDpiForMonitor(monitor);
                monitors.Add(new MonitorWorkArea(
                    info.szDevice,
                    info.rcWork.Left,
                    info.rcWork.Top,
                    info.rcWork.Right,
                    info.rcWork.Bottom,
                    dpi));
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return monitors;
    }

    private static uint GetDpiForMonitor(IntPtr monitor)
    {
        try
        {
            if (ShcoreGetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                return dpiX;
            }
        }
        catch
        {
        }
        return 96;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement32
    {
        public int length;
        public int flags;
        public int showCmd;
        public NativePoint ptMinPosition;
        public NativePoint ptMaxPosition;
        public NativeRect rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref NativeRect rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("Shcore.dll", EntryPoint = "GetDpiForMonitor")]
    private static extern int ShcoreGetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement32 placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}

/// <summary>进程 DPI 感知校验/兜底（Per-Monitor V2）。</summary>
public static class DpiAwareness
{
    private static readonly IntPtr PerMonitorV2Context = new(-4);

    public static bool IsPerMonitorV2
    {
        get
        {
            try
            {
                IntPtr context = GetThreadDpiAwarenessContext();
                if (context == IntPtr.Zero)
                {
                    return GetAwarenessFromDpiAwarenessContext(context) == 2;
                }
                return AreDpiAwarenessContextsEqual(context, PerMonitorV2Context);
            }
            catch
            {
                return false;
            }
        }
    }

    public static int ThreadAwareness
    {
        get
        {
            try
            {
                return GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
            }
            catch
            {
                return 0;
            }
        }
    }

    public static string Describe()
    {
        try
        {
            return $"awareness={ThreadAwareness} (0=unaware,1=system,2=per-monitor) perMonitorV2={IsPerMonitorV2}";
        }
        catch (Exception ex)
        {
            return "unavailable: " + ex.Message;
        }
    }

    public static void EnsurePerMonitorV2()
    {
        try
        {
            if (IsPerMonitorV2)
            {
                return;
            }
            SetProcessDpiAwarenessContext(PerMonitorV2Context);
        }
        catch
        {
            // 旧版 Windows 无此 API；由 app.manifest 的 dpiAwareness/dpiAware 兜底。
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);

    [DllImport("user32.dll")]
    private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr context);
}
