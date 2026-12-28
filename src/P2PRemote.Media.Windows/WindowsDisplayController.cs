using System.ComponentModel;
using System.Runtime.InteropServices;
using P2PRemote.Session.Display;
using Vortice.DXGI;
using P2PRemote.Media.Windows.Desktop;

namespace P2PRemote.Media.Windows;

internal static class NativeDisplay
{
    public const int EnumCurrentSettings = -1;
    public const int EnumRegistrySettings = -2;
    public const uint CdsTest = 0x00000002;
    public const uint CdsFullscreen = 0x00000004;

    public const uint DmBitsPerPel = 0x00040000;
    public const uint DmPelsWidth = 0x00080000;
    public const uint DmPelsHeight = 0x00100000;
    public const uint DmDisplayFrequency = 0x00400000;

    public const int SmCxScreen = 0;
    public const int SmCyScreen = 1;

    public const uint WmSysCommand = 0x0112;
    public const int ScMonitorPower = 0xF170;
    public const int SmtoAbortIfHung = 0x0002;
    public static readonly IntPtr HwndBroadcast = new(0xFFFF);
    public const int MonitorPowerOn = -1;
    public const int MonitorPowerOff = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DmDeviceName;
        public ushort DmSpecVersion;
        public ushort DmDriverVersion;
        public ushort DmSize;
        public ushort DmDriverExtra;
        public uint DmFields;
        public int DmPositionX;
        public int DmPositionY;
        public uint DmDisplayOrientation;
        public uint DmDisplayFixedOutput;
        public short DmColor;
        public short DmDuplex;
        public short DmYResolution;
        public short DmTtOption;
        public short DmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DmFormName;
        public ushort DmLogPixels;
        public uint DmBitsPerPel;
        public uint DmPelsWidth;
        public uint DmPelsHeight;
        public uint DmDisplayFlags;
        public uint DmDisplayFrequency;
        public uint DmIcmMethod;
        public uint DmIcmIntent;
        public uint DmMediaType;
        public uint DmDitherType;
        public uint DmReserved1;
        public uint DmReserved2;
        public uint DmPanningWidth;
        public uint DmPanningHeight;

        public static DevMode Create()
        {
            return new DevMode
            {
                DmDeviceName = string.Empty,
                DmFormName = string.Empty,
                DmSize = (ushort)Marshal.SizeOf<DevMode>(),
            };
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool EnumDisplaySettingsExW(string? deviceName, int modeNum, ref DevMode devMode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int ChangeDisplaySettingsExW(string? deviceName, ref DevMode devMode, IntPtr hwnd, uint flags, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern int GetDeviceCaps(IntPtr hdc, int index);

    public static string ChangeResultName(int code) => code switch
    {
        0 => "DISP_CHANGE_SUCCESSFUL",
        1 => "DISP_CHANGE_RESTART",
        -1 => "DISP_CHANGE_FAILED",
        -2 => "DISP_CHANGE_BADMODE",
        -3 => "DISP_CHANGE_NOTUPDATED",
        -4 => "DISP_CHANGE_BADFLAGS",
        -5 => "DISP_CHANGE_BADPARAM",
        -6 => "DISP_CHANGE_BADDUALVIEW",
        _ => $"UNKNOWN({code})",
    };
}

public sealed record DisplayModeCandidate(int Width, int Height, int RefreshHz);

/// <summary>
/// Windows 被控端显示控制：
/// - 分辨率：EnumDisplaySettingsEx 枚举，ChangeDisplaySettingsEx(CDS_FULLSCREEN) 临时应用（不写注册表），
///   保存原模式并在会话结束/恢复请求时重新应用原模式，不改永久显示设置；
/// - 显示器开关：WM_SYSCOMMAND/SC_MONITORPOWER 关闭物理输出（不改变显示拓扑，DXGI 抓屏继续）；
/// - 虚拟屏：检测现有 IddCx/虚拟显示适配器输出（不伪造创建/安装驱动）；
/// - 缩放：设计规范确定缩放仅影响控制端本机显示比例，被控端不修改系统 DPI。
/// </summary>
public sealed class WindowsDisplayController : IHostDisplayController
{
    private readonly object _gate = new();
    private readonly string _journalPath;
    private readonly Action<string>? _log;
    private NativeDisplay.DevMode? _originalMode;
    private string? _originalDeviceName;
    private bool _modeApplied;
    private bool _monitorOffApplied;
    private string? _captureSource;

    public WindowsDisplayController(string? captureSource = null, string? journalPath = null, Action<string>? log = null)
    {
        DpiAwareness.EnsurePerMonitorAware();
        _captureSource = captureSource;
        _journalPath = string.IsNullOrWhiteSpace(journalPath) ? DisplayRestoreJournal.DefaultPath : journalPath;
        _log = log;
        // 助手重启/上次异常退出遗留的临时显示/关屏状态先恢复，再进入正常抓屏。
        try
        {
            DisplayRestoreJournal.TryRecover(_journalPath, _log);
        }
        catch
        {
        }
    }

    public string? CaptureSource
    {
        get => _captureSource;
        set => _captureSource = value;
    }

    public Task<DisplayState> GetStateAsync(CancellationToken ct = default) => Task.FromResult(BuildState());

    public Task<DisplayOperationResult> SetModeAsync(int width, int height, int? refreshHz, CancellationToken ct = default)
    {
        if (width <= 0 || height <= 0)
        {
            return Task.FromResult(new DisplayOperationResult(false, "分辨率参数无效", BuildState()));
        }
        lock (_gate)
        {
            if (!TryGetCurrentMode(out NativeDisplay.DevMode current))
            {
                return Task.FromResult(new DisplayOperationResult(false, "无法读取当前显示模式", BuildState()));
            }
            // 枚举支持模式用 null 设备名（可列出 44 个模式）；应用/恢复用 DXGI 活动主输出设备名（如 \\.\DISPLAY4）。
            string? deviceName = GetPrimaryDeviceName()
                                 ?? (current.DmDeviceName.StartsWith("\\\\.\\", StringComparison.Ordinal) ? current.DmDeviceName : null);
            List<DisplayModeCandidate> modes = EnumerateModes(null);
            DisplayModeCandidate? target = SelectMode(modes, width, height, refreshHz);
            if (target is null)
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"当前显示器不支持 {width}x{height}{(refreshHz is int hz ? "@" + hz + "Hz" : "")}（可用模式数 {modes.Count}）",
                    BuildState()));
            }

            NativeDisplay.DevMode mode = current;
            mode.DmFields = NativeDisplay.DmPelsWidth | NativeDisplay.DmPelsHeight | NativeDisplay.DmDisplayFrequency;
            mode.DmPelsWidth = (uint)target.Width;
            mode.DmPelsHeight = (uint)target.Height;
            mode.DmDisplayFrequency = (uint)target.RefreshHz;

            int testCode = NativeDisplay.ChangeDisplaySettingsExW(
                deviceName,
                ref mode,
                IntPtr.Zero,
                NativeDisplay.CdsFullscreen | NativeDisplay.CdsTest,
                IntPtr.Zero);
            if (testCode != 0)
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"临时模式测试失败: {NativeDisplay.ChangeResultName(testCode)} ({target.Width}x{target.Height}@{target.RefreshHz})",
                    BuildState()));
            }

            if (!_modeApplied)
            {
                _originalMode = current;
                _originalDeviceName = deviceName;
            }
            int applyCode = NativeDisplay.ChangeDisplaySettingsExW(
                deviceName,
                ref mode,
                IntPtr.Zero,
                NativeDisplay.CdsFullscreen,
                IntPtr.Zero);
            if (applyCode != 0)
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"临时模式应用失败: {NativeDisplay.ChangeResultName(applyCode)}",
                    BuildState()));
            }
            _modeApplied = true;
            SaveJournalLocked();
            bool verified = TryGetCurrentMode(out NativeDisplay.DevMode after) &&
                            after.DmPelsWidth == target.Width && after.DmPelsHeight == target.Height;
            if (!verified)
            {
                // 兼容部分驱动：尝试按设备名读取当前模式作为校验。
                verified = TryGetCurrentMode(deviceName, out after) &&
                           after.DmPelsWidth == target.Width && after.DmPelsHeight == target.Height;
            }
            if (!verified)
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"模式应用后校验不一致（当前 {after.DmPelsWidth}x{after.DmPelsHeight}）",
                    BuildState()));
            }
            return Task.FromResult(new DisplayOperationResult(true, null, BuildState()));
        }
    }

    public Task<DisplayOperationResult> SetScaleAsync(int scalePercent, CancellationToken ct = default)
    {
        // 设计规范（DESIGN_SPEC / design-system.html）：缩放仅影响控制端本机显示比例，立即生效；
        // 被控端不修改系统 DPI（避免永久/用户级显示设置变更）。此处明确回执未在被控端应用，不伪造成功。
        DisplayState state = BuildState();
        return Task.FromResult(new DisplayOperationResult(
            false,
            $"缩放由控制端本机应用（当前被控端系统缩放 {state.ScalePercent}%）；按设计规范不修改被控端 DPI",
            state));
    }

    public Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_modeApplied || _originalMode is null)
            {
                return Task.FromResult(new DisplayOperationResult(true, null, BuildState()));
            }
            NativeDisplay.DevMode original = _originalMode.Value;
            string? deviceName = _originalDeviceName;
            int code = NativeDisplay.ChangeDisplaySettingsExW(
                deviceName,
                ref original,
                IntPtr.Zero,
                NativeDisplay.CdsFullscreen,
                IntPtr.Zero);
            if (code != 0)
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"恢复原分辨率失败: {NativeDisplay.ChangeResultName(code)}",
                    BuildState()));
            }
            bool verified = TryGetCurrentMode(out NativeDisplay.DevMode current) &&
                            current.DmPelsWidth == original.DmPelsWidth &&
                            current.DmPelsHeight == original.DmPelsHeight;
            if (verified)
            {
                _modeApplied = false;
                _originalMode = null;
                UpdateJournalLocked();
            }
            return Task.FromResult(new DisplayOperationResult(
                verified,
                verified ? null : "恢复原分辨率后校验不一致",
                BuildState()));
        }
    }

    public Task<DisplayOperationResult> SetMonitorOffAsync(bool off, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IntPtr lParam = new(off ? NativeDisplay.MonitorPowerOff : NativeDisplay.MonitorPowerOn);
            IntPtr sendResult = NativeDisplay.SendMessageTimeoutW(
                NativeDisplay.HwndBroadcast,
                NativeDisplay.WmSysCommand,
                new IntPtr(NativeDisplay.ScMonitorPower),
                lParam,
                NativeDisplay.SmtoAbortIfHung,
                2000,
                out _);
            if (sendResult == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"SC_MONITORPOWER 发送失败（Win32 错误 {err}）",
                    BuildState()));
            }
            _monitorOffApplied = off;
            UpdateJournalLocked();
            return Task.FromResult(new DisplayOperationResult(true, null, BuildState()));
        }
    }

    public Task<DisplayOperationResult> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default)
    {
        lock (_gate)
        {
            VirtualDisplaySummary summary = VirtualDisplayDetector.GetSummary();
            DisplayState state = BuildState(summary);
            if (enabled)
            {
                if (summary.ActiveOutput is not null)
                {
                    return Task.FromResult(new DisplayOperationResult(true, null, state));
                }
                string error = summary.Supported
                    ? $"检测到虚拟显示适配器（{summary.AdapterNames}）但当前无活动输出；创建/启用新虚拟屏需要 IddCx 驱动控制接口（未实现，明确阻塞点，不伪称已创建）"
                    : "未检测到 IddCx/虚拟显示适配器；虚拟屏需要签名 IddCx 驱动与管理员安装（当前环境为明确阻塞点，不伪称已创建）";
                return Task.FromResult(new DisplayOperationResult(false, error, state));
            }
            if (summary.ActiveOutput is not null)
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    "当前存在活动的虚拟显示输出；禁用会移除被控端可用显示并中断采集，未执行（需 IddCx 驱动控制接口）",
                    state));
            }
            return Task.FromResult(new DisplayOperationResult(true, null, state));
        }
    }

    private void SaveJournalLocked()
    {
        if (!_modeApplied && !_monitorOffApplied)
        {
            UpdateJournalLocked();
            return;
        }
        int width = 0, height = 0, hz = 0;
        string? deviceName = _originalDeviceName;
        if (_originalMode is NativeDisplay.DevMode original)
        {
            width = (int)original.DmPelsWidth;
            height = (int)original.DmPelsHeight;
            hz = (int)original.DmDisplayFrequency;
        }
        else if (TryGetCurrentMode(out NativeDisplay.DevMode current))
        {
            width = (int)current.DmPelsWidth;
            height = (int)current.DmPelsHeight;
            hz = (int)current.DmDisplayFrequency;
            deviceName ??= current.DmDeviceName;
        }
        if (width <= 0 || height <= 0)
        {
            return;
        }
        DisplayRestoreJournal.Save(_journalPath, new DisplayRestoreRecord
        {
            Width = width,
            Height = height,
            RefreshHz = hz,
            DeviceName = deviceName,
            MonitorOff = _monitorOffApplied,
        });
    }

    private void UpdateJournalLocked()
    {
        if (!_modeApplied && !_monitorOffApplied)
        {
            DisplayRestoreJournal.Delete(_journalPath);
            return;
        }
        SaveJournalLocked();
    }

    private DisplayState BuildState(VirtualDisplaySummary? virtualSummary = null)
    {
        virtualSummary ??= VirtualDisplayDetector.GetSummary();
        var state = new DisplayState
        {
            MonitorOff = _monitorOffApplied,
            ModeTemporary = _modeApplied,
            VirtualDisplayActive = virtualSummary.ActiveOutput is not null,
            VirtualDisplaySupported = virtualSummary.Supported,
            VirtualDisplayReason = virtualSummary.Reason,
            VirtualDisplayName = virtualSummary.ActiveOutput?.ToString() ?? virtualSummary.AdapterNames,
            ScalePercent = GetSystemScalePercent(),
            CaptureSource = _captureSource,
        };
        if (TryGetCurrentMode(out NativeDisplay.DevMode mode))
        {
            state.Width = (int)mode.DmPelsWidth;
            state.Height = (int)mode.DmPelsHeight;
            state.RefreshHz = (int)mode.DmDisplayFrequency;
            string? primaryDeviceName = null;
            try
            {
                primaryDeviceName = DxgiOutputEnumerator.EnumerateAll()
                    .FirstOrDefault(o => o.IsPrimaryCandidate)?.DeviceName;
            }
            catch
            {
            }
            state.DisplayName = string.IsNullOrEmpty(primaryDeviceName) ? mode.DmDeviceName : primaryDeviceName;
        }
        return state;
    }

    /// <summary>列出当前主显示器支持的模式（32bpp）。</summary>
    public static IReadOnlyList<DisplayModeCandidate> GetSupportedModes()
    {
        return EnumerateModes(null);
    }

    private static int GetSystemScalePercent()
    {
        IntPtr hdc = NativeDisplay.GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return 100;
        }
        try
        {
            int dpi = NativeDisplay.GetDeviceCaps(hdc, 88); // LOGPIXELSX
            return dpi > 0 ? (int)Math.Round(dpi / 96.0 * 100.0) : 100;
        }
        finally
        {
            NativeDisplay.ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    private static string? GetPrimaryDeviceName()
    {
        try
        {
            var outputs = DxgiOutputEnumerator.EnumerateAll();
            var primary = outputs.FirstOrDefault(o => o.IsPrimaryCandidate) ?? outputs.FirstOrDefault(o => o.AttachedToDesktop);
            return primary?.DeviceName;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetCurrentMode(out NativeDisplay.DevMode mode) => TryGetCurrentMode(null, out mode);

    private static bool TryGetCurrentMode(string? deviceName, out NativeDisplay.DevMode mode)
    {
        mode = NativeDisplay.DevMode.Create();
        bool ok = string.IsNullOrEmpty(deviceName)
            ? NativeDisplay.EnumDisplaySettingsExW(null, NativeDisplay.EnumCurrentSettings, ref mode, 0)
            : NativeDisplay.EnumDisplaySettingsExW(deviceName, NativeDisplay.EnumCurrentSettings, ref mode, 0);
        if (!ok)
        {
            mode = NativeDisplay.DevMode.Create();
            ok = NativeDisplay.EnumDisplaySettingsExW(null, NativeDisplay.EnumCurrentSettings, ref mode, 0);
        }
        return ok && mode.DmPelsWidth > 0 && mode.DmPelsHeight > 0;
    }

    private static List<DisplayModeCandidate> EnumerateModes(string? deviceName)
    {
        var list = new List<DisplayModeCandidate>();
        var seen = new HashSet<(int, int, int)>();
        for (int i = 0; i < 4096; i++)
        {
            NativeDisplay.DevMode mode = NativeDisplay.DevMode.Create();
            if (!NativeDisplay.EnumDisplaySettingsExW(deviceName, i, ref mode, 0))
            {
                break;
            }
            if (mode.DmPelsWidth == 0 || mode.DmPelsHeight == 0 || mode.DmBitsPerPel < 32)
            {
                continue;
            }
            var candidate = new DisplayModeCandidate((int)mode.DmPelsWidth, (int)mode.DmPelsHeight, (int)mode.DmDisplayFrequency);
            if (seen.Add((candidate.Width, candidate.Height, candidate.RefreshHz)))
            {
                list.Add(candidate);
            }
        }
        return list;
    }

    private static DisplayModeCandidate? SelectMode(List<DisplayModeCandidate> modes, int width, int height, int? refreshHz)
    {
        var matching = modes.Where(m => m.Width == width && m.Height == height).ToList();
        if (matching.Count == 0)
        {
            return null;
        }
        int desiredHz = refreshHz ?? 60;
        return matching.OrderBy(m => Math.Abs(m.RefreshHz - desiredHz)).ThenByDescending(m => m.RefreshHz).First();
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_modeApplied)
            {
                RestoreAsync().GetAwaiter().GetResult();
            }
            if (_monitorOffApplied)
            {
                SetMonitorOffAsync(false).GetAwaiter().GetResult();
            }
            if (!_modeApplied && !_monitorOffApplied)
            {
                DisplayRestoreJournal.Delete(_journalPath);
            }
        }
        catch
        {
        }
        return ValueTask.CompletedTask;
    }
}
