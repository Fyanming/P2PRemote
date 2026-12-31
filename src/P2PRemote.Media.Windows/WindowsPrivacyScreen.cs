using System.Runtime.InteropServices;
using P2PRemote.Session.Audio;

namespace P2PRemote.Media.Windows;

/// <summary>
/// Windows 隐私屏 hook 点（尽力而为策略；完整隐私屏需 IddCx 虚拟屏驱动支持，规划中）：
/// - lock（默认）：LockWorkStation 锁定工作站 → 远端抓屏切换到锁屏/登录界面，视频会话出现 desktop_state=switching；
/// - monitor_off：SC_MONITORPOWER 关闭显示器 → 抓屏保持，但被控端任意本地输入会重新点亮。
/// 解锁无法远程自动完成（Windows 安全边界）；会话结束仅对 monitor_off 尽力重新点亮并如实提示。
/// </summary>
public sealed class WindowsPrivacyScreen : IHostPrivacyScreen
{
    private const int HwndBroadcast = 0xFFFF;
    private const int WmSyscommand = 0x0112;
    private const int ScMonitorpower = 0xF170;
    private const int MonitorPowerOff = 2;
    private const int MonitorPowerOn = -1;

    private readonly object _gate = new();
    private string _lastMode = "none";

    public WindowsPrivacyScreen()
    {
    }

    public string LastMode => _lastMode;

    public Task<PrivacyScreenResult> ApplyAsync(bool enable, string? mode, CancellationToken ct)
    {
        string effectiveMode = string.IsNullOrWhiteSpace(mode) ? "lock" : mode.Trim().ToLowerInvariant();
        if (effectiveMode != "lock" && effectiveMode != "monitor_off")
        {
            effectiveMode = "lock";
        }
        try
        {
            if (enable)
            {
                if (effectiveMode == "lock")
                {
                    if (!LockWorkStation())
                    {
                        return Task.FromResult(new PrivacyScreenResult(
                            false, effectiveMode, null, $"锁定工作站失败 (err={Marshal.GetLastWin32Error()})"));
                    }
                    lock (_gate)
                    {
                        _lastMode = "lock";
                    }
                    return Task.FromResult(new PrivacyScreenResult(
                        true, effectiveMode,
                        "已锁定被控端工作站（尽力而为）：远端画面将切换到锁屏/登录界面；解锁需被控端本机操作，控制端无法远程解锁。",
                        null));
                }
                // monitor_off：抓屏保持，本地输入会重新点亮
                bool ok = SendMonitorPower(MonitorPowerOff);
                lock (_gate)
                {
                    _lastMode = ok ? "monitor_off" : "none";
                }
                return Task.FromResult(new PrivacyScreenResult(
                    ok, effectiveMode,
                    ok ? "已关闭被控端显示器（尽力而为）：远端画面可能变黑但抓屏仍在进行；被控端任意本地输入会重新点亮显示器。" : null,
                    ok ? null : $"关闭显示器失败 (err={Marshal.GetLastWin32Error()})"));
            }

            // 关闭隐私屏
            bool litOn = false;
            if (effectiveMode == "monitor_off" || _lastMode == "monitor_off")
            {
                litOn = SendMonitorPower(MonitorPowerOn);
            }
            lock (_gate)
            {
                _lastMode = "none";
            }
            return Task.FromResult(new PrivacyScreenResult(
                true, effectiveMode,
                effectiveMode == "lock" ? "锁定工作站无法远程自动解锁（Windows 安全边界），需被控端本机登录。" : null,
                litOn || effectiveMode == "lock" ? null : "重新点亮显示器请求已广播（可能需要本地输入确认）"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new PrivacyScreenResult(false, effectiveMode, null, $"隐私屏操作失败: {ex.Message}"));
        }
    }

    private static bool SendMonitorPower(int state)
    {
        return SendMessageTimeoutW(
            (IntPtr)HwndBroadcast, WmSyscommand, (IntPtr)ScMonitorpower, (IntPtr)state,
            SmtoAbortifhung, 500, out _) != IntPtr.Zero;
    }

    private const uint SmtoAbortifhung = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, uint flags, int timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
