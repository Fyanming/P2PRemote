using System.ComponentModel;
using System.Runtime.InteropServices;
using P2PRemote.Session.Display;
using P2PRemote.Video;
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
/// - 屏幕缩放：写 HKCU WindowMetrics AppliedDPI + WM_SETTINGCHANGE 广播（DisplayConfig 无公开 DPI 写入 API，
///   待实机验证；可能需注销生效），原值记入恢复日志，会话结束/RestoreAsync 还原；
/// - 显示器开关：WM_SYSCOMMAND/SC_MONITORPOWER 关闭物理输出（不改变显示拓扑，DXGI 抓屏继续）；
/// - 虚拟屏：经内置 RustDeskIddDriver（MS-PL，微软签名 Release）创建/拔出虚拟显示器——软件设备创建、
///   IOCTL 即插即拔；驱动未装且具备管理员权限时自动安装；会话结束/RestoreAsync 自动移除本会话创建的虚拟屏；
/// - 多屏：EnumDisplayMonitors + DXGI 输出上报列表；关联 DXGI 采集器时支持切换采集目标输出。
/// </summary>
public sealed class WindowsDisplayController : IHostDisplayController
{
    private readonly object _gate = new();
    private readonly string _journalPath;
    private readonly Action<string>? _log;
    private readonly IVideoCapture? _capture;
    private NativeDisplay.DevMode? _originalMode;
    private string? _originalDeviceName;
    private bool _modeApplied;
    private bool _monitorOffApplied;
    private bool _scaleApplied;
    private int _originalScaleDpi;
    private string? _captureSource;
    /// <summary>本会话经 RustDeskIddDriver 创建的虚拟屏（会话结束/还原时自动移除）。</summary>
    private RustDeskIddVirtualDisplay? _iddVirtualDisplay;

    public WindowsDisplayController(string? captureSource = null, string? journalPath = null, Action<string>? log = null, IVideoCapture? capture = null)
    {
        DpiAwareness.EnsurePerMonitorAware();
        _captureSource = captureSource;
        _capture = capture;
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
        // 被控端屏幕缩放（Windows 显示 DPI 档位 100/125/150%…）：
        // DisplayConfig API 无公开 per-monitor DPI 写入接口（DISPLAYCONFIG_SCALING 是显示模式缩放，非 DPI），
        // 按降级方案写 HKCU WindowMetrics AppliedDPI + WM_SETTINGCHANGE 广播；
        // 已运行进程/当前桌面会话可能需注销生效（限制已在 UI/PROTOCOL.md 说明，待实机验证）。
        // 原值记录在内存与恢复日志，会话结束/RestoreAsync 还原（RemoteSessionHostOptions.RestoreScaleOnExit 可配置）。
        lock (_gate)
        {
            if (!DpiScaling.IsValidScalePercent(scalePercent))
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    $"缩放档位无效（支持 {DpiScaling.MinScalePercent}-{DpiScaling.MaxScalePercent}%）",
                    BuildState()));
            }
            int requestedDpi = DpiScaling.PercentToDpi(scalePercent);
            int readback = DpiScaling.ReadPrimaryScalePercent();
            if (readback > 0 && readback == scalePercent && !_scaleApplied)
            {
                // 当前已是目标档位：无需修改，直接回执（回读即实际值）。
                return Task.FromResult(new DisplayOperationResult(true, null, BuildState(scaleSource: DpiScaling.ScaleSourceEffective)));
            }
            if (!DpiScaling.TryApplyScaleDpi(requestedDpi, out int? previousDpi))
            {
                return Task.FromResult(new DisplayOperationResult(
                    false,
                    "写入被控端屏幕缩放失败（HKCU WindowMetrics AppliedDPI 不可写）",
                    BuildState()));
            }
            if (!_scaleApplied)
            {
                _originalScaleDpi = previousDpi ?? DpiScaling.PercentToDpi(readback > 0 ? readback : 100);
                _scaleApplied = true;
            }
            SaveJournalLocked();
            string note = $"已写入缩放 {scalePercent}%（AppliedDPI={requestedDpi}）；Windows 限制：当前会话可能需注销后完全生效";
            int effective = DpiScaling.ReadPrimaryScalePercent();
            DisplayState state = BuildState(scaleSource: DpiScaling.ScaleSourceRegistry);
            if (effective > 0)
            {
                state.ScalePercent = effective;
            }
            return Task.FromResult(new DisplayOperationResult(true, note, state));
        }
    }

    /// <summary>仅恢复临时分辨率（不改缩放）。</summary>
    public Task<DisplayOperationResult> RestoreModeAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(RestoreModeLocked());
        }
    }

    /// <summary>仅还原被控端屏幕缩放。</summary>
    public Task<DisplayOperationResult> RestoreScaleAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(RestoreScaleLocked());
        }
    }

    private DisplayOperationResult RestoreModeLocked()
    {
        if (!_modeApplied || _originalMode is null)
        {
            return new DisplayOperationResult(true, null, BuildState());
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
            return new DisplayOperationResult(
                false,
                $"恢复原分辨率失败: {NativeDisplay.ChangeResultName(code)}",
                BuildState());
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
        return new DisplayOperationResult(
            verified,
            verified ? null : "恢复原分辨率后校验不一致",
            BuildState());
    }

    private DisplayOperationResult RestoreScaleLocked()
    {
        if (!_scaleApplied || _originalScaleDpi <= 0)
        {
            return new DisplayOperationResult(true, null, BuildState());
        }
        if (!DpiScaling.TryApplyScaleDpi(_originalScaleDpi, out _))
        {
            return new DisplayOperationResult(false, "还原被控端屏幕缩放失败（AppliedDPI 不可写）", BuildState());
        }
        _scaleApplied = false;
        _originalScaleDpi = 0;
        UpdateJournalLocked();
        return new DisplayOperationResult(true, null, BuildState());
    }

    public Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            // 本会话创建的虚拟屏一并移除（RustDeskIddDriver 软件设备生命周期绑定本实例）
            if (_iddVirtualDisplay is not null)
            {
                try
                {
                    _iddVirtualDisplay.Dispose();
                }
                catch
                {
                }
                _iddVirtualDisplay = null;
            }
            DisplayOperationResult mode = RestoreModeLocked();
            DisplayOperationResult scale = RestoreScaleLocked();
            bool ok = mode.Ok && scale.Ok;
            return Task.FromResult(new DisplayOperationResult(
                ok,
                ok ? null : string.Join("；", new[] { mode.Error, scale.Error }.Where(e => !string.IsNullOrEmpty(e))),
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
        // 驱动 IOCTL/软件设备创建耗时可达数秒，放线程池执行避免阻塞调用方
        return Task.Run(() => SetVirtualDisplayLocked(enabled), ct);
    }

    private DisplayOperationResult SetVirtualDisplayLocked(bool enabled)
    {
        lock (_gate)
        {
            VirtualDisplaySummary summary = VirtualDisplayDetector.GetSummary();
            if (enabled)
            {
                if (summary.ActiveOutput is not null)
                {
                    return new DisplayOperationResult(true, null, BuildState(summary));
                }
                if (_iddVirtualDisplay is null)
                {
                    try
                    {
                        _iddVirtualDisplay = RustDeskIddVirtualDisplay.Attach();
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"虚拟屏：软件设备创建失败 {ex.Message}");
                        return new DisplayOperationResult(false, $"虚拟屏创建失败：{ex.Message}；{BuildDriverHintLocked()}", BuildState(summary));
                    }
                }
                if (!_iddVirtualDisplay.PlugIn(connectorIndex: 0))
                {
                    string error = _iddVirtualDisplay.LastError ?? "未知错误";
                    _iddVirtualDisplay.Dispose();
                    _iddVirtualDisplay = null;
                    _log?.Invoke($"虚拟屏：PlugIn 失败 {error}");
                    return new DisplayOperationResult(false, $"虚拟显示器插入失败：{error}", BuildState(summary));
                }
                // 等待虚拟输出附着桌面（EnumDisplayDevices/DXGI 就绪）
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(200);
                    VirtualDisplaySummary check = VirtualDisplayDetector.GetSummary();
                    if (check.ActiveOutput is not null)
                    {
                        _log?.Invoke($"虚拟屏：已创建并附着桌面（{check.ActiveOutput}）");
                        return new DisplayOperationResult(true, null, BuildState(check));
                    }
                }
                return new DisplayOperationResult(
                    false,
                    _iddVirtualDisplay.LastError ?? "虚拟显示器已插入但 3 秒内未出现活动虚拟输出",
                    BuildState(summary));
            }

            // 禁用：仅移除本次会话创建的虚拟屏；外部既有虚拟输出不代为移除
            if (_iddVirtualDisplay is not null)
            {
                bool plugOk = _iddVirtualDisplay.PlugOut(connectorIndex: 0);
                string? error = _iddVirtualDisplay.LastError;
                _iddVirtualDisplay.Dispose();
                _iddVirtualDisplay = null;
                for (int i = 0; i < 10; i++)
                {
                    Thread.Sleep(200);
                    if (VirtualDisplayDetector.GetSummary().ActiveOutput is null)
                    {
                        break;
                    }
                }
                _log?.Invoke(plugOk ? "虚拟屏：已拔出" : $"虚拟屏：PlugOut 失败 {error}");
                return new DisplayOperationResult(plugOk, plugOk ? null : error, BuildState());
            }
            if (summary.ActiveOutput is not null)
            {
                return new DisplayOperationResult(
                    false,
                    "当前活动的虚拟显示输出非本次会话创建，不代为移除（避免破坏被控端既有显示）",
                    BuildState(summary));
            }
            return new DisplayOperationResult(true, null, BuildState(summary));
        }
    }

    private string BuildDriverHintLocked()
    {
        if (RustDeskIddVirtualDisplay.IsControlInterfacePresent())
        {
            return "驱动控制接口存在但设备创建失败，请检查被控端设备管理器/事件查看器";
        }
        string? inf = RustDeskIddVirtualDisplay.GetBundledDriverInfPath();
        if (inf is null)
        {
            return "被控端未随程序分发 RustDeskIddDriver（IddDriver/RustDeskIddDriver/RustDeskIddDriver.inf 缺失）";
        }
        if (RustDeskIddVirtualDisplay.IsProcessElevated())
        {
            // 已具备管理员权限：直接安装驱动后由上层重试
            bool installed = RustDeskIddVirtualDisplay.InstallDriver(inf, out bool rebootRequired, out string? installError);
            if (installed)
            {
                _log?.Invoke($"虚拟屏：RustDeskIddDriver 安装成功 rebootRequired={rebootRequired}");
                return "RustDeskIddDriver 已安装，请再次请求虚拟屏";
            }
            return $"RustDeskIddDriver 安装失败：{installError}";
        }
        return $"被控端未安装 RustDeskIddDriver：请以管理员身份运行被控端（将自动安装），或用管理员终端执行 pnputil /add-driver \"{inf}\" /install";
    }

    public Task<IReadOnlyList<DisplayMonitor>> ListMonitorsAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(BuildMonitorList());
        }
    }

    public async Task<DisplayOperationResult> SwitchMonitorAsync(int monitorIndex, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_capture is not DxgiDesktopCapture dxgi)
            {
                string reason = _capture is null
                    ? "显示控制器未关联采集器"
                    : $"当前采集源 {_capture.Name} 非 DXGI Desktop Duplication，不支持按显示器切换采集目标";
                return new DisplayOperationResult(false, reason, BuildState());
            }
            var monitors = BuildMonitorList();
            DisplayMonitor? target = monitors.FirstOrDefault(m => m.Index == monitorIndex);
            if (target is null)
            {
                return new DisplayOperationResult(
                    false,
                    $"未找到显示器 #{monitorIndex}（被控端共上报 {monitors.Count} 块）",
                    BuildState());
            }
            if (!target.Active)
            {
                return new DisplayOperationResult(false, $"显示器 {target.DeviceName} 未连接桌面，无法采集", BuildState());
            }
            if (target.IsCurrentCaptureTarget)
            {
                return new DisplayOperationResult(true, null, BuildState());
            }
        }
        bool ok = await Task.Run(() => _capture is DxgiDesktopCapture dx && dx.SwitchOutput(monitorIndex), ct).ConfigureAwait(false);
        DisplayOperationResult result = ok
            ? new DisplayOperationResult(true, null, BuildState())
            : new DisplayOperationResult(
                false,
                _capture is DxgiDesktopCapture d ? d.SwitchFailure ?? "切换采集输出失败（已回退主显示器）" : "采集器不支持切换",
                BuildState());
        return result;
    }

    /// <summary>枚举被控端显示器：EnumDisplayMonitors（DPI/主屏/设备名）+ DXGI 输出（全局序号与采集目标判定）。</summary>
    private IReadOnlyList<DisplayMonitor> BuildMonitorList()
    {
        var result = new List<DisplayMonitor>();
        int primaryHz = 0;
        try
        {
            if (TryGetCurrentMode(out NativeDisplay.DevMode mode))
            {
                primaryHz = (int)mode.DmDisplayFrequency;
            }
        }
        catch
        {
        }
        try
        {
            var dxgiOutputs = DxgiOutputEnumerator.EnumerateAll();
            var scalesByDevice = DpiScaling.EnumerateMonitorScales()
                .GroupBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().ScalePercent, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < dxgiOutputs.Count; i++)
            {
                var output = dxgiOutputs[i];
                int current = CurrentEffectiveOutputIndex();
                result.Add(new DisplayMonitor
                {
                    Index = i,
                    DeviceName = output.DeviceName,
                    FriendlyName = output.ToString(),
                    IsPrimary = output.IsPrimaryCandidate,
                    Active = output.AttachedToDesktop,
                    IsCurrentCaptureTarget = _capture is DxgiDesktopCapture && current >= 0
                        ? current == i
                        : output.IsPrimaryCandidate,
                    Width = output.Width,
                    Height = output.Height,
                    RefreshHz = output.IsPrimaryCandidate ? primaryHz : 0,
                    ScalePercent = scalesByDevice.TryGetValue(output.DeviceName, out int percent) ? percent : 0,
                });
            }
        }
        catch
        {
        }
        // DXGI 不可用时退化到 Win32 枚举（序号仅为列表顺序，切换采集仍不支持）。
        if (result.Count == 0)
        {
            int index = 0;
            foreach (var scale in DpiScaling.EnumerateMonitorScales())
            {
                result.Add(new DisplayMonitor
                {
                    Index = index,
                    DeviceName = scale.DeviceName,
                    IsPrimary = index == 0,
                    Active = true,
                    ScalePercent = scale.ScalePercent,
                });
                index++;
            }
        }
        return result;
    }

    private int CurrentEffectiveOutputIndex()
    {
        return _capture is DxgiDesktopCapture dx ? dx.CurrentOutputIndex : -1;
    }

    private void SaveJournalLocked()
    {
        if (!_modeApplied && !_monitorOffApplied && !_scaleApplied)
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
            ScaleDpi = _scaleApplied ? Math.Max(0, _originalScaleDpi) : 0,
        });
    }

    private void UpdateJournalLocked()
    {
        if (!_modeApplied && !_monitorOffApplied && !_scaleApplied)
        {
            DisplayRestoreJournal.Delete(_journalPath);
            return;
        }
        SaveJournalLocked();
    }

    private DisplayState BuildState(VirtualDisplaySummary? virtualSummary = null, string? scaleSource = null)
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
            ScaleSource = scaleSource,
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
            if (_iddVirtualDisplay is not null)
            {
                _iddVirtualDisplay.Dispose();
                _iddVirtualDisplay = null;
            }
            if (_modeApplied)
            {
                RestoreModeAsync().GetAwaiter().GetResult();
            }
            if (_scaleApplied)
            {
                RestoreScaleAsync().GetAwaiter().GetResult();
            }
            if (_monitorOffApplied)
            {
                SetMonitorOffAsync(false).GetAwaiter().GetResult();
            }
            if (!_modeApplied && !_monitorOffApplied && !_scaleApplied)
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
