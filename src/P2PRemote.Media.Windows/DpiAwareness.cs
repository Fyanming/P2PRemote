using System.Runtime.InteropServices;

namespace P2PRemote.Media.Windows;

/// <summary>
/// 进程级 DPI 感知初始化：未声明 Per-Monitor V2 时，在 150% 缩放的桌面上 DXGI 输出坐标/尺寸会被
/// 虚拟化为逻辑像素（例如 2560x1600 报告为 1707x1067），导致采集分辨率错误。
/// </summary>
public static class DpiAwareness
{
    private static int _initialized;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDPIAware();

    /// <summary>尽力将当前进程设为 Per-Monitor V2（失败时退回 System DPI 感知）。须在创建 UI/DXGI 前调用。</summary>
    public static void EnsurePerMonitorAware()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }
        try
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            if (SetProcessDpiAwarenessContext(new nint(-4)))
            {
                return;
            }
        }
        catch
        {
        }
        try
        {
            SetProcessDPIAware();
        }
        catch
        {
        }
    }
}
