using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using P2PRemote.App.Autostart;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using P2PRemote.Session;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Lan;
using P2PRemote.Update;

namespace P2PRemote.App.ViewModels;

public sealed class ShortcutItem : ObservableObject
{
    public required string Action { get; init; }

    private ObservableCollection<string> _keys = new();
    public ObservableCollection<string> Keys
    {
        get => _keys;
        set { if (SetProperty(ref _keys, value)) { OnPropertyChanged(nameof(KeysText)); } }
    }

    public string KeysText => string.Join(" + ", Keys);
}

public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly IAutostartService _autostart;
    private AutostartStatus _autoStartStatus = new();
    private bool _autoStartBusy;
    private bool _autoStartRefreshing;
    private bool _autoStartLastWasUninstall;
    private DateTime? _autoStartLastChecked;
    private string _autoStartError = string.Empty;
    private string _autoStartResultMessage = string.Empty;
    private string _autoStartResultKind = "None";
    private readonly UpdateCoordinator? _update;
    private readonly HostViewModel? _host;
    private string _skippedUpdateVersion = string.Empty;
    private int _selectedTabIndex;
    private int _resolutionIndex;
    private int _scaleIndex;
    private int _fps;
    private int _qualityIndex;
    private bool _hardwareAcceleration;
    private bool _isApplying;
    private bool _isExportingDiagnostics;
    private bool _isLanBusy;
    private string _lanFirewallText = "防火墙规则：检测中…";
    private LanNetworkProfileKind _lanProfile = LanNetworkProfile.Detect();

    private static readonly (int Width, int Height, string Name, string Detail)[] Resolutions =
    {
        (2560, 1600, "自适应", "跟随被控端 · 16:10"),
        (1920, 1080, "1920 × 1080", "全高清 · 16:9"),
        (2560, 1600, "2560 × 1600", "2K+ · 16:10"),
        (3840, 2160, "3840 × 2160", "4K UHD · 16:9"),
    };

    private static readonly string[] ScaleNames = { "适应窗口", "100%", "125%", "150%", "200%" };
    private static readonly double[] ScaleFactors = { 1.0, 1.0, 1.22, 1.44, 1.66 };
    private static readonly string[] QualityNames = { "自动", "流畅", "高清", "真彩" };

    public SettingsViewModel(AuthService auth, SettingsService settings, ToastService toast,
        IAutostartService? autostart = null, UpdateCoordinator? updateCoordinator = null, HostViewModel? host = null)
    {
        _auth = auth;
        _settings = settings;
        _toast = toast;
        _autostart = autostart ?? new AutostartUacBrokerClient(P2PRemote.Session.Host.HostConfigStore.DefaultPath());
        _host = host;
        _update = updateCoordinator;
        if (_update is not null)
        {
            _update.StateChanged += OnUpdateStateChanged;
        }

        var s = settings.Current;
        _resolutionIndex = Math.Clamp(s.ResolutionIndex, 0, 3);
        _scaleIndex = Math.Clamp(s.ScaleIndex, 0, 4);
        _fps = s.Fps is 30 or 60 or 120 ? s.Fps : 60;
        _qualityIndex = Math.Clamp(s.QualityIndex, 0, 3);
        _hardwareAcceleration = s.HardwareAcceleration;
        if (_resolutionIndex == 3 && _fps == 120)
        {
            _fps = 60;
        }

        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => !IsApplying);
        ResetCommand = new RelayCommand(ResetRecommended);
        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is int i)
            {
                SelectedTabIndex = i;
            }
            else if (p is string text && int.TryParse(text, out int parsed))
            {
                SelectedTabIndex = parsed;
            }
        });
        EditShortcutCommand = new RelayCommand(p => StartShortcutRecording(p as string));
        CheckUpdateCommand = new AsyncRelayCommand(CheckUpdateAsync, () => !IsUpdateBusy);
        InstallUpdateCommand = new AsyncRelayCommand(InstallUpdateAsync, () => _update is not null && HasAvailableUpdate && !IsUpdateBusy && !IsUpdateSkipped);
        RetryUpdateCommand = new AsyncRelayCommand(RetryUpdateAsync, () => _update is not null && !IsUpdateBusy);
        SkipUpdateCommand = new RelayCommand(SkipUpdate, () => CanSkipUpdate);
        ToggleAutoStartCommand = new AsyncRelayCommand(ToggleAutoStartAsync, () => AutoStartCommandCanExecute);
        RefreshAutoStartCommand = new AsyncRelayCommand(RefreshAutoStartAsync, () => !AutoStartBusy);
        OpenLogsCommand = new RelayCommand(OpenLogs);
        ExportDiagnosticsCommand = new AsyncRelayCommand(ExportDiagnosticsAsync, () => !IsExportingDiagnostics);
        EnableLanOneClickCommand = new AsyncRelayCommand(EnableLanOneClickAsync, () => !IsLanBusy);
        RefreshLanCommand = new AsyncRelayCommand(RefreshLanAsync);
        OpenNetworkSettingsCommand = new RelayCommand(OpenNetworkSettings);
        BindEmailCommand = new RelayCommand(OpenBindEmail);
        BindPhoneCommand = new RelayCommand(OpenBindPhone);
        _ = LoadBoundContactsAsync();
        FeedbackCommand = new AsyncRelayCommand(FeedbackAsync, () => !IsExportingDiagnostics);
        HelpCommand = new RelayCommand(() => _toast.Show("设置说明：修改后点击「应用设置」保存；分辨率在远控会话内即时应用到被控端并回执（临时模式、会话结束自动恢复）", ToastKind.Info));

        _settings.Changed += (_, _) => NotifyHostSettingsChanged();
        if (_host is not null)
        {
            _host.LanStateChanged += OnHostLanStateChanged;
        }

        _ = RefreshAutoStartAsync();
        _ = RefreshLanFirewallAsync();
        _hotkeys = new GlobalHotkeyManager();
        ApplyShortcutBindings();
        Shortcuts = new ObservableCollection<ShortcutItem>(
            AppSettings.DefaultShortcutKeys().Keys
                .Concat(settings.Current.ShortcutKeys.Keys.Where(k => !AppSettings.DefaultShortcutKeys().ContainsKey(k)))
                .Distinct()
                .Select(action =>
                {
                    settings.Current.ShortcutKeys.TryGetValue(action, out string? gesture);
                    return new ShortcutItem
                    {
                        Action = action,
                        Keys = new ObservableCollection<string>(
                            P2PRemote.App.Models.ShortcutGesture.Parse(gesture).Serialize()
                                .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
                    };
                })
                .ToList());
    }

    private readonly GlobalHotkeyManager? _hotkeys;

    public AsyncRelayCommand ApplyCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand SelectTabCommand { get; }
    public RelayCommand EditShortcutCommand { get; }
    public AsyncRelayCommand CheckUpdateCommand { get; }
    public AsyncRelayCommand ToggleAutoStartCommand { get; }
    public AsyncRelayCommand RefreshAutoStartCommand { get; }
    public AsyncRelayCommand InstallUpdateCommand { get; }
    public AsyncRelayCommand RetryUpdateCommand { get; }
    public RelayCommand SkipUpdateCommand { get; }
    public RelayCommand OpenLogsCommand { get; }
    public AsyncRelayCommand ExportDiagnosticsCommand { get; }
    public AsyncRelayCommand EnableLanOneClickCommand { get; }
    public AsyncRelayCommand RefreshLanCommand { get; }
    public RelayCommand OpenNetworkSettingsCommand { get; }
    public AsyncRelayCommand FeedbackCommand { get; }
    public RelayCommand HelpCommand { get; }
    public ObservableCollection<ShortcutItem> Shortcuts { get; }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value) && value == 1 && !AutoStartBusy)
            {
                _ = RefreshAutoStartAsync();
            }
        }
    }

    // ===== 显示与画质 =====
    public int ResolutionIndex
    {
        get => _resolutionIndex;
        set
        {
            if (SetProperty(ref _resolutionIndex, value))
            {
                if (value == 3 && _fps == 120)
                {
                    _fps = 60;
                    OnPropertyChanged(nameof(Fps));
                    _toast.Show("4K 分辨率下最高支持 60 fps，已自动切换为 60 fps", ToastKind.Warning);
                }
                NotifyPreviewChanged();
            }
        }
    }

    public int ScaleIndex
    {
        get => _scaleIndex;
        set
        {
            if (SetProperty(ref _scaleIndex, value))
            {
                NotifyPreviewChanged();
            }
        }
    }

    public int Fps
    {
        get => _fps;
        set
        {
            int normalized = value;
            if (normalized == 120 && ResolutionIndex == 3)
            {
                normalized = 60;
            }
            if (SetProperty(ref _fps, normalized))
            {
                NotifyPreviewChanged();
            }
        }
    }

    public int QualityIndex
    {
        get => _qualityIndex;
        set
        {
            if (SetProperty(ref _qualityIndex, value))
            {
                NotifyPreviewChanged();
            }
        }
    }

    public bool HardwareAcceleration
    {
        get => _hardwareAcceleration;
        set
        {
            if (SetProperty(ref _hardwareAcceleration, value))
            {
                NotifyPreviewChanged();
            }
        }
    }

    public bool Is4K => ResolutionIndex == 3;
    public bool Is120Enabled => !Is4K;
    public bool ShowFpsWarning => Is4K;

    private void NotifyLanChanged()
    {
        OnPropertyChanged(nameof(LanModeIndex));
        OnPropertyChanged(nameof(LanAdmissionPolicyIndex));
        OnPropertyChanged(nameof(LanProfileText));
        OnPropertyChanged(nameof(LanDisabledByPublic));
        OnPropertyChanged(nameof(LanWarningText));
        OnPropertyChanged(nameof(LanEnableButtonText));
        OnPropertyChanged(nameof(LanFirewallText));
        OnPropertyChanged(nameof(LanConflictText));
        OnPropertyChanged(nameof(ConnectionPolicyText));
    }

    private void OnHostLanStateChanged()
    {
        RefreshLanState(force: false);
    }

    private void RefreshLanState(bool force)
    {
        LanNetworkProfileKind profile = LanNetworkProfile.Detect(force);
        bool changed = profile != _lanProfile;
        _lanProfile = profile;
        if (changed || force)
        {
            NotifyLanChanged();
        }
    }

    private LanEffectiveState CurrentLanState() =>
        LanNetworkProfile.Resolve(_settings.Current.LanMode,
            LanAdmissionPolicyNames.Parse(_settings.Current.LanAdmissionPolicy), _lanProfile);

    /// <summary>被控端页修改共享设置（同步写入 settings.json）后，刷新设置页绑定值。</summary>
    private void NotifyHostSettingsChanged()
    {
        OnPropertyChanged(nameof(ConfirmBeforeControl));
        OnPropertyChanged(nameof(FileTransferEnabled));
        OnPropertyChanged(nameof(ClipboardSyncEnabled));
        OnPropertyChanged(nameof(ClipboardHostPolicy));
        OnPropertyChanged(nameof(ClipboardAllowSensitiveContent));
        OnPropertyChanged(nameof(PortMappingAllowNonLoopback));
        OnPropertyChanged(nameof(PortMappingAllowedHosts));
        NotifyLanChanged();
    }

    // ===== 开机自启（SCM 服务真实状态回读，不乐观更新；只读 UI 适配属性不改变业务逻辑） =====
    private static readonly Brush AutoResultErrorBrush = FreezeBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
    private static readonly Brush AutoResultWarningBrush = FreezeBrush(Color.FromRgb(0x9A, 0x6B, 0x00));
    private static readonly Brush AutoResultSuccessBrush = FreezeBrush(Color.FromRgb(0x12, 0x9B, 0x22));

    private static Brush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public AutostartState AutoStartState => _autoStartStatus.State;
    public bool AutoStartEnabled => _autoStartStatus.State == AutostartState.On;
    public string AutoStartStatusText => _autoStartStatus.StatusText;
    public string AutoStartStatusTitle
    {
        get
        {
            if (AutoStartBusy)
            {
                if (IsAutoStartRefreshing)
                {
                    return "正在读取服务状态…";
                }
                return IsAutoStartUninstalling ? "正在停止并移除开机自启服务" : "正在安装开机自启服务";
            }
            string detail = _autoStartStatus.DetailText ?? string.Empty;
            return _autoStartStatus.State switch
            {
                AutostartState.On => detail.Contains("等待用户登录/无可用桌面", StringComparison.Ordinal)
                    ? "已启用 · 服务运行中（等待用户登录/无可用桌面）"
                    : "已启用 · 服务运行中",
                AutostartState.NeedsAttention => detail.Contains("待命", StringComparison.Ordinal)
                    || detail.Contains("STANDBY", StringComparison.OrdinalIgnoreCase)
                        ? "服务待命 · 需要关注"
                        : "服务需要关注",
                AutostartState.Misconfigured => "服务配置异常",
                AutostartState.Starting => "服务已安装，正在启动",
                AutostartState.Off => "未启用",
                AutostartState.LegacyTaskPresent => "检测到旧版登录自启任务",
                _ => "状态未知",
            };
        }
    }
    public string AutoStartDetailText => _autoStartStatus.DetailText;
    public string AutoStartActionText => AutoStartBusy ? "处理中…" : AutoStartState == AutostartState.Unknown ? "状态未知" : _autoStartStatus.PrimaryActionText;
    public string AutoStartAskHint => "若被控端准入策略为 Ask，无人登录/锁屏时无法弹出本机确认，将无法无人值守远控；如需无人值守请使用 Allow 策略。";
    public bool IsAutoStartRefreshing => _autoStartRefreshing;
    public bool IsAutoStartInstalling => _autoStartBusy && !_autoStartRefreshing && !_autoStartLastWasUninstall;
    public bool IsAutoStartUninstalling => _autoStartBusy && !_autoStartRefreshing && _autoStartLastWasUninstall;
    public string AutoStartBusyText => IsAutoStartRefreshing ? "正在读取服务状态…" : IsAutoStartUninstalling ? "正在关闭…" : "等待管理员授权…";
    public string AutoStartPanelNote => _autoStartBusy
        ? (IsAutoStartRefreshing ? "正在读取服务状态…" : "状态将在服务真实回读后更新；不以本地配置项作为开关依据。")
        : string.Empty;
    public bool AutoStartHasError => !string.IsNullOrEmpty(_autoStartResultMessage);
    public string AutoStartErrorText => _autoStartResultMessage;
    public string AutoStartResultKind => _autoStartResultKind;
    public Brush AutoStartResultBrush => _autoStartResultKind switch
    {
        "Warning" => AutoResultWarningBrush,
        "Success" => AutoResultSuccessBrush,
        _ => AutoResultErrorBrush,
    };
    public string AutoStartLastCheckedText => _autoStartLastChecked is DateTime checkedAt
        ? $"状态来源：Windows 服务管理器（SCM）+ 服务控制管道 · 最近校验 {checkedAt:HH:mm:ss}"
        : "状态来源：Windows 服务管理器（SCM）+ 服务控制管道";
    public bool IsAutoStartWaitingForLogin => _autoStartStatus.State == AutostartState.On
        && (_autoStartStatus.DetailText ?? string.Empty).Contains("等待用户登录/无可用桌面", StringComparison.Ordinal);

    public bool AutoStartBusy
    {
        get => _autoStartBusy;
        private set
        {
            if (SetProperty(ref _autoStartBusy, value))
            {
                NotifyAutoStartDerived();
            }
        }
    }
    public bool AutoStartCanToggle => !AutoStartBusy && AutoStartState is AutostartState.Off
        or AutostartState.LegacyTaskPresent or AutostartState.On;
    public bool AutoStartCommandCanExecute => !AutoStartBusy && AutoStartState != AutostartState.Unknown;

    private void NotifyAutoStartDerived()
    {
        OnPropertyChanged(nameof(AutoStartState));
        OnPropertyChanged(nameof(AutoStartEnabled));
        OnPropertyChanged(nameof(AutoStartStatusText));
        OnPropertyChanged(nameof(AutoStartStatusTitle));
        OnPropertyChanged(nameof(AutoStartDetailText));
        OnPropertyChanged(nameof(AutoStartActionText));
        OnPropertyChanged(nameof(AutoStartCanToggle));
        OnPropertyChanged(nameof(AutoStartCommandCanExecute));
        OnPropertyChanged(nameof(IsAutoStartRefreshing));
        OnPropertyChanged(nameof(IsAutoStartInstalling));
        OnPropertyChanged(nameof(IsAutoStartUninstalling));
        OnPropertyChanged(nameof(AutoStartBusyText));
        OnPropertyChanged(nameof(AutoStartPanelNote));
        OnPropertyChanged(nameof(AutoStartHasError));
        OnPropertyChanged(nameof(AutoStartErrorText));
        OnPropertyChanged(nameof(AutoStartResultKind));
        OnPropertyChanged(nameof(AutoStartResultBrush));
        OnPropertyChanged(nameof(AutoStartLastCheckedText));
        OnPropertyChanged(nameof(IsAutoStartWaitingForLogin));
        ToggleAutoStartCommand.RaiseCanExecuteChanged();
        RefreshAutoStartCommand.RaiseCanExecuteChanged();
    }

    private void ClearAutoStartResult()
    {
        if (string.IsNullOrEmpty(_autoStartResultMessage) && _autoStartResultKind == "None")
        {
            return;
        }
        _autoStartResultMessage = string.Empty;
        _autoStartResultKind = "None";
        NotifyAutoStartDerived();
    }

    private void SetAutoStartResult(string message, string kind)
    {
        _autoStartResultMessage = message;
        _autoStartResultKind = kind;
        if (kind == "Error")
        {
            _autoStartError = message;
        }
        NotifyAutoStartDerived();
    }

    private async Task<AutostartStatus> ReadAutoStartStatusAsync()
    {
        AutostartStatus status = await _autostart.ReadAsync().ConfigureAwait(true);
        _autoStartLastChecked = DateTime.Now;
        return status;
    }

    public async Task RefreshAutoStartAsync()
    {
        if (AutoStartBusy)
        {
            return;
        }
        ClearAutoStartResult();
        _autoStartRefreshing = true;
        AutoStartBusy = true;
        NotifyAutoStartDerived();
        try
        {
            AutostartStatus status = await ReadAutoStartStatusAsync().ConfigureAwait(true);
            ApplyAutoStartStatus(status);
        }
        catch (Exception ex)
        {
            _autoStartError = ex.Message;
            ApplyAutoStartStatus(new AutostartStatus
            {
                State = AutostartState.Unknown,
                StatusText = "状态未知",
                DetailText = $"读取开机自启状态失败：{ex.Message}",
            });
        }
        finally
        {
            _autoStartRefreshing = false;
            AutoStartBusy = false;
            NotifyAutoStartDerived();
        }
    }

    private async Task ToggleAutoStartAsync()
    {
        if (AutoStartBusy)
        {
            return;
        }
        bool shouldUninstall = _autoStartStatus.State is AutostartState.On or AutostartState.NeedsAttention
            or AutostartState.Misconfigured or AutostartState.Starting;
        _autoStartLastWasUninstall = shouldUninstall;
        _autoStartError = string.Empty;
        ClearAutoStartResult();
        AutoStartBusy = true;
        // 立即撤销 ToggleButton 的本地乐观勾选，等待真实回读刷新。
        OnPropertyChanged(nameof(AutoStartEnabled));
        try
        {
            AutostartOperationResult result = shouldUninstall
                ? await _autostart.UninstallAsync().ConfigureAwait(true)
                : await _autostart.InstallAsync().ConfigureAwait(true);
            if (result.Cancelled)
            {
                AutostartStatus afterCancel = await ReadAutoStartStatusAsync().ConfigureAwait(true);
                ApplyAutoStartStatus(afterCancel);
                string message = shouldUninstall ? "已取消 UAC，服务仍处于启用状态" : "已取消 UAC，开机自启未启用";
                SetAutoStartResult(message, "Warning");
                _toast.Show(message, ToastKind.Warning, 3200);
                return;
            }
            if (!result.Ok)
            {
                _autoStartError = result.Error ?? "提权操作失败";
                AutostartStatus afterFail = await ReadAutoStartStatusAsync().ConfigureAwait(true);
                ApplyAutoStartStatus(afterFail);
                string error = result.Error ?? "提权操作失败";
                SetAutoStartResult($"操作失败：{error}", "Error");
                _toast.Show($"操作失败：{error}", ToastKind.Error, 4200);
                return;
            }
            AutostartStatus readback = await ReadAutoStartStatusAsync().ConfigureAwait(true);
            ApplyAutoStartStatus(readback);
            if (_host is not null)
            {
                try
                {
                    await _host.RefreshAutostartModeAsync().ConfigureAwait(true);
                    readback = await ReadAutoStartStatusAsync().ConfigureAwait(true);
                    ApplyAutoStartStatus(readback);
                }
                catch
                {
                }
            }
            if (shouldUninstall)
            {
                if (readback.State == AutostartState.Off)
                {
                    _toast.Show("已关闭开机自启（服务已停止并删除）", ToastKind.Success, 3200);
                }
                else
                {
                    string message = $"关闭未完成：{readback.StatusText}";
                    SetAutoStartResult(message, "Warning");
                    _toast.Show(message, ToastKind.Warning, 4000);
                }
            }
            else if (readback.State == AutostartState.On)
            {
                _toast.Show("开机自启已启用（LocalSystem 服务，无登录也可在线）", ToastKind.Success, 3200);
            }
            else
            {
                string message = $"服务已安装但当前状态：{readback.StatusText}";
                SetAutoStartResult(message, "Warning");
                _toast.Show(message, ToastKind.Warning, 4000);
            }
        }
        catch (Exception ex)
        {
            _autoStartError = ex.Message;
            try
            {
                AutostartStatus readback = await ReadAutoStartStatusAsync().ConfigureAwait(true);
                ApplyAutoStartStatus(readback);
            }
            catch
            {
            }
            SetAutoStartResult($"操作失败：{ex.Message}", "Error");
            _toast.Show($"开机自启操作异常：{ex.Message}", ToastKind.Error, 4200);
        }
        finally
        {
            AutoStartBusy = false;
            NotifyAutoStartDerived();
        }
    }

    private void ApplyAutoStartStatus(AutostartStatus status)
    {
        _autoStartStatus = status;
        NotifyAutoStartDerived();
    }

    public void NotifyActivated()
    {
        if (SelectedTabIndex == 1 && !AutoStartBusy)
        {
            _ = RefreshAutoStartAsync();
        }
    }

    public string CurrentDeviceText
    {
        get
        {
            string code = DeviceModel.FormatDeviceCode(_auth.Session?.DeviceId ?? string.Empty);
            return string.IsNullOrEmpty(code) ? "本机" : $"本机 · {code}";
        }
    }

    public double PreviewAspectRatio => Resolutions[ResolutionIndex].Width / (double)Resolutions[ResolutionIndex].Height;
    public double PreviewImageWidth => 226;
    public double PreviewImageHeight => 226 / PreviewAspectRatio;
    public double PreviewScale => ScaleFactors[ScaleIndex];
    public string PreviewResolutionChip => ResolutionIndex == 0 ? "2560×1600" : $"{Resolutions[ResolutionIndex].Width}×{Resolutions[ResolutionIndex].Height}";
    public string PreviewZoomChip => ScaleIndex == 0 ? "适应" : ScaleNames[ScaleIndex];
    public string PreviewResolutionText => $"{Resolutions[ResolutionIndex].Width} × {Resolutions[ResolutionIndex].Height} · {Resolutions[ResolutionIndex].Name}";
    public string PreviewZoomText => ScaleNames[ScaleIndex];
    public string PreviewFpsText => $"{Fps} fps";
    public string PreviewQualityText => QualityIndex switch
    {
        0 => "自动 · 按带宽调节",
        1 => "流畅 · 低码率",
        2 => "高清 · H.264 高码率",
        _ => "真彩 · 4:4:4 采样",
    };
    public string PreviewCodecText => Is4K ? "HEVC / H.264" : "H.264";
    public string PreviewEncoderText => HardwareAcceleration ? "硬编优先 · Media Foundation" : "软件编解码 · Media Foundation";
    public string PreviewBitrateText
    {
        get
        {
            double mbps = ResolutionIndex switch { 3 => 24.0, 2 => 12.4, 1 => 8.2, _ => 9.6 };
            if (Fps == 30)
            {
                mbps *= 0.55;
            }
            else if (Fps == 120)
            {
                mbps *= 1.7;
            }
            mbps *= QualityIndex switch { 0 => 0.85, 1 => 0.55, 2 => 1.0, _ => 1.45 };
            return $"约 {mbps:F1} Mbps";
        }
    }

    public bool IsApplying
    {
        get => _isApplying;
        private set
        {
            if (SetProperty(ref _isApplying, value))
            {
                ApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsExportingDiagnostics
    {
        get => _isExportingDiagnostics;
        private set
        {
            if (SetProperty(ref _isExportingDiagnostics, value))
            {
                ExportDiagnosticsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // ===== 远控与安全开关（立即保存本机偏好） =====
    public bool AutoConnectSameAccount
    {
        get => _settings.Current.AutoConnectSameAccount;
        set { if (_settings.Current.AutoConnectSameAccount != value) { _settings.Current.AutoConnectSameAccount = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool AllowCrossAccount
    {
        get => _settings.Current.AllowCrossAccount;
        set { if (_settings.Current.AllowCrossAccount != value) { _settings.Current.AllowCrossAccount = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool ConfirmBeforeControl
    {
        get => _settings.Current.ConfirmBeforeControl;
        set { if (_settings.Current.ConfirmBeforeControl != value) { _settings.Current.ConfirmBeforeControl = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool KeepCaptureOnMonitorOff
    {
        get => _settings.Current.KeepCaptureOnMonitorOff;
        set { if (_settings.Current.KeepCaptureOnMonitorOff != value) { _settings.Current.KeepCaptureOnMonitorOff = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool VirtualDisplayEnabled
    {
        get => _settings.Current.VirtualDisplayEnabled;
        set { if (_settings.Current.VirtualDisplayEnabled != value) { _settings.Current.VirtualDisplayEnabled = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool ShowDesktopWallpaperOnCards
    {
        get => _settings.Current.ShowDesktopWallpaperOnCards;
        set { if (_settings.Current.ShowDesktopWallpaperOnCards != value) { _settings.Current.ShowDesktopWallpaperOnCards = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool FileTransferEnabled
    {
        get => _settings.Current.FileTransferEnabled;
        set { if (_settings.Current.FileTransferEnabled != value) { _settings.Current.FileTransferEnabled = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool ClipboardSyncEnabled
    {
        get => _settings.Current.ClipboardSyncEnabled;
        set { if (_settings.Current.ClipboardSyncEnabled != value) { _settings.Current.ClipboardSyncEnabled = value; _settings.Save(); OnPropertyChanged(); } }
    }

    /// <summary>0 自动（同账号允许/跨账号询问）/ 1 始终允许 / 2 始终询问 / 3 关闭。</summary>
    public int ClipboardHostPolicy
    {
        get => Math.Clamp(_settings.Current.ClipboardHostPolicy, 0, 3);
        set
        {
            int normalized = Math.Clamp(value, 0, 3);
            if (_settings.Current.ClipboardHostPolicy != normalized)
            {
                _settings.Current.ClipboardHostPolicy = normalized;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool ClipboardAllowSensitiveContent
    {
        get => _settings.Current.ClipboardAllowSensitiveContent;
        set
        {
            if (_settings.Current.ClipboardAllowSensitiveContent != value)
            {
                _settings.Current.ClipboardAllowSensitiveContent = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool PortMappingAllowNonLoopback
    {
        get => _settings.Current.PortMappingAllowNonLoopback;
        set
        {
            if (_settings.Current.PortMappingAllowNonLoopback != value)
            {
                _settings.Current.PortMappingAllowNonLoopback = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public string PortMappingAllowedHosts
    {
        get => _settings.Current.PortMappingAllowedHosts;
        set
        {
            string normalized = value ?? string.Empty;
            if (_settings.Current.PortMappingAllowedHosts != normalized)
            {
                _settings.Current.PortMappingAllowedHosts = normalized;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool AutoLockOnDisconnect
    {
        get => _settings.Current.AutoLockOnDisconnect;
        set { if (_settings.Current.AutoLockOnDisconnect != value) { _settings.Current.AutoLockOnDisconnect = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool ShowNetworkStatus
    {
        get => _settings.Current.ShowNetworkStatus;
        set { if (_settings.Current.ShowNetworkStatus != value) { _settings.Current.ShowNetworkStatus = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool HideFloatingOrbOnFullscreen
    {
        get => _settings.Current.HideFloatingOrbOnFullscreen;
        set { if (_settings.Current.HideFloatingOrbOnFullscreen != value) { _settings.Current.HideFloatingOrbOnFullscreen = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public bool RelayEnabled
    {
        get => _settings.Current.RelayEnabled;
        set { if (_settings.Current.RelayEnabled != value) { _settings.Current.RelayEnabled = value; _settings.Save(); OnPropertyChanged(); } }
    }

    public string RelayEnabledDesc => RelayEnabled
        ? "已开启：直连失败时回退中继（带宽受限，可能卡顿）"
        : "已关闭：中继服务器带宽受限，建议直连；直连失败将提示错误";

    // ===== 网络信息（来自 ServerEndpoints） =====
    public string AuthEndpointText => $"{ServerEndpoints.Default.AuthHost}:{ServerEndpoints.Default.AuthPort}（HTTP JSON）";
    public string PunchEndpointText => $"{ServerEndpoints.Default.PunchHost}:{ServerEndpoints.Default.PunchPort}（UDP 打洞协调）";
    public string RelayEndpointText => $"{ServerEndpoints.Default.RelayHost}:{ServerEndpoints.Default.RelayPort}（中继，默认关闭）";
    public string ConnectionPolicyText => "LAN Direct（UDP 47820）> WAN Direct；中继默认关闭（可在下方开关打开回退）";

    // ===== LAN 直连（专用网络默认开、公用网络默认关） =====
    public int LanModeIndex
    {
        get => _settings.Current.LanMode switch { "on" => 1, "off" => 2, _ => 0 };
        set
        {
            string mode = value switch { 1 => "on", 2 => "off", _ => "auto" };
            if (_settings.Current.LanMode == mode)
            {
                return;
            }
            _settings.Current.LanMode = mode;
            _settings.Save();
            OnPropertyChanged();
            NotifyLanChanged();
        }
    }

    public int LanAdmissionPolicyIndex
    {
        get => _settings.Current.LanAdmissionPolicy switch
        {
            "off" => 0,
            "same_account_only" => 1,
            _ => 2,
        };
        set
        {
            string policy = value switch { 0 => "off", 1 => "same_account_only", _ => "same_account_and_device_code" };
            if (_settings.Current.LanAdmissionPolicy == policy)
            {
                return;
            }
            _settings.Current.LanAdmissionPolicy = policy;
            _settings.Save();
            OnPropertyChanged();
            NotifyLanChanged();
        }
    }

    public string LanProfileText
    {
        get
        {
            LanEffectiveState state = CurrentLanState();
            string profileName = _lanProfile switch
            {
                LanNetworkProfileKind.Private => "专用网络",
                LanNetworkProfileKind.Public => "公用网络",
                _ => "未知网络",
            };
            return $"当前网络位置：{profileName} · {state.StatusText}";
        }
    }

    /// <summary>Public+auto 不再静默关闭：显性提示并提供一键启用。</summary>
    public bool LanDisabledByPublic => CurrentLanState().DisabledByPublicNetwork;

    public string LanWarningText => CurrentLanState().DisabledByPublicNetwork
        ? "LAN 直连已关闭（网络位置=公用）。公用网络下自动模式会关闭局域网直连：可点击「一键启用 LAN 直连」由管理员放行 UDP 47820（仅本地子网），或在 Windows 设置中将当前网络改为专用网络；修改后无需重启，LAN 端点会自动重建。"
        : string.Empty;

    public bool IsLanBusy
    {
        get => _isLanBusy;
        private set
        {
            if (SetProperty(ref _isLanBusy, value))
            {
                EnableLanOneClickCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(LanEnableButtonText));
            }
        }
    }

    public string LanEnableButtonText => IsLanBusy ? "正在请求管理员权限…" : "一键启用 LAN 直连";
    public string LanFirewallText => _lanFirewallText;
    public string LanConflictText => !string.IsNullOrEmpty(_host?.LanConflictHint)
        ? _host!.LanConflictHint
        : (LanNetworkProfile.FindSameSubnetConflicts() is { Count: > 0 } c ? "检测到同网段多网卡：" + string.Join("；", c) : string.Empty);

    public string LanHintText => "单 UDP socket UDP 47820 独占绑定 + 按活动接口发送子网定向广播/组播（239.255.42.99）；发现 800ms、LAN 应答/准入 5s、ARQ 握手 5s、Ask 确认 10s、首帧 15s、缓存 10 分钟。公用网络防火墙规则仅限本地子网（见 scripts/windows/install-lan-firewall.ps1）。";

    private async Task RefreshLanFirewallAsync()
    {
        try
        {
            LanFirewallStatus status = await LanFirewallService.DetectAsync().ConfigureAwait(true);
            _lanFirewallText = status.Summary;
            OnPropertyChanged(nameof(LanFirewallText));
        }
        catch (Exception ex)
        {
            _lanFirewallText = "防火墙规则：检测失败（" + ex.Message + "）";
            OnPropertyChanged(nameof(LanFirewallText));
        }
    }

    private async Task RefreshLanAsync()
    {
        RefreshLanState(force: true);
        await RefreshLanFirewallAsync();
    }

    private async Task EnableLanOneClickAsync()
    {
        if (IsLanBusy)
        {
            return;
        }
        LanEffectiveState state = CurrentLanState();
        string profileName = LanNetworkProfile.ProfileDisplayName(_lanProfile);
        string scope = _lanProfile == LanNetworkProfileKind.Public ? "（公用网络仅允许本地子网 LocalSubnet）" : string.Empty;
        MessageBoxResult confirm = MessageBox.Show(
            Application.Current?.MainWindow,
            $"将为当前网络（{profileName}网络）添加 UDP 47820 入站防火墙规则{scope}，并开启 LAN 直连。\n\n此操作会弹出管理员权限（UAC）确认；是否继续？",
            "启用 LAN 直连",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }
        IsLanBusy = true;
        try
        {
            LanFirewallInstallResult result = await LanFirewallService.InstallForCurrentProfileAsync(Environment.ProcessPath).ConfigureAwait(true);
            if (result.Cancelled)
            {
                _toast.Show("已取消管理员授权，未修改防火墙规则", ToastKind.Warning, 4000);
                return;
            }
            if (!result.Ok)
            {
                _toast.Show(result.Summary, ToastKind.Warning, 6000);
                await RefreshLanFirewallAsync();
                return;
            }
            if (_settings.Current.LanMode != "on")
            {
                _settings.Current.LanMode = "on";
                _settings.Save();
            }
            RefreshLanState(force: true);
            NotifyLanChanged();
            await RefreshLanFirewallAsync();
            string profileNote = _lanProfile == LanNetworkProfileKind.Public ? "公用网络规则仅限本地子网" : "当前网络已放行 UDP 47820";
            _toast.Show($"LAN 直连已启用：{profileNote}，无需重启，端点已自动重建", ToastKind.Success, 6000);
        }
        catch (Exception ex)
        {
            _toast.Show($"启用 LAN 直连失败：{ex.Message}", ToastKind.Warning, 5000);
        }
        finally
        {
            IsLanBusy = false;
        }
    }

    private void OpenNetworkSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast.Show($"无法打开 Windows 网络设置：{ex.Message}", ToastKind.Warning);
        }
    }
    public string AccountText => string.IsNullOrEmpty(_auth.Session?.Username) ? "-" : _auth.Session!.Username;

    private string? _boundEmail;
    private string? _boundPhone;
    /// <summary>当前账号绑定的邮箱（异步加载，未绑定为 null）。</summary>
    public string BoundEmailText => _boundEmail ?? "未绑定";
    /// <summary>当前账号绑定的手机号（异步加载，未绑定为 null）。</summary>
    public string BoundPhoneText => _boundPhone ?? "未绑定";

    public RelayCommand BindEmailCommand { get; }
    public RelayCommand BindPhoneCommand { get; }

    private void OpenBindContact(string kind)
    {
        string? token = _auth.Session?.Token;
        if (string.IsNullOrEmpty(token))
        {
            _toast.Show("请先登录后再绑定", ToastKind.Warning, 3200);
            return;
        }
        var vm = new Views.BindEmailViewModel(token, kind);
        vm.OnBound = contact =>
        {
            if (kind == "phone") _boundPhone = contact;
            else _boundEmail = contact;
            OnPropertyChanged(nameof(BoundEmailText));
            OnPropertyChanged(nameof(BoundPhoneText));
            _toast.Show($"{(kind == "phone" ? "手机号" : "邮箱")}绑定成功：{contact}，可用于找回密码和验证码登录", ToastKind.Success, 4200);
        };
        new Views.BindEmailWindow(vm).ShowDialog();
    }

    private void OpenBindEmail() => OpenBindContact("email");
    private void OpenBindPhone() => OpenBindContact("phone");

    private async Task LoadBoundContactsAsync()
    {
        string? token = _auth.Session?.Token;
        if (string.IsNullOrEmpty(token)) return;
        try
        {
            var r = await new ApiClient().GetAccountContactAsync(token).ConfigureAwait(true);
            if (r.Ok)
            {
                _boundEmail = r.Email;
                _boundPhone = r.Phone;
                OnPropertyChanged(nameof(BoundEmailText));
                OnPropertyChanged(nameof(BoundPhoneText));
            }
        }
        catch { /* 展示性数据，失败静默保持"未绑定"文案不阻塞设置页 */ }
    }

    public string LocalDeviceCodeText => string.IsNullOrEmpty(_auth.Session?.DeviceId) ? "未注册" : DeviceModel.FormatDeviceCode(_auth.Session!.DeviceId);
    public bool LocalPasswordIsSet => _auth.Session?.LocalPasswordSet ?? false;
    public string LocalPasswordStateText => LocalPasswordIsSet ? "已设置连接密码" : "未设置连接密码";
    public string LocalDeviceSummaryText => $"本机设备码 {LocalDeviceCodeText} · 连接密码状态：{LocalPasswordStateText}";
    public string VersionText => $"v{BuildInfo.Version}";
    public string VersionLineText => $"{VersionText} · Windows x64";

    // ===== 软件更新页（真实状态来自 UpdateCoordinator，不伪造） =====
    public string UpdateChannelText => _update?.Channel ?? "—";
    public string UpdateManifestBaseText => _update?.ManifestBaseUri.ToString() ?? "—";
    public string LastUpdateCheckText => _update?.LastCheckedAt is { } t
        ? $"上次检查：{t.LocalDateTime:yyyy-MM-dd HH:mm}"
        : "尚未检查更新";
    public bool UpdateServiceAvailable => _update is not null;
    public bool IsCheckingUpdate => _update?.Phase == UpdatePhase.Checking;
    public bool IsUpdateDownloading => _update?.Phase is UpdatePhase.Downloading or UpdatePhase.Verifying;
    public bool IsDownloadingUpdate => _update?.Phase == UpdatePhase.Downloading;
    public bool IsVerifyingUpdate => _update?.Phase == UpdatePhase.Verifying;
    public bool IsInstallingUpdate => _update?.Phase == UpdatePhase.Installing;
    public bool IsUpdateBusy => _update?.IsBusy == true;
    public bool HasAvailableUpdate => _update is { HasAvailableUpdate: true };
    public bool IsUpdateSkipped => !IsForcedUpdate && HasAvailableUpdate
        && string.Equals(_skippedUpdateVersion, _update?.Manifest?.Version, StringComparison.OrdinalIgnoreCase);
    public bool ShowUpdateAvailableCard => HasAvailableUpdate && !IsUpdateSkipped;
    public bool ShowUpdateSkippedCard => IsUpdateSkipped;
    public bool ShowUpdateUpToDate => _update is { Phase: UpdatePhase.UpToDate } && !IsUpdateSkipped;
    public bool IsGrayMiss => _update?.Manifest?.GrayMiss == true && _update.Phase == UpdatePhase.UpToDate;
    public bool IsForcedUpdate => _update?.IsForced == true;
    public bool CanSkipUpdate => HasAvailableUpdate && !IsForcedUpdate && !IsInstallingUpdate;
    public bool IsUpdateDownloadedReady => _update?.Phase == UpdatePhase.Ready;
    public bool HasUpdateError => _update?.Phase == UpdatePhase.Failed && !string.IsNullOrEmpty(_update.ErrorText);
    public string UpdateErrorText => _update?.ErrorText ?? string.Empty;
    public string AvailableVersionText => HasAvailableUpdate ? $"v{_update!.Manifest!.Version}" : VersionText;
    public string ReleaseNotesText => string.IsNullOrWhiteSpace(_update?.Manifest?.Notes)
        ? "服务端未提供更新说明。"
        : _update!.Manifest!.Notes;
    public double UpdateProgress => _update?.DownloadProgress ?? 0;
    public string UpdateProgressText => _update?.Phase switch
    {
        UpdatePhase.Downloading => $"正在下载更新包 {UpdateProgress:F0}%",
        UpdatePhase.Verifying => "正在校验安装包 SHA-256…",
        UpdatePhase.Ready => "已下载并校验通过，等待安装",
        UpdatePhase.Installing => "正在暂停会话并准备重启安装…",
        _ => string.Empty,
    };
    public string UpdateStatusTitle => _update?.Phase switch
    {
        null or UpdatePhase.Idle => "尚未检查更新",
        UpdatePhase.Checking => "正在检查更新…",
        UpdatePhase.UpToDate => "已是最新版本",
        UpdatePhase.Available => IsForcedUpdate
            ? $"需要更新到 v{_update?.Manifest?.Version}"
            : $"发现新版本 v{_update?.Manifest?.Version}",
        UpdatePhase.Downloading => $"正在下载 v{_update?.Manifest?.Version}",
        UpdatePhase.Verifying => $"正在校验 v{_update?.Manifest?.Version}",
        UpdatePhase.Ready => IsForcedUpdate ? "强制更新已就绪" : "更新已就绪",
        UpdatePhase.Installing => "正在更新…",
        UpdatePhase.Failed => "更新失败",
        _ => "更新",
    };
    public string UpdateStatusDescription => _update?.Phase switch
    {
        null or UpdatePhase.Idle when _update is null => "更新服务未启用（当前为预览/测试环境）。",
        null or UpdatePhase.Idle => "点击「检查更新」从更新服务获取版本信息。",
        UpdatePhase.Checking => "正在向更新服务查询当前渠道的版本清单…",
        UpdatePhase.UpToDate => IsGrayMiss
            ? $"当前版本 {VersionText} 已是当前渠道最新可用版本。"
            : $"当前版本 {VersionText} 已是最新版本，无需更新。",
        UpdatePhase.Available when IsForcedUpdate => FormatForcedUpdateDescription(),
        UpdatePhase.Available => $"新版本 v{_update?.Manifest?.Version} 可用，大小 {FormatUpdateSize(_update?.Manifest?.SizeBytes)}。",
        UpdatePhase.Downloading => "更新包下载完成后会自动进行 SHA-256 校验。",
        UpdatePhase.Verifying => "正在校验更新包完整性，校验通过后才会安装；失败不会替换当前版本。",
        UpdatePhase.Ready => IsForcedUpdate
            ? "这是强制更新，不能跳过；安装时会自动暂停远控会话并在完成后重连，未完成更新前无法发起新的远控。"
            : "更新包已校验通过；点击「立即更新」安装，安装时会暂停远控会话并在完成后自动重连。",
        UpdatePhase.Installing => "正在暂停远控会话并启动辅助替换进程，应用将自动重启…",
        UpdatePhase.Failed => UpdateErrorText,
        _ => string.Empty,
    };

    private static string FormatUpdateSize(long? bytes)
    {
        if (bytes is null or <= 0)
        {
            return "未知";
        }
        double mb = bytes.Value / 1024.0 / 1024.0;
        return mb >= 1 ? $"{mb:F1} MB" : $"{bytes.Value / 1024.0:F0} KB";
    }

    private string FormatForcedUpdateDescription()
    {
        UpdateManifest? manifest = _update?.Manifest;
        if (manifest is null)
        {
            return string.Empty;
        }
        string size = FormatUpdateSize(manifest.SizeBytes);
        if (!string.IsNullOrWhiteSpace(manifest.MinCompatibleVersion)
            && UpdateVersionUtil.Compare(VersionText.TrimStart('v', 'V'), manifest.MinCompatibleVersion) < 0)
        {
            return $"当前版本 {VersionText} 低于最低兼容版本 v{manifest.MinCompatibleVersion}，需更新到 v{manifest.Version}（{size}）后继续使用。";
        }
        if (string.Equals(manifest.ForcedReason, "release_mandatory", StringComparison.OrdinalIgnoreCase))
        {
            return $"v{manifest.Version} 包含安全修复，属于强制更新（{size}），需更新后继续使用。";
        }
        return $"新版本 v{manifest.Version} 为强制更新（{size}），不可跳过，需更新后继续使用。";
    }
    public string KernelText => "ARQ 可靠 UDP · 混流信道";
    public string PipelineText => "DXGI Desktop Duplication → NV12 → H.264（硬编优先 / 软编回退）";
    public string QualityCapabilityText => "最高 4K 60fps（能力位）· 真彩 4:4:4";
    public string RendererText => "Direct3D 11 · 硬件加速优先";

    public void SelectTab(int index)
    {
        SelectedTabIndex = Math.Clamp(index, 0, 4);
        OnPropertyChanged(nameof(AccountText));
        OnPropertyChanged(nameof(LocalDeviceCodeText));
        OnPropertyChanged(nameof(LocalPasswordIsSet));
        OnPropertyChanged(nameof(LocalPasswordStateText));
        OnPropertyChanged(nameof(LocalDeviceSummaryText));
        OnPropertyChanged(nameof(CurrentDeviceText));
    }

    private void NotifyPreviewChanged()
    {
        OnPropertyChanged(nameof(Is4K));
        OnPropertyChanged(nameof(Is120Enabled));
        OnPropertyChanged(nameof(ShowFpsWarning));
        OnPropertyChanged(nameof(PreviewAspectRatio));
        OnPropertyChanged(nameof(PreviewImageHeight));
        OnPropertyChanged(nameof(PreviewScale));
        OnPropertyChanged(nameof(PreviewResolutionChip));
        OnPropertyChanged(nameof(PreviewZoomChip));
        OnPropertyChanged(nameof(PreviewResolutionText));
        OnPropertyChanged(nameof(PreviewZoomText));
        OnPropertyChanged(nameof(PreviewFpsText));
        OnPropertyChanged(nameof(PreviewQualityText));
        OnPropertyChanged(nameof(PreviewCodecText));
        OnPropertyChanged(nameof(PreviewEncoderText));
        OnPropertyChanged(nameof(PreviewBitrateText));
    }

    private async Task ApplyAsync()
    {
        IsApplying = true;
        try
        {
            await Task.Delay(180).ConfigureAwait(true);
            var current = _settings.Current;
            current.ResolutionIndex = ResolutionIndex;
            current.ScaleIndex = ScaleIndex;
            current.Fps = Fps;
            current.QualityIndex = QualityIndex;
            current.HardwareAcceleration = HardwareAcceleration;
            _settings.Save();

            string res = $"{Resolutions[ResolutionIndex].Width} × {Resolutions[ResolutionIndex].Height}";
            string zoom = ScaleNames[ScaleIndex];
            _toast.Show($"显示设置已保存：{res} · {zoom} · {Fps} fps（远控会话中分辨率即时应用并回执，缩放本机生效）", ToastKind.Success, 3200);
            OnPropertyChanged(nameof(LocalPasswordIsSet));
            OnPropertyChanged(nameof(LocalPasswordStateText));
            NotifyLanChanged();
        }
        finally
        {
            IsApplying = false;
        }
    }

    private void ResetRecommended()
    {
        ResolutionIndex = 0;
        ScaleIndex = 0;
        Fps = 60;
        QualityIndex = 2;
        HardwareAcceleration = true;
        NotifyPreviewChanged();
        _toast.Show("已恢复推荐设置，点击「应用设置」保存生效", ToastKind.Info);
    }

    private async Task CheckUpdateAsync()
    {
        if (_update is null)
        {
            _toast.Show("更新服务未启用；当前版本 " + VersionText, ToastKind.Info);
            return;
        }
        SelectedTabIndex = 4;
        _skippedUpdateVersion = string.Empty;
        await _update.CheckNowAsync(UpdateCheckTrigger.Manual).ConfigureAwait(true);
        RefreshUpdateProperties();
        if (_update.Phase == UpdatePhase.UpToDate)
        {
            _toast.Show(_update.Manifest?.GrayMiss == true ? "已是最新版本（未命中灰度）" : "已是最新版本", ToastKind.Success, 2200);
        }
        else if (_update.Phase == UpdatePhase.Available || _update.Phase is UpdatePhase.Downloading or UpdatePhase.Ready or UpdatePhase.Installing)
        {
            _toast.Show($"发现新版本 v{_update.Manifest?.Version}", ToastKind.Info, 2400);
        }
        else if (_update.Phase == UpdatePhase.Failed)
        {
            _toast.Show(_update.ErrorText, ToastKind.Warning, 3600);
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_update is null)
        {
            return;
        }
        bool ok = await _update.InstallAsync().ConfigureAwait(true);
        RefreshUpdateProperties();
        if (ok)
        {
            // 更新任务已提交：程序即将退出，由辅助进程的进度窗口接管（下载/替换），完成后自动弹出新版主页面。
            _toast.Show("正在退出并开始更新，进度窗口稍后弹出…", ToastKind.Info, 3000);
        }
        else if (_update.Phase == UpdatePhase.Failed)
        {
            _toast.Show(_update.ErrorText, ToastKind.Error, 4000);
        }
    }

    private async Task RetryUpdateAsync()
    {
        if (_update is null)
        {
            return;
        }
        _skippedUpdateVersion = string.Empty;
        await _update.CheckNowAsync(UpdateCheckTrigger.Manual).ConfigureAwait(true);
        RefreshUpdateProperties();
    }

    private void SkipUpdate()
    {
        if (!CanSkipUpdate || _update?.Manifest is null)
        {
            return;
        }
        _skippedUpdateVersion = _update.Manifest.Version;
        _toast.Show($"已跳过本次更新 v{_update.Manifest.Version}；可随时重新检查或下次启动再更新", ToastKind.Info, 2600);
        RefreshUpdateProperties();
    }

    private void OnUpdateStateChanged(object? sender, EventArgs e)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshUpdateProperties();
        }
        else
        {
            dispatcher.BeginInvoke(new Action(RefreshUpdateProperties));
        }
    }

    private void RefreshUpdateProperties()
    {
        if (_update is not null && !IsForcedUpdate
            && !string.Equals(_skippedUpdateVersion, _update.Manifest?.Version, StringComparison.OrdinalIgnoreCase))
        {
            // 新版本出现时清除旧跳过记录
            if (_skippedUpdateVersion.Length > 0 && !HasAvailableUpdate)
            {
                _skippedUpdateVersion = string.Empty;
            }
        }
        OnPropertyChanged(nameof(LastUpdateCheckText));
        OnPropertyChanged(nameof(IsCheckingUpdate));
        OnPropertyChanged(nameof(IsUpdateDownloading));
        OnPropertyChanged(nameof(IsDownloadingUpdate));
        OnPropertyChanged(nameof(IsVerifyingUpdate));
        OnPropertyChanged(nameof(IsInstallingUpdate));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(IsUpdateSkipped));
        OnPropertyChanged(nameof(ShowUpdateAvailableCard));
        OnPropertyChanged(nameof(ShowUpdateSkippedCard));
        OnPropertyChanged(nameof(ShowUpdateUpToDate));
        OnPropertyChanged(nameof(IsGrayMiss));
        OnPropertyChanged(nameof(IsForcedUpdate));
        OnPropertyChanged(nameof(CanSkipUpdate));
        OnPropertyChanged(nameof(IsUpdateDownloadedReady));
        OnPropertyChanged(nameof(HasUpdateError));
        OnPropertyChanged(nameof(UpdateErrorText));
        OnPropertyChanged(nameof(AvailableVersionText));
        OnPropertyChanged(nameof(ReleaseNotesText));
        OnPropertyChanged(nameof(UpdateProgress));
        OnPropertyChanged(nameof(UpdateProgressText));
        OnPropertyChanged(nameof(UpdateStatusTitle));
        OnPropertyChanged(nameof(UpdateStatusDescription));
        CheckUpdateCommand.RaiseCanExecuteChanged();
        InstallUpdateCommand.RaiseCanExecuteChanged();
        RetryUpdateCommand.RaiseCanExecuteChanged();
        SkipUpdateCommand.RaiseCanExecuteChanged();
    }

    // ===== 快捷键录制 =====
    private Dictionary<string, string> CurrentActionToGesture()
    {
        var map = new Dictionary<string, string>(AppSettings.DefaultShortcutKeys(), StringComparer.Ordinal);
        foreach (var (action, gesture) in _settings.Current.ShortcutKeys)
        {
            map[action] = gesture;
        }
        return map;
    }

    private void ApplyShortcutBindings()
    {
        try
        {
            _hotkeys?.ApplyBindings(CurrentActionToGesture());
        }
        catch
        {
            // 全局热键注册失败（权限/平台）不影响设置保存；会话内快捷键不受影响。
        }
    }

    private void StartShortcutRecording(string? action)
    {
        if (string.IsNullOrEmpty(action))
        {
            return;
        }
        var vm = new P2PRemote.App.Views.ShortcutRecorderViewModel(
            action,
            CurrentActionToGesture().TryGetValue(action, out string? current) ? current : null,
            gesture => P2PRemote.App.Models.ShortcutGesture.FindConflict(gesture, CurrentActionToGesture(), action),
            resetDefault: () =>
            {
                _settings.Current.ShortcutKeys.Remove(action);
                _settings.Save();
            });
        var window = new P2PRemote.App.Views.ShortcutRecorderWindow(vm);
        vm.OnResult = gesture =>
        {
            if (gesture is null || !gesture.IsValid)
            {
                return;
            }
            _settings.Current.ShortcutKeys[action] = gesture.Serialize();
            _settings.Save();
            _toast.Show($"已将「{action}」设置为 {gesture.Display}", ToastKind.Success, 2600);
        };
        window.ShowDialog();
        // 录制完成后（含恢复默认）同步列表显示并重新注册全局热键。
        var item = Shortcuts.FirstOrDefault(s => s.Action == action);
        if (item is not null)
        {
            CurrentActionToGesture().TryGetValue(action, out string? gesture);
            item.Keys = new ObservableCollection<string>(
                P2PRemote.App.Models.ShortcutGesture.Parse(gesture).Serialize()
                    .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        ApplyShortcutBindings();
    }

    public void Dispose()
    {
        if (_update is not null)
        {
            _update.StateChanged -= OnUpdateStateChanged;
        }
        if (_host is not null)
        {
            _host.LanStateChanged -= OnHostLanStateChanged;
        }
        _hotkeys?.Dispose();
    }

    private void OpenLogs()
    {
        try
        {
            string dir = _settings.DataDirectory ?? string.Empty;
            string sessionDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2PRemote");
            if (!Directory.Exists(sessionDir))
            {
                Directory.CreateDirectory(sessionDir);
            }
            Process.Start(new ProcessStartInfo("explorer.exe", sessionDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast.Show($"无法打开日志目录：{ex.Message}", ToastKind.Warning);
        }
    }

    /// <summary>导出脱敏诊断包到桌面（与 CLI --export-diagnostics 共用 DiagnosticsExporter）。</summary>
    /// <summary>
    /// 反馈通道：生成脱敏诊断包（复用 DiagnosticsExporter，与设置页导出/CLI --export-diagnostics 同源），
    /// 将压缩包路径复制到剪贴板并打开所在目录，便于随反馈问题一并提交。
    /// </summary>
    private async Task FeedbackAsync()
    {
        if (IsExportingDiagnostics)
        {
            return;
        }
        IsExportingDiagnostics = true;
        try
        {
            _toast.Show("正在生成反馈诊断包（脱敏，约需数秒）…", ToastKind.Info, 2600);
            string? configPath = _host?.ConfigStore.FilePath;
            string dataDirectory = _settings.DataDirectory;
            DiagnosticsExportResult result = await Task.Run(() => DiagnosticsExporter.ExportAsync(new DiagnosticsExportOptions
            {
                OutputPath = null,
                DataDirectory = dataDirectory,
                ConfigPath = configPath,
                AppVersion = AppVersionInfo.Display,
            })).ConfigureAwait(true);
            string pathText = result.ZipPath;
            bool copied = false;
            try
            {
                Clipboard.SetText(pathText);
                copied = true;
            }
            catch
            {
            }
            _toast.Show(copied
                ? $"反馈诊断包已生成，路径已复制到剪贴板：{pathText}"
                : $"反馈诊断包已生成：{pathText}（复制到剪贴板失败，请手动复制）", ToastKind.Success, 8000);
            try
            {
                string? dir = Path.GetDirectoryName(pathText);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                }
            }
            catch
            {
            }
        }
        catch (Exception ex)
        {
            _toast.Show($"生成反馈诊断包失败：{ex.Message}", ToastKind.Warning, 5000);
        }
        finally
        {
            IsExportingDiagnostics = false;
        }
    }

    private async Task ExportDiagnosticsAsync()
    {
        if (IsExportingDiagnostics)
        {
            return;
        }
        IsExportingDiagnostics = true;
        try
        {
            _toast.Show("正在收集诊断信息并导出（脱敏，约需数秒）…", ToastKind.Info, 2600);
            string? configPath = _host?.ConfigStore.FilePath;
            string dataDirectory = _settings.DataDirectory;
            string appVersion = AppVersionInfo.Display;
            DiagnosticsExportResult result = await Task.Run(() => DiagnosticsExporter.ExportAsync(new DiagnosticsExportOptions
            {
                OutputPath = null,
                DataDirectory = dataDirectory,
                ConfigPath = configPath,
                AppVersion = appVersion,
            })).ConfigureAwait(true);
            _toast.Show($"诊断日志已导出：{result.ZipPath}", ToastKind.Success, 7000);
        }
        catch (Exception ex)
        {
            _toast.Show($"导出诊断日志失败：{ex.Message}", ToastKind.Warning, 5000);
        }
        finally
        {
            IsExportingDiagnostics = false;
        }
    }
}
