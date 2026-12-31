using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace P2PRemote.Media.Windows;

internal static class NativeDpi
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoExW
    {
        public int CbSize;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clipRect, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoExW info);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    public const int MdtEffectiveDpi = 0;
}

/// <summary>
/// 被控端屏幕 DPI 缩放（Windows 显示缩放档位 100/125/150%…）读写：
/// - Windows DisplayConfig API 无公开的 per-monitor DPI 写入接口（DISPLAYCONFIG_SCALING 描述显示模式缩放而非 DPI 缩放），
///   因此写入路径降级为用户配置注册表（WindowMetrics AppliedDPI）+ WM_SETTINGCHANGE 广播；
///   回读路径用 shcore GetDpiForMonitor(MDT_EFFECTIVE_DPI) 逐显示器读取实际生效值。
/// - 已知限制（待实机验证）：WM_SETTINGCHANGE 后已运行进程与当前桌面会话不一定即时生效，可能需注销/重新登录；
///   控制端 UI 与 PROTOCOL.md 均明确此限制，回读值与请求值不一致时如实展示，不伪造成功。
/// </summary>
public static class DpiScaling
{
    public const int MinScalePercent = 100;
    public const int MaxScalePercent = 300;
    public const string ScaleSourceRegistry = "registry_applieddpi";
    public const string ScaleSourceEffective = "effective_dpi";

    private static readonly NativeDpi.MonitorEnumProc s_enumProc = OnMonitorEnum;

    private sealed record MonitorScaleEntry(IntPtr Handle, string DeviceName, int ScalePercent, bool IsPrimary);

    private static List<MonitorScaleEntry>? s_scan;
    private static bool s_primarySeen;

    public sealed record MonitorScale(IntPtr Handle, string DeviceName, int ScalePercent);

    /// <summary>枚举当前每显示器的实际生效 DPI 缩放百分比（回读口径）。</summary>
    public static IReadOnlyList<MonitorScale> EnumerateMonitorScales()
    {
        var monitors = new List<MonitorScale>();
        try
        {
            List<MonitorScaleEntry> scan = new();
            s_scan = scan;
            s_primarySeen = false;
            NativeDpi.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, s_enumProc, IntPtr.Zero);
            foreach (MonitorScaleEntry entry in scan)
            {
                monitors.Add(new MonitorScale(entry.Handle, entry.DeviceName, entry.ScalePercent));
            }
        }
        catch
        {
        }
        finally
        {
            s_scan = null;
        }
        return monitors;
    }

    private static bool OnMonitorEnum(IntPtr hMonitor, IntPtr hdc, ref NativeDpi.Rect rect, IntPtr data)
    {
        try
        {
            var info = new NativeDpi.MonitorInfoExW
            {
                CbSize = Marshal.SizeOf<NativeDpi.MonitorInfoExW>(),
            };
            if (!NativeDpi.GetMonitorInfoW(hMonitor, ref info))
            {
                return true;
            }
            int percent = 100;
            if (NativeDpi.GetDpiForMonitor(hMonitor, NativeDpi.MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                percent = DpiToPercent((int)dpiX);
            }
            bool primary = (info.Flags & 1) != 0 || (!s_primarySeen && rect.Left == 0 && rect.Top == 0);
            if (primary)
            {
                s_primarySeen = true;
            }
            s_scan?.Add(new MonitorScaleEntry(hMonitor, info.DeviceName, percent, primary));
        }
        catch
        {
        }
        return true;
    }

    /// <summary>读取主显示器当前生效缩放百分比；失败返回 0。</summary>
    public static int ReadPrimaryScalePercent()
    {
        try
        {
            var monitors = EnumerateMonitorScales();
            MonitorScale? primary = monitors.FirstOrDefault();
            return primary?.ScalePercent ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    public static int PercentToDpi(int percent) => (int)Math.Round(percent * 96.0 / 100.0);

    public static int DpiToPercent(int dpi) => (int)Math.Round(dpi / 96.0 * 100.0);

    public static bool IsValidScalePercent(int percent) => percent is >= MinScalePercent and <= MaxScalePercent;

    /// <summary>写 HKCU\Control Panel\Desktop\WindowMetrics\AppliedDPI（保持原值类型）。</summary>
    public static bool TryWriteAppliedDpi(int dpi, out int? previousDpi)
    {
        previousDpi = null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\WindowMetrics", writable: true);
            if (key is null)
            {
                return false;
            }
            object? existing = key.GetValue("AppliedDPI");
            if (existing is not null)
            {
                previousDpi = existing switch
                {
                    int i => i,
                    long l => (int)l,
                    string s when int.TryParse(s, out int parsed) => parsed,
                    _ => null,
                };
            }
            key.SetValue("AppliedDPI", dpi, existing is int ? RegistryValueKind.DWord : RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public const int WmSettingChange = 0x01A2;

    /// <summary>广播 WM_SETTINGCHANGE（lParam="Registry"），提示系统重读显示/输入设置。</summary>
    public static bool TryBroadcastSettingsChange()
    {
        try
        {
            IntPtr result = NativeDpi.SendMessageTimeoutW(
                NativeDisplay.HwndBroadcast,
                WmSettingChange,
                IntPtr.Zero,
                "Registry",
                NativeDisplay.SmtoAbortIfHung,
                2000,
                out _);
            return result != IntPtr.Zero || Marshal.GetLastWin32Error() == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>应用指定 DPI（写入 AppliedDPI + 广播）；写注册表成功即视为已应用（广播为尽力而为，限制见类型注释）。</summary>
    public static bool TryApplyScaleDpi(int dpi, out int? previousDpi)
    {
        if (!TryWriteAppliedDpi(dpi, out previousDpi))
        {
            return false;
        }
        TryBroadcastSettingsChange();
        return true;
    }
}
