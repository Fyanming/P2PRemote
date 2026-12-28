using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using P2PRemote.App.Autostart;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Session;
using P2PRemote.Session.Lan;

namespace P2PRemote.App.ViewModels;

public sealed class ShortcutItem
{
    public required string Action { get; init; }
    public required IReadOnlyList<string> Keys { get; init; }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly IAutostartService _autostart;
    private AutostartStatus _autoStartStatus = new();
    private bool _autoStartBusy;
    private string _autoStartError = string.Empty;
    private int _selectedTabIndex;
    private int _resolutionIndex;
    private int _scaleIndex;
    private int _fps;
    private int _qualityIndex;
    private bool _hardwareAcceleration;
    private bool _isApplying;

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

    public SettingsViewModel(AuthService auth, SettingsService settings, ToastService toast, IAutostartService? autostart = null)
    {
        _auth = auth;
        _settings = settings;
        _toast = toast;
        _autostart = autostart ?? new AutostartUacBrokerClient(P2PRemote.Session.Host.HostConfigStore.DefaultPath());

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
        EditShortcutCommand = new RelayCommand(p => _toast.Show($"快捷键录制功能尚未接入（TODO）：{p}", ToastKind.Info));
        CheckUpdateCommand = new AsyncRelayCommand(CheckUpdateAsync);
        ToggleAutoStartCommand = new AsyncRelayCommand(ToggleAutoStartAsync, () => AutoStartCanToggle);
        RefreshAutoStartCommand = new AsyncRelayCommand(RefreshAutoStartAsync, () => !AutoStartBusy);
        OpenLogsCommand = new RelayCommand(OpenLogs);
        FeedbackCommand = new RelayCommand(() => _toast.Show("反馈通道尚未接入（TODO）", ToastKind.Info));
        HelpCommand = new RelayCommand(() => _toast.Show("设置说明：修改后点击「应用设置」保存；分辨率在远控会话内即时应用到被控端并回执（临时模式、会话结束自动恢复）", ToastKind.Info));

        _settings.Changed += (_, _) => NotifyHostSettingsChanged();

        _ = RefreshAutoStartAsync();
        Shortcuts = new ObservableCollection<ShortcutItem>
        {
            new() { Action = "全屏 / 退出全屏", Keys = new[] { "Ctrl", "Alt", "F" } },
            new() { Action = "显示 / 隐藏控制中心", Keys = new[] { "Ctrl", "Alt", "C" } },
            new() { Action = "切换显示屏", Keys = new[] { "Ctrl", "Alt", "→" } },
            new() { Action = "创建 / 切换虚拟屏", Keys = new[] { "Ctrl", "Alt", "V" } },
            new() { Action = "锁定被控端键鼠", Keys = new[] { "Ctrl", "Alt", "L" } },
            new() { Action = "静音 / 取消静音", Keys = new[] { "Ctrl", "Alt", "M" } },
            new() { Action = "截取远程屏幕", Keys = new[] { "Ctrl", "Alt", "S" } },
        };
    }

    public AsyncRelayCommand ApplyCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand SelectTabCommand { get; }
    public RelayCommand EditShortcutCommand { get; }
    public AsyncRelayCommand CheckUpdateCommand { get; }
    public AsyncRelayCommand ToggleAutoStartCommand { get; }
    public AsyncRelayCommand RefreshAutoStartCommand { get; }
    public RelayCommand OpenLogsCommand { get; }
    public RelayCommand FeedbackCommand { get; }
    public RelayCommand HelpCommand { get; }
    public ObservableCollection<ShortcutItem> Shortcuts { get; }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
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
        OnPropertyChanged(nameof(ConnectionPolicyText));
    }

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

    // ===== 开机自启（SCM 服务真实状态回读，不乐观更新） =====
    public AutostartState AutoStartState => _autoStartStatus.State;
    public bool AutoStartEnabled => _autoStartStatus.State == AutostartState.On;
    public string AutoStartStatusText => _autoStartStatus.StatusText;
    public string AutoStartDetailText => string.IsNullOrEmpty(_autoStartError) ? _autoStartStatus.DetailText : $"{_autoStartStatus.DetailText}\n{_autoStartError}";
    public string AutoStartActionText => AutoStartCanToggle ? _autoStartStatus.PrimaryActionText : (AutoStartBusy ? "处理中…" : "状态未知");
    public string AutoStartAskHint => "若被控端准入策略为 Ask，无人登录/锁屏时无法弹出本机确认，将无法无人值守远控；如需无人值守请使用 Allow 策略。";
    public bool AutoStartBusy
    {
        get => _autoStartBusy;
        private set
        {
            if (SetProperty(ref _autoStartBusy, value))
            {
                OnPropertyChanged(nameof(AutoStartCanToggle));
                OnPropertyChanged(nameof(AutoStartActionText));
                ToggleAutoStartCommand.RaiseCanExecuteChanged();
                RefreshAutoStartCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public bool AutoStartCanToggle => !AutoStartBusy && _autoStartStatus.State != AutostartState.Unknown;

    public async Task RefreshAutoStartAsync()
    {
        if (AutoStartBusy)
        {
            return;
        }
        AutoStartBusy = true;
        try
        {
            AutostartStatus status = await _autostart.ReadAsync().ConfigureAwait(true);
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
            AutoStartBusy = false;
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
        _autoStartError = string.Empty;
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
                AutostartStatus afterCancel = await _autostart.ReadAsync().ConfigureAwait(true);
                ApplyAutoStartStatus(afterCancel);
                _toast.Show(shouldUninstall ? "已取消 UAC，服务仍处于启用状态" : "已取消 UAC，开机自启未启用", ToastKind.Warning, 3200);
                return;
            }
            if (!result.Ok)
            {
                _autoStartError = result.Error ?? "提权操作失败";
                AutostartStatus afterFail = await _autostart.ReadAsync().ConfigureAwait(true);
                ApplyAutoStartStatus(afterFail);
                _toast.Show($"操作失败：{result.Error}", ToastKind.Error, 4200);
                return;
            }
            AutostartStatus readback = await _autostart.ReadAsync().ConfigureAwait(true);
            ApplyAutoStartStatus(readback);
            if (shouldUninstall)
            {
                if (readback.State == AutostartState.Off)
                {
                    _toast.Show("已关闭开机自启（服务已停止并删除）", ToastKind.Success, 3200);
                }
                else
                {
                    _toast.Show($"关闭未完成：{readback.StatusText}", ToastKind.Warning, 4000);
                }
            }
            else if (readback.State == AutostartState.On)
            {
                _toast.Show("开机自启已启用（LocalSystem 服务，无登录也可在线）", ToastKind.Success, 3200);
            }
            else
            {
                _toast.Show($"服务已安装但当前状态：{readback.StatusText}", ToastKind.Warning, 4000);
            }
        }
        catch (Exception ex)
        {
            _autoStartError = ex.Message;
            try
            {
                AutostartStatus readback = await _autostart.ReadAsync().ConfigureAwait(true);
                ApplyAutoStartStatus(readback);
            }
            catch
            {
            }
            _toast.Show($"开机自启操作异常：{ex.Message}", ToastKind.Error, 4200);
        }
        finally
        {
            AutoStartBusy = false;
        }
    }

    private void ApplyAutoStartStatus(AutostartStatus status)
    {
        _autoStartStatus = status;
        OnPropertyChanged(nameof(AutoStartState));
        OnPropertyChanged(nameof(AutoStartEnabled));
        OnPropertyChanged(nameof(AutoStartStatusText));
        OnPropertyChanged(nameof(AutoStartDetailText));
        OnPropertyChanged(nameof(AutoStartActionText));
        OnPropertyChanged(nameof(AutoStartCanToggle));
        ToggleAutoStartCommand.RaiseCanExecuteChanged();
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

    // ===== 网络信息（来自 ServerEndpoints） =====
    public string AuthEndpointText => $"{ServerEndpoints.Default.AuthHost}:{ServerEndpoints.Default.AuthPort}（HTTP JSON）";
    public string PunchEndpointText => $"{ServerEndpoints.Default.PunchHost}:{ServerEndpoints.Default.PunchPort}（UDP 打洞协调）";
    public string RelayEndpointText => $"{ServerEndpoints.Default.RelayHost}:{ServerEndpoints.Default.RelayPort}（UDP 中继回退）";
    public string ConnectionPolicyText => "LAN Direct（UDP 47820）> WAN Direct > Relay；被拒/忙/公钥不一致不回退";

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
            LanNetworkProfileKind profile = LanNetworkProfile.Detect();
            string profileName = profile switch
            {
                LanNetworkProfileKind.Private => "专用网络",
                LanNetworkProfileKind.Public => "公用网络",
                _ => "未知网络",
            };
            bool defaultOn = LanNetworkProfile.IsLanEnabledByDefault(profile);
            bool enabled = _settings.Current.LanMode switch
            {
                "on" => true,
                "off" => false,
                _ => defaultOn,
            };
            return $"当前网络位置：{profileName}（默认{(defaultOn ? "开启" : "关闭")}）· 当前 LAN 直连：{(enabled ? "开启" : "关闭")}";
        }
    }

    public string LanHintText => "单 UDP socket UDP 47820 广播 + 组播 239.255.42.99（TTL=1）；发现窗口 800ms、建链 1200ms、缓存 10 分钟。防火墙仅专用网络放行 UDP 47820（见 scripts/windows/install-lan-firewall.ps1）。";
    public string AccountText => string.IsNullOrEmpty(_auth.Session?.Username) ? "-" : _auth.Session!.Username;
    public string LocalDeviceCodeText => string.IsNullOrEmpty(_auth.Session?.DeviceId) ? "未注册" : DeviceModel.FormatDeviceCode(_auth.Session!.DeviceId);
    public bool LocalPasswordIsSet => _auth.Session?.LocalPasswordSet ?? false;
    public string LocalPasswordStateText => LocalPasswordIsSet ? "已设置连接密码" : "未设置连接密码";
    public string LocalDeviceSummaryText => $"本机设备码 {LocalDeviceCodeText} · 连接密码状态：{LocalPasswordStateText}";
    public string VersionText => $"v{typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.2.4"}";
    public string VersionLineText => $"{VersionText} · M2c · Windows x64";
    public string KernelText => "ARQ 可靠 UDP · 混流信道";
    public string PipelineText => "DXGI Desktop Duplication → NV12 → H.264（硬编优先 / 软编回退）";
    public string QualityCapabilityText => "最高 4K 60fps（能力位）· 真彩 4:4:4";
    public string RendererText => "Direct3D 11 · 硬件加速优先";

    public void SelectTab(int index)
    {
        SelectedTabIndex = Math.Clamp(index, 0, 3);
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
        await Task.Delay(450).ConfigureAwait(true);
        _toast.Show("更新服务尚未接入（TODO）；当前版本 " + VersionText, ToastKind.Info);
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
}
