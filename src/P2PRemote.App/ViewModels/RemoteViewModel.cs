using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Display;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.App.ViewModels;

public sealed class RemoteViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly (int Width, int Height, string Name)[] Resolutions =
    {
        (2560, 1600, "自适应"),
        (1920, 1080, "1920 × 1080"),
        (2560, 1600, "2560 × 1600"),
        (3840, 2160, "3840 × 2160 (4K)"),
    };

    private static readonly string[] ScaleNames = { "适应窗口", "100%", "125%", "150%", "200%" };
    private static readonly string[] ScaleShortNames = { "适应", "100%", "125%", "150%", "200%" };
    private static readonly string[] QualityNames = { "自动", "流畅", "高清", "真彩" };
    private static readonly string[] QualityDetails = { "按带宽调节", "低码率", "高码率", "4:4:4 采样" };

    private readonly RemoteRequest _request;
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly DispatcherTimer _hideTimer;

    private CancellationTokenSource? _cts;
    private ArqConnection? _connection;
    private MftH264Decoder? _decoder;
    private RemoteVideoRenderer? _renderer;
    private RemoteSessionController? _controller;
    private Task? _runTask;
    private Task? _monitorTask;
    private bool _started;
    private bool _disposed;

    private bool _isConnecting;
    private bool _isConnected;
    private bool _isFailed;
    private bool _hasVideoFrame;
    private bool _showVideoSurface;
    private string _errorTitle = string.Empty;
    private string _errorMessage = string.Empty;
    private string _errorHint = string.Empty;
    private string _renderErrorText = string.Empty;
    private string _statusText = "准备连接";
    private string _connectionTypeText = "连接中";
    private string _latencyText = "-- ms";
    private string _networkFpsText = "60 fps";
    private string _resolutionChipText = "—";
    private string _fpsChipText = "60fps";
    private string _hostEncoderText = string.Empty;
    private int _hostWidth;
    private int _hostHeight;

    private bool _isChromeVisible = true;
    private bool _isPinned;
    private bool _isControlCenterOpen;
    private string _activeSubmenu = string.Empty;
    private bool _isViewOnly;
    private bool _isFullscreen;
    private bool _isPlaceholderOpen;
    private string _placeholderTitle = string.Empty;
    private string _placeholderDescription = string.Empty;

    private int _resolutionIndex;
    private int _scaleIndex;
    private int _fps;
    private int _qualityIndex;
    private bool _showNetworkStatus = true;
    private bool _hideOrbOnFullscreen;
    private bool _monitorOff;
    private bool _virtualDisplayOn;
    private bool _displayStateSynced;

    public RemoteViewModel(RemoteRequest request, AuthService auth, SettingsService settings, ToastService toast)
    {
        _request = request;
        _auth = auth;
        _settings = settings;
        _toast = toast;

        var s = settings.Current;
        _resolutionIndex = Math.Clamp(s.ResolutionIndex, 0, 3);
        _scaleIndex = Math.Clamp(s.ScaleIndex, 0, 4);
        _fps = s.Fps is 30 or 60 or 120 ? s.Fps : 60;
        _qualityIndex = Math.Clamp(s.QualityIndex, 0, 3);
        if (_resolutionIndex == 3 && _fps == 120)
        {
            _fps = 60;
        }
        _showNetworkStatus = s.ShowNetworkStatus;
        _hideOrbOnFullscreen = s.HideFloatingOrbOnFullscreen;
        _isViewOnly = request.IsViewOnly;
        _fpsChipText = $"{_fps}fps";
        _networkFpsText = $"{_fps} fps";

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _hideTimer.Tick += (_, _) => OnHideTimerTick();

        ToggleControlCenterCommand = new RelayCommand(ToggleControlCenter);
        OpenSubmenuCommand = new RelayCommand(p =>
        {
            if (p is not string key)
            {
                return;
            }
            ActiveSubmenu = _activeSubmenu == key ? string.Empty : key;
        });
        CloseControlCenterCommand = new RelayCommand(() => IsControlCenterOpen = false);
        TogglePinCommand = new RelayCommand(TogglePin);
        ToggleFullscreenCommand = new RelayCommand(ToggleFullscreen);
        MinimizeCommand = new RelayCommand(() => RequestMinimize?.Invoke());
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        DisconnectCommand = new RelayCommand(() => RequestClose?.Invoke());
        RetryCommand = new AsyncRelayCommand(RetryAsync, () => !IsConnecting);
        SetControlModeCommand = new RelayCommand(() => SetMode(viewOnly: false));
        SetViewModeCommand = new RelayCommand(() => SetMode(viewOnly: true));
        OpenFileTransferCommand = new RelayCommand(() => ShowPlaceholder(
            "文件传输",
            "文件传输通道（分块流、断点续传、校验）尚未接入被控端与控制信道；当前为入口占位（TODO），不会读取或上传任何文件。"));
        OpenTerminalCommand = new RelayCommand(() => ShowPlaceholder(
            "远程命令行",
            "shell 消息类型与被控端 agent 执行/回传 stdout 尚未接入；当前为入口占位（TODO），不会在受控端执行命令。"));
        OpenPortMapCommand = new RelayCommand(() => ShowPlaceholder(
            "端口映射",
            "端口映射信道（TCP 隧穿）尚未接入；当前为入口占位（TODO），不会建立任何端口转发。"));
        CaptureScreenCommand = new RelayCommand(() => ShowPlaceholder(
            "截取远程屏幕",
            "当前版本未保留可导出的 RGB 帧缓冲，截屏保存尚未接入（TODO）；已建立的视频流不受影响。"));
        ConfigureShortcutsCommand = new RelayCommand(() => ShowPlaceholder(
            "配置快捷键",
            "快捷键录制与自定义尚未接入（TODO）；当前使用默认组合键。"));
        ClosePlaceholderCommand = new RelayCommand(() => IsPlaceholderOpen = false);

        NotifyDerived();
    }

    public Action? RequestClose { get; set; }
    public Action? RequestMinimize { get; set; }
    public Action<bool>? RequestToggleFullscreen { get; set; }

    /// <summary>由 RemoteWindow 在 Loaded 时写入原生视频子窗口句柄。</summary>
    public IntPtr VideoHwnd { get; set; }

    /// <summary>冒烟测试/设计时预览使用：窗口 Loaded 后不自动发起连接。</summary>
    public bool SuppressAutoStart { get; set; }

    public ToastService Toast => _toast;
    public string DeviceName => _request.Device.DisplayName;
    public string DeviceCodeText => DeviceModel.FormatDeviceCode(_request.Device.DeviceId);
    public string FailureContextText => $"目标设备码：{DeviceCodeText}   ·   本机：{SessionUser}";
    public bool IsAssist => _request.IsAssist;
    public bool HasBackdropWallpaper => !string.IsNullOrEmpty(_request.Device.WallpaperUri) && !_request.IsAssist;
    public string? BackdropWallpaperUri => _request.IsAssist ? null : _request.Device.WallpaperUri;
    public string SessionUser => _auth.Session?.Username ?? "本机";
    public string ModeShortLabel => IsViewOnly ? "仅观看" : "鼠标控制";
    public string SessionCapsuleText => $"{SessionUser} · {ModeShortLabel}";
    public string DisconnectText => IsViewOnly ? "结束观看" : "断开";
    public string ModeStatusText => IsViewOnly ? "仅观看 · 只读模式" : "鼠标控制";

    public ObservableCollection<string> Logs { get; } = new();

    public RelayCommand ToggleControlCenterCommand { get; }
    public RelayCommand OpenSubmenuCommand { get; }
    public RelayCommand CloseControlCenterCommand { get; }
    public RelayCommand TogglePinCommand { get; }
    public RelayCommand ToggleFullscreenCommand { get; }
    public RelayCommand MinimizeCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand DisconnectCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public RelayCommand SetControlModeCommand { get; }
    public RelayCommand SetViewModeCommand { get; }
    public RelayCommand OpenFileTransferCommand { get; }
    public RelayCommand OpenTerminalCommand { get; }
    public RelayCommand OpenPortMapCommand { get; }
    public RelayCommand CaptureScreenCommand { get; }
    public RelayCommand ConfigureShortcutsCommand { get; }
    public RelayCommand ClosePlaceholderCommand { get; }

    // ===== 连接状态 =====
    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
            {
                NotifyConnectionFlags();
                RetryCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                NotifyConnectionFlags();
            }
        }
    }

    public bool IsFailed
    {
        get => _isFailed;
        private set
        {
            if (SetProperty(ref _isFailed, value))
            {
                NotifyConnectionFlags();
            }
        }
    }

    public bool HasVideoFrame
    {
        get => _hasVideoFrame;
        private set
        {
            if (SetProperty(ref _hasVideoFrame, value))
            {
                NotifyConnectionFlags();
            }
        }
    }

    public bool ShowVideoSurface
    {
        get => _showVideoSurface;
        private set
        {
            if (SetProperty(ref _showVideoSurface, value))
            {
                OnPropertyChanged(nameof(ShowBackdrop));
            }
        }
    }

    public bool ShowBackdrop => !ShowVideoSurface;
    public bool ShowConnectingOverlay => IsConnecting && !IsFailed;
    public bool ShowWaitingVideoOverlay => IsConnected && !HasVideoFrame && string.IsNullOrEmpty(RenderErrorText);
    public bool ShowFailedOverlay => IsFailed;
    public bool ShowRenderError => !string.IsNullOrEmpty(RenderErrorText);

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string ErrorTitle
    {
        get => _errorTitle;
        private set => SetProperty(ref _errorTitle, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string ErrorHint
    {
        get => _errorHint;
        private set
        {
            if (SetProperty(ref _errorHint, value))
            {
                OnPropertyChanged(nameof(HasErrorHint));
            }
        }
    }

    public bool HasErrorHint => !string.IsNullOrEmpty(ErrorHint);

    public string RenderErrorText
    {
        get => _renderErrorText;
        private set
        {
            if (SetProperty(ref _renderErrorText, value))
            {
                NotifyConnectionFlags();
            }
        }
    }

    public string ConnectionTypeText
    {
        get => _connectionTypeText;
        private set => SetProperty(ref _connectionTypeText, value);
    }

    public string LatencyText
    {
        get => _latencyText;
        private set => SetProperty(ref _latencyText, value);
    }

    public string NetworkFpsText
    {
        get => _networkFpsText;
        private set => SetProperty(ref _networkFpsText, value);
    }

    public string ResolutionChipText
    {
        get => _resolutionChipText;
        private set => SetProperty(ref _resolutionChipText, value);
    }

    public string FpsChipText
    {
        get => _fpsChipText;
        private set => SetProperty(ref _fpsChipText, value);
    }

    public string HostEncoderText
    {
        get => _hostEncoderText;
        private set => SetProperty(ref _hostEncoderText, value);
    }

    // ===== 沉浸工具栏 =====
    public bool IsChromeVisible
    {
        get => _isChromeVisible;
        set
        {
            if (SetProperty(ref _isChromeVisible, value))
            {
                OnPropertyChanged(nameof(ShowNetworkCapsule));
                OnPropertyChanged(nameof(ShowSessionCapsule));
            }
        }
    }

    public bool IsPinned
    {
        get => _isPinned;
        private set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(PinTooltip));
            }
        }
    }

    public string PinTooltip => IsPinned ? "取消固定（工具栏将自动隐藏）" : "固定工具栏";

    public bool IsControlCenterOpen
    {
        get => _isControlCenterOpen;
        set
        {
            if (SetProperty(ref _isControlCenterOpen, value))
            {
                OnPropertyChanged(nameof(IsControlCenterButtonActive));
            }
        }
    }

    public bool IsControlCenterButtonActive => IsControlCenterOpen;

    public string ActiveSubmenu
    {
        get => _activeSubmenu;
        private set
        {
            if (SetProperty(ref _activeSubmenu, value))
            {
                OnPropertyChanged(nameof(HasActiveSubmenu));
                NotifySubmenuHeaders();
            }
        }
    }

    public bool HasActiveSubmenu => !string.IsNullOrEmpty(ActiveSubmenu);

    public bool IsViewOnly
    {
        get => _isViewOnly;
        private set
        {
            if (SetProperty(ref _isViewOnly, value))
            {
                OnPropertyChanged(nameof(IsControlMode));
                OnPropertyChanged(nameof(ModeShortLabel));
                OnPropertyChanged(nameof(SessionCapsuleText));
                OnPropertyChanged(nameof(DisconnectText));
                OnPropertyChanged(nameof(ModeStatusText));
            }
        }
    }

    public bool IsControlMode => !IsViewOnly;

    public bool IsFullscreen
    {
        get => _isFullscreen;
        private set
        {
            if (SetProperty(ref _isFullscreen, value))
            {
                OnPropertyChanged(nameof(ShowSessionCapsule));
                OnPropertyChanged(nameof(ShowNetworkCapsule));
            }
        }
    }

    public bool ShowNetworkCapsule => ShowNetworkStatus && IsChromeVisible;
    public bool ShowSessionCapsule => IsChromeVisible && !(IsFullscreen && HideOrbOnFullscreen);

    public bool IsPlaceholderOpen
    {
        get => _isPlaceholderOpen;
        set => SetProperty(ref _isPlaceholderOpen, value);
    }

    public string PlaceholderTitle
    {
        get => _placeholderTitle;
        private set => SetProperty(ref _placeholderTitle, value);
    }

    public string PlaceholderDescription
    {
        get => _placeholderDescription;
        private set => SetProperty(ref _placeholderDescription, value);
    }

    // ===== 会话内显示/控制偏好 =====
    public int ResolutionIndex
    {
        get => _resolutionIndex;
        set
        {
            if (value is < 0 or > 3 || value == _resolutionIndex)
            {
                return;
            }
            _resolutionIndex = value;
            OnPropertyChanged();
            if (value == 3 && _fps == 120)
            {
                _fps = 60;
                OnPropertyChanged(nameof(Fps));
                OnPropertyChanged(nameof(FpsChipText));
                OnPropertyChanged(nameof(NetworkFpsText));
                _toast.Show("4K 分辨率下最高支持 60 fps，已切换为 60 fps", ToastKind.Warning);
            }
            NotifyDisplayChanged();
            _ = ApplyResolutionAsync(value);
        }
    }

    public double ScaleFactor => _scaleIndex switch
    {
        0 => 1.0, // 适应窗口
        1 => 1.0, // 100%
        2 => 1.25,
        3 => 1.5,
        _ => 2.0,
    };

    public int ScaleIndex
    {
        get => _scaleIndex;
        set
        {
            if (value is < 0 or > 4 || value == _scaleIndex)
            {
                return;
            }
            _scaleIndex = value;
            OnPropertyChanged();
            NotifyDisplayChanged();
            _toast.Show($"画面缩放：{ScaleNames[value]}（已在本机即时生效）", ToastKind.Info, 2200);
        }
    }

    private async Task ApplyResolutionAsync(int index)
    {
        var controller = _controller;
        string name = Resolutions[index].Name;
        if (controller is null || !IsConnected)
        {
            _toast.Show($"已选择 {name}（连接建立后应用到被控端并回执）", ToastKind.Info, 2600);
            return;
        }
        try
        {
            ControlMessage result;
            if (index == 0)
            {
                result = await controller.RestoreDisplayAsync().ConfigureAwait(true);
            }
            else
            {
                var res = Resolutions[index];
                int hz = index == 3 ? Math.Min(Fps, 60) : Fps;
                result = await controller.SetDisplayModeAsync(res.Width, res.Height, hz).ConfigureAwait(true);
            }
            OnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }
                if (result.Ok == true && result.Display is not null)
                {
                    _hostWidth = result.Display.Width;
                    _hostHeight = result.Display.Height;
                    ResolutionChipText = $"{result.Display.Width}×{result.Display.Height}";
                    NotifyDisplayChanged();
                    _toast.Show($"被控端显示已应用并回执：{result.Display.Width}×{result.Display.Height}@{result.Display.RefreshHz}Hz（临时模式，断开自动恢复）", ToastKind.Success, 3200);
                }
                else
                {
                    _toast.Show($"被控端应用分辨率失败：{result.ErrorText ?? "未知错误"}", ToastKind.Warning, 3600);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() => _toast.Show($"分辨率请求失败：{ex.Message}", ToastKind.Warning, 3200));
        }
    }

    public int Fps
    {
        get => _fps;
        set
        {
            int normalized = value == 120 && _resolutionIndex == 3 ? 60 : value;
            if (normalized is not (30 or 60 or 120) || normalized == _fps)
            {
                return;
            }
            _fps = normalized;
            OnPropertyChanged();
            if (value == 120 && _resolutionIndex == 3)
            {
                _toast.Show("4K 下不支持 120 fps，已保持 60 fps", ToastKind.Warning);
            }
            NotifyDisplayChanged();
            _toast.Show($"帧率上限：{_fps} fps（编码重新协商待接入 TODO）", ToastKind.Info, 2400);
        }
    }

    public int QualityIndex
    {
        get => _qualityIndex;
        set
        {
            if (value is < 0 or > 3 || value == _qualityIndex)
            {
                return;
            }
            _qualityIndex = value;
            OnPropertyChanged();
            NotifyDisplayChanged();
            _toast.Show($"画质模式：{QualityNames[value]}（编码参数协商待接入 TODO）", ToastKind.Info, 2400);
        }
    }

    public bool Is4K => ResolutionIndex == 3;
    public bool Is120Enabled => !Is4K;
    public bool ShowFpsWarning => Is4K;

    public string ResolutionHeaderText
    {
        get
        {
            if (HasVideoFrame && _hostWidth > 0)
            {
                return $"{Resolutions[ResolutionIndex].Name} · {_hostWidth}×{_hostHeight}";
            }
            var res = Resolutions[ResolutionIndex];
            return $"{res.Name} · {res.Width}×{res.Height}";
        }
    }

    public string ScaleHeaderText => ScaleNames[ScaleIndex];
    public string FpsHeaderText => $"{Fps} fps";
    public string QualityHeaderText => $"{QualityNames[QualityIndex]} · {QualityDetails[QualityIndex]}";

    public string DisplaySummary
    {
        get
        {
            int w = HasVideoFrame && _hostWidth > 0 ? _hostWidth : Resolutions[ResolutionIndex].Width;
            int h = HasVideoFrame && _hostHeight > 0 ? _hostHeight : Resolutions[ResolutionIndex].Height;
            return $"显示屏 1（{w} × {h}）";
        }
    }

    public string QualitySummary => $"{QualityNames[QualityIndex]} · {QualityDetails[QualityIndex]}";
    public string SoundSummary => "被控端输出";
    public string SecuritySummary => "本次会话";
    public string PeripheralSummary => "键盘与鼠标";
    public string ToolsSummary => "经 ARQ 加密信道";
    public string MoreSummary => "界面与状态";

    // 虚拟屏 / 关闭被控显示器：经控制信道请求被控端并按真实回执更新，不伪造状态。
    public bool VirtualDisplayOn
    {
        get => _virtualDisplayOn;
        set
        {
            if (_virtualDisplayOn == value)
            {
                return;
            }
            _ = SetVirtualDisplayAsync(value);
        }
    }

    public bool MonitorOffOn
    {
        get => _monitorOff;
        set
        {
            if (_monitorOff == value)
            {
                return;
            }
            _ = SetMonitorOffAsync(value);
        }
    }

    private async Task SetMonitorOffAsync(bool value)
    {
        var controller = _controller;
        if (controller is null || !IsConnected)
        {
            OnUi(() =>
            {
                OnPropertyChanged(nameof(MonitorOffOn));
                _toast.Show("连接建立后可关闭/点亮被控端显示器", ToastKind.Info, 2400);
            });
            return;
        }
        try
        {
            var result = await controller.SetMonitorOffAsync(value).ConfigureAwait(true);
            OnUi(() =>
            {
                bool ok = result.Ok == true;
                _monitorOff = ok ? (value || result.Display?.MonitorOff == true) : _monitorOff;
                if (ok && result.Display is not null)
                {
                    _monitorOff = result.Display.MonitorOff;
                }
                OnPropertyChanged(nameof(MonitorOffOn));
                if (ok)
                {
                    _toast.Show(_monitorOff ? "已关闭被控端显示器（远控画面保持）" : "已重新点亮被控端显示器", ToastKind.Success, 2600);
                }
                else
                {
                    _toast.Show($"被控端显示器控制失败：{result.ErrorText ?? "未知错误"}", ToastKind.Warning, 3600);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                OnPropertyChanged(nameof(MonitorOffOn));
                _toast.Show($"显示器控制请求失败：{ex.Message}", ToastKind.Warning, 3200);
            });
        }
    }

    private async Task SetVirtualDisplayAsync(bool value)
    {
        var controller = _controller;
        if (controller is null || !IsConnected)
        {
            OnUi(() =>
            {
                OnPropertyChanged(nameof(VirtualDisplayOn));
                _toast.Show("连接建立后可请求被控端虚拟屏", ToastKind.Info, 2400);
            });
            return;
        }
        try
        {
            var result = await controller.SetVirtualDisplayAsync(value).ConfigureAwait(true);
            OnUi(() =>
            {
                bool ok = result.Ok == true;
                _virtualDisplayOn = ok && result.Display is not null ? result.Display.VirtualDisplayActive : _virtualDisplayOn;
                OnPropertyChanged(nameof(VirtualDisplayOn));
                if (ok)
                {
                    _toast.Show(_virtualDisplayOn ? "虚拟屏已就绪（使用被控端活动虚拟显示输出）" : "虚拟屏已关闭", ToastKind.Success, 2600);
                }
                else
                {
                    _toast.Show($"虚拟屏不可用：{result.ErrorText ?? "被控端未安装可用的 IddCx/虚拟显示输出"}", ToastKind.Warning, 4200);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                OnPropertyChanged(nameof(VirtualDisplayOn));
                _toast.Show($"虚拟屏请求失败：{ex.Message}", ToastKind.Warning, 3200);
            });
        }
    }

    public bool SoundEnabled
    {
        get => false;
        set
        {
            if (value)
            {
                _toast.Show("声音传输：被控端音频采集与回传尚未接入（TODO）", ToastKind.Info, 2800);
            }
            OnPropertyChanged();
        }
    }

    public bool HostMuted
    {
        get => false;
        set
        {
            if (value)
            {
                _toast.Show("被控端静音：控制信令尚未接入（TODO）", ToastKind.Info, 2600);
            }
            OnPropertyChanged();
        }
    }

    public bool PrivacyScreen
    {
        get => false;
        set
        {
            if (value)
            {
                _toast.Show("隐私屏：需被控端配合黑屏输出，尚未接入（TODO）", ToastKind.Info, 2800);
            }
            OnPropertyChanged();
        }
    }

    public bool LockHostInput
    {
        get => false;
        set
        {
            if (value)
            {
                _toast.Show("锁定被控端键鼠：输入控制信令尚未接入（TODO）", ToastKind.Info, 2800);
            }
            OnPropertyChanged();
        }
    }

    public bool ClipboardSync
    {
        get => false;
        set
        {
            if (value)
            {
                _toast.Show("剪贴板同步：控制信道 5 尚未接入（TODO）", ToastKind.Info, 2800);
            }
            OnPropertyChanged();
        }
    }

    public bool SendShortcuts
    {
        get => false;
        set
        {
            if (value)
            {
                _toast.Show("发送快捷键到被控端：输入注入尚未接入（TODO）", ToastKind.Info, 2800);
            }
            OnPropertyChanged();
        }
    }

    public int MouseModeIndex
    {
        get => 0;
        set
        {
            if (value != 0)
            {
                _toast.Show("鼠标模式：输入注入链路尚未接入（TODO）", ToastKind.Info, 2600);
            }
            OnPropertyChanged();
        }
    }

    public int SelectedDisplayIndex
    {
        get => 0;
        set
        {
            if (value != 0)
            {
                _toast.Show("切换显示屏：需要被控端上报多屏列表，尚未接入（TODO）", ToastKind.Info, 2800);
            }
            OnPropertyChanged();
        }
    }

    public bool ShowNetworkStatus
    {
        get => _showNetworkStatus;
        set
        {
            if (SetProperty(ref _showNetworkStatus, value))
            {
                OnPropertyChanged(nameof(ShowNetworkCapsule));
                _settings.Current.ShowNetworkStatus = value;
                _settings.Save();
            }
        }
    }

    public bool HideOrbOnFullscreen
    {
        get => _hideOrbOnFullscreen;
        set
        {
            if (SetProperty(ref _hideOrbOnFullscreen, value))
            {
                OnPropertyChanged(nameof(ShowSessionCapsule));
                _settings.Current.HideFloatingOrbOnFullscreen = value;
                _settings.Save();
            }
        }
    }

    // ===== 连接生命周期 =====
    public async Task StartAsync()
    {
        if (_started || _disposed)
        {
            return;
        }
        _started = true;
        await StartCoreAsync().ConfigureAwait(true);
    }

    private async Task StartCoreAsync()
    {
        if (_disposed)
        {
            return;
        }
        ResetTransientState();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        var session = _auth.Session;
        if (session is null || string.IsNullOrEmpty(session.DeviceId) || string.IsNullOrEmpty(session.DeviceSecret))
        {
            SetFailed("本机设备未注册", "当前账号缺少本机设备凭证，无法向打洞服务登记。", "请返回设备列表重新登录或刷新设备列表。");
            return;
        }

        IsConnecting = true;
        StatusText = "正在建立 P2P 直连…";
        HandleLog("[ui] 正在向打洞服务登记本机设备…");

        try
        {
            LanDirectOptions? lanOptions = BuildLanOptions(session);
            var negotiator = new ConnectionNegotiator(log: HandleLog, lan: lanOptions);
            var conn = await negotiator.ConnectAsync(
                session.DeviceId,
                session.DeviceSecret,
                _request.Device.DeviceId,
                _request.ConnectionPassword,
                ct).ConfigureAwait(true);

            if (_disposed || ct.IsCancellationRequested)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _connection = conn;
            _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, true);
            if (ConnectionTypeText == "连接中")
            {
                ConnectionTypeText = "已连接";
            }
            IsConnecting = false;
            IsConnected = true;
            StatusText = "已连接，等待视频流…";
            HandleLog($"[ui] ARQ 会话已建立，会话号 0x{conn.SessionId:X8}，开始协商视频流");

            _decoder = new MftH264Decoder(_settings.Current.HardwareAcceleration, HandleLog);
            _renderer = new RemoteVideoRenderer(() => VideoHwnd, OnFirstVideoFrame, OnRenderError);
            _controller = new RemoteSessionController(conn, _decoder, _renderer, HandleLog);

            _runTask = Task.Run(async () =>
            {
                try
                {
                    await _controller.RunAsync(ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        OnUi(() => OnSessionEnded("会话已结束", "被控端已断开连接或视频流已结束。", "可点击「重试」重新连接，或返回设备列表。"));
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        OnUi(() => OnSessionEnded("会话异常", ex.Message, "视频流传输中断，可尝试重试。"));
                    }
                }
            }, CancellationToken.None);

            _monitorTask = MonitorAsync(ct);
            RestartHideTimer();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                HandleConnectError(ex);
            }
        }
    }

    private LanDirectOptions? BuildLanOptions(AccountSession session)
    {
        var settings = _settings.Current;
        LanNetworkProfileKind profile = LanNetworkProfile.Detect();
        bool autoDefault = LanNetworkProfile.IsLanEnabledByDefault(profile);
        bool enabled = settings.LanMode switch
        {
            "on" => true,
            "off" => false,
            _ => autoDefault,
        };
        if (!enabled)
        {
            HandleLog($"[ui] LAN 直连已关闭（网络位置={profile}，模式={settings.LanMode}）");
            return null;
        }
        LanIdentity? identity = _auth.LanIdentity;
        if (identity is null || identity.DeviceId != session.DeviceId)
        {
            HandleLog("[ui] 本机 LAN Ed25519 身份不可用，本次仅使用 WAN 路径");
            return null;
        }
        HandleLog($"[ui] LAN 直连已启用（网络位置={profile}，UDP {LanConstants.DefaultPort}，准入={settings.LanAdmissionPolicy}）");
        return new LanDirectOptions
        {
            Enabled = true,
            Port = LanConstants.DefaultPort,
            AdmissionPolicy = LanAdmissionPolicyNames.Parse(settings.LanAdmissionPolicy),
            Identity = identity,
            TrustStore = LanTrustStore.Shared,
            Cache = LanPeerCache.Shared,
            AccountToken = session.Token,
            DeviceName = Environment.MachineName,
        };
    }

    private async Task RetryAsync()
    {
        if (IsConnecting)
        {
            return;
        }
        await CleanupSessionAsync().ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }
        await StartCoreAsync().ConfigureAwait(true);
    }

    private void ResetTransientState()
    {
        IsFailed = false;
        IsConnecting = false;
        IsConnected = false;
        HasVideoFrame = false;
        ShowVideoSurface = false;
        ErrorTitle = string.Empty;
        ErrorMessage = string.Empty;
        ErrorHint = string.Empty;
        RenderErrorText = string.Empty;
        ConnectionTypeText = "连接中";
        LatencyText = "-- ms";
        NetworkFpsText = $"{Fps} fps";
        ResolutionChipText = "—";
        HostEncoderText = string.Empty;
        _hostWidth = 0;
        _hostHeight = 0;
        _monitorOff = false;
        _virtualDisplayOn = false;
        _displayStateSynced = false;
        OnPropertyChanged(nameof(MonitorOffOn));
        OnPropertyChanged(nameof(VirtualDisplayOn));
        IsPlaceholderOpen = false;
        IsControlCenterOpen = false;
        ActiveSubmenu = string.Empty;
        IsChromeVisible = true;
        NotifyDisplayChanged();
        NotifyConnectionFlags();
        OnPropertyChanged(nameof(ResolutionHeaderText));
        OnPropertyChanged(nameof(DisplaySummary));
    }

    private void HandleConnectError(Exception ex)
    {
        string title;
        string message;
        string hint;

        switch (ex)
        {
            case ConnectionAuthorizationException authEx:
                (title, message, hint) = authEx.Failure switch
                {
                    ConnectionAuthorizationFailure.PasswordRequired => (
                        "需要连接密码",
                        "该设备属于其他账号，请输入对方设备的连接密码。",
                        "返回设备列表，点击「设备码连接」输入 9 位设备码与密码后重试。"),
                    ConnectionAuthorizationFailure.InvalidCredentials => (
                        "设备码或密码错误",
                        authEx.Message,
                        "请确认对方设备的 9 位设备码与连接密码；连续失败 5 次会锁定 5 分钟。"),
                    ConnectionAuthorizationFailure.RateLimited => (
                        "尝试过于频繁",
                        authEx.Message,
                        authEx.RetryAfterSeconds is int sec ? $"请在约 {sec} 秒后重试。" : "请稍后再试。"),
                    ConnectionAuthorizationFailure.Rejected => (
                        "授权被拒绝",
                        authEx.Message,
                        "请重新输入设备码与密码取票，或确认对方未重置连接密码。"),
                    _ => (
                        "授权服务不可用",
                        authEx.Message,
                        "请检查网络是否能访问认证服务后重试。"),
                };
                break;
            case LanSecurityException lanSecEx:
                title = "局域网设备校验失败";
                message = lanSecEx.Message;
                hint = "目标设备 Ed25519 公钥与本机固定值不一致（可能被冒充或设备已重装）；不会回退 WAN/中继，请确认目标设备后清理本机 LAN 信任再重试。";
                break;
            case LanRejectedException lanRejEx:
                title = lanRejEx.Reason == "busy" ? "被控端正忙" : "局域网连接被拒绝";
                message = lanRejEx.Message;
                hint = "按策略，LAN 被拒/忙不会回退 WAN/中继；请稍后重试或检查双方 LAN 准入策略与凭据。";
                break;
            case LanConnectException lanEx:
                title = "局域网连接失败";
                message = lanEx.Message;
                hint = "请检查局域网发现端口 UDP 47820 与防火墙（仅专用网络放行）。";
                break;
            case PunchException punchEx:
                title = "无法建立连接";
                message = punchEx.Message;
                hint = "请确认对方设备在线并运行 P2PRemote；同账号免密或跨账号设备码+密码授权后均可发起。";
                _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, false);
                break;
            case TimeoutException:
                title = "连接超时";
                message = ex.Message;
                hint = "被控端可能未上线或网络不可达；将自动尝试打洞并回退中继，请稍后重试。";
                _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, false);
                break;
            case HttpRequestException or SocketException:
                title = "网络不可达";
                message = ex.Message;
                hint = "无法访问 P2PRemote 服务端，请检查本机网络与防火墙。";
                _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, false);
                break;
            default:
                title = "连接失败";
                message = ex.Message;
                hint = "请确认被控端在线，并检查网络与打洞/中继服务状态。";
                _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, false);
                break;
        }

        HandleLog($"[错误] {ex.GetType().Name}: {ex.Message}");
        SetFailed(title, message, hint);
    }

    private void OnSessionEnded(string title, string message, string hint)
    {
        if (_disposed)
        {
            return;
        }
        IsConnected = false;
        HasVideoFrame = false;
        ShowVideoSurface = false;
        _monitorOff = false;
        _virtualDisplayOn = false;
        OnPropertyChanged(nameof(MonitorOffOn));
        OnPropertyChanged(nameof(VirtualDisplayOn));
        SetFailed(title, message, hint);
    }

    private void SetFailed(string title, string message, string hint)
    {
        IsConnecting = false;
        IsConnected = false;
        IsFailed = true;
        HasVideoFrame = false;
        ShowVideoSurface = false;
        ErrorTitle = title;
        ErrorMessage = message;
        ErrorHint = hint;
        StatusText = title;
        IsChromeVisible = true;
        _hideTimer.Stop();
        NotifyConnectionFlags();
    }

    private void OnFirstVideoFrame(int width, int height)
    {
        OnUi(() =>
        {
            if (_disposed)
            {
                return;
            }
            _hostWidth = width;
            _hostHeight = height;
            HasVideoFrame = true;
            ShowVideoSurface = true;
            StatusText = "已连接";
            ResolutionChipText = $"{width}×{height}";
            NotifyDisplayChanged();
            OnPropertyChanged(nameof(ResolutionHeaderText));
            OnPropertyChanged(nameof(DisplaySummary));
        });
    }

    private void OnRenderError(string message)
    {
        OnUi(() =>
        {
            if (_disposed)
            {
                return;
            }
            RenderErrorText = message;
            HasVideoFrame = false;
            ShowVideoSurface = false;
            StatusText = "视频渲染不可用";
            HandleLog($"[渲染] D3D11 视频表面初始化/渲染失败: {message}");
            _toast.Show($"视频渲染不可用：{message}", ToastKind.Error, 3600);
        });
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            var conn = _connection;
            var renderer = _renderer;
            var controller = _controller;
            if (conn is null)
            {
                continue;
            }
            double rtt = 0;
            try
            {
                rtt = conn.Stats.RttMs;
            }
            catch
            {
            }
            double fps = renderer?.CurrentFps ?? 0;
            var hello = controller?.HostHello;
            OnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }
                if (rtt > 0.1 && double.IsFinite(rtt))
                {
                    LatencyText = $"{rtt:F0} ms";
                }
                if (fps > 0.5)
                {
                    NetworkFpsText = $"{fps:F0} fps";
                }
                if (hello is not null)
                {
                    if (!HasVideoFrame && hello.Width > 0 && hello.Height > 0)
                    {
                        ResolutionChipText = $"{hello.Width}×{hello.Height}";
                        _hostWidth = hello.Width.Value;
                        _hostHeight = hello.Height.Value;
                    }
                    if (!string.IsNullOrEmpty(hello.Encoder))
                    {
                        HostEncoderText = $"{hello.Encoder}{(hello.Hardware == true ? " · 硬件" : " · 软件")}";
                    }
                }
                if (!_displayStateSynced && controller?.HostDisplayState is { } hostDisplay)
                {
                    _displayStateSynced = true;
                    _monitorOff = hostDisplay.MonitorOff;
                    _virtualDisplayOn = hostDisplay.VirtualDisplayActive;
                    OnPropertyChanged(nameof(MonitorOffOn));
                    OnPropertyChanged(nameof(VirtualDisplayOn));
                }
            });
        }
    }

    private void HandleLog(string message)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss");
        OnUi(() =>
        {
            if (_disposed)
            {
                return;
            }
            Logs.Add($"{timestamp} {message}");
            if (Logs.Count > 200)
            {
                Logs.RemoveAt(0);
            }
            if (message.Contains("LAN 直连成功", StringComparison.Ordinal))
            {
                ConnectionTypeText = "局域网直连";
            }
            else if (message.Contains("打洞成功", StringComparison.Ordinal) || message.Contains("建立直连 ARQ", StringComparison.Ordinal))
            {
                ConnectionTypeText = "P2P 直连";
            }
            else if (message.Contains("回退中继", StringComparison.Ordinal) || message.Contains("使用中继", StringComparison.Ordinal) || message.Contains("中继会话就绪", StringComparison.Ordinal))
            {
                ConnectionTypeText = "中继转发";
            }
        });
    }

    // ===== 工具栏交互 =====
    private void ToggleControlCenter()
    {
        if (IsControlCenterOpen)
        {
            IsControlCenterOpen = false;
            return;
        }
        IsControlCenterOpen = true;
        if (string.IsNullOrEmpty(ActiveSubmenu))
        {
            ActiveSubmenu = "quality";
        }
        KeepChromeAlive();
    }

    private void TogglePin()
    {
        IsPinned = !IsPinned;
        _toast.Show(IsPinned ? "已固定工具栏，不再自动隐藏" : "已取消固定，工具栏将在 2.2 秒后自动隐藏", ToastKind.Info, 2000);
        if (!IsPinned)
        {
            RestartHideTimer();
        }
    }

    private void ToggleFullscreen()
    {
        IsFullscreen = !IsFullscreen;
        RequestToggleFullscreen?.Invoke(IsFullscreen);
        RestartHideTimer();
    }

    private void SetMode(bool viewOnly)
    {
        if (IsViewOnly == viewOnly)
        {
            return;
        }
        IsViewOnly = viewOnly;
        if (viewOnly)
        {
            IsControlCenterOpen = false;
            _toast.Show("已切换为仅观看模式（只读，控制类操作将被拒绝）", ToastKind.Info, 2400);
        }
        else
        {
            _toast.Show("已切换为鼠标控制模式（输入注入后端尚未接入 TODO）", ToastKind.Info, 2600);
        }
    }

    private void ShowPlaceholder(string title, string description)
    {
        PlaceholderTitle = title;
        PlaceholderDescription = description;
        IsPlaceholderOpen = true;
        IsControlCenterOpen = false;
        KeepChromeAlive();
    }

    public void ShowChrome()
    {
        if (!IsChromeVisible)
        {
            IsChromeVisible = true;
        }
        RestartHideTimer();
    }

    public void KeepChromeAlive()
    {
        if (IsChromeVisible)
        {
            RestartHideTimer();
        }
    }

    private void RestartHideTimer()
    {
        _hideTimer.Stop();
        if (IsConnected && !IsFailed)
        {
            _hideTimer.Start();
        }
    }

    private void OnHideTimerTick()
    {
        _hideTimer.Stop();
        if (_disposed)
        {
            return;
        }
        if (IsPinned || IsControlCenterOpen || IsPlaceholderOpen || !IsConnected || IsFailed)
        {
            if (IsConnected && !IsFailed && !IsPinned && !IsControlCenterOpen && !IsPlaceholderOpen)
            {
                return;
            }
            if (IsConnected && !IsFailed)
            {
                _hideTimer.Start();
            }
            return;
        }
        IsControlCenterOpen = false;
        ActiveSubmenu = string.Empty;
        IsChromeVisible = false;
    }

    private void NotifyConnectionFlags()
    {
        OnPropertyChanged(nameof(ShowConnectingOverlay));
        OnPropertyChanged(nameof(ShowWaitingVideoOverlay));
        OnPropertyChanged(nameof(ShowFailedOverlay));
        OnPropertyChanged(nameof(ShowRenderError));
        OnPropertyChanged(nameof(ShowBackdrop));
        OnPropertyChanged(nameof(HasVideoFrame));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsFailed));
    }

    private void NotifyDisplayChanged()
    {
        OnPropertyChanged(nameof(Is4K));
        OnPropertyChanged(nameof(Is120Enabled));
        OnPropertyChanged(nameof(ShowFpsWarning));
        OnPropertyChanged(nameof(ResolutionHeaderText));
        OnPropertyChanged(nameof(DisplaySummary));
        OnPropertyChanged(nameof(ScaleFactor));
        OnPropertyChanged(nameof(ScaleHeaderText));
        OnPropertyChanged(nameof(FpsHeaderText));
        OnPropertyChanged(nameof(QualityHeaderText));
        OnPropertyChanged(nameof(QualitySummary));
        OnPropertyChanged(nameof(FpsChipText));
        OnPropertyChanged(nameof(NetworkFpsText));
    }

    private void NotifySubmenuHeaders()
    {
        OnPropertyChanged(nameof(ResolutionHeaderText));
        OnPropertyChanged(nameof(ScaleHeaderText));
        OnPropertyChanged(nameof(FpsHeaderText));
        OnPropertyChanged(nameof(QualityHeaderText));
        OnPropertyChanged(nameof(DisplaySummary));
        OnPropertyChanged(nameof(QualitySummary));
        OnPropertyChanged(nameof(SoundSummary));
        OnPropertyChanged(nameof(SecuritySummary));
        OnPropertyChanged(nameof(PeripheralSummary));
        OnPropertyChanged(nameof(ToolsSummary));
        OnPropertyChanged(nameof(MoreSummary));
    }

    private void NotifyDerived()
    {
        NotifyConnectionFlags();
        NotifyDisplayChanged();
        NotifySubmenuHeaders();
        OnPropertyChanged(nameof(ShowNetworkCapsule));
        OnPropertyChanged(nameof(ShowSessionCapsule));
        OnPropertyChanged(nameof(SessionCapsuleText));
        OnPropertyChanged(nameof(DisconnectText));
        OnPropertyChanged(nameof(ModeShortLabel));
        OnPropertyChanged(nameof(ModeStatusText));
        OnPropertyChanged(nameof(IsControlMode));
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    private async Task CleanupSessionAsync()
    {
        _hideTimer.Stop();
        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
        var runTask = _runTask;
        var monitorTask = _monitorTask;
        _runTask = null;
        _monitorTask = null;
        if (runTask is not null)
        {
            try
            {
                await runTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (monitorTask is not null)
        {
            try
            {
                await monitorTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        try
        {
            _renderer?.Dispose();
        }
        catch
        {
        }
        _renderer = null;
        try
        {
            if (_decoder is not null)
            {
                await _decoder.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
        _decoder = null;
        try
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
        _connection = null;
        _controller = null;
        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _hideTimer.Stop();
        await CleanupSessionAsync().ConfigureAwait(false);
    }
}
