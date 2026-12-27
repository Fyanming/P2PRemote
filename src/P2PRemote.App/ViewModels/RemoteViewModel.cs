using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Crypto;
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
using P2PRemote.Session.PortMapping;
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

    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();

    private readonly RemoteRequest _request;
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _waitTimer;
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);

    private CancellationTokenSource? _cts;
    private ArqConnection? _connection;
    private MftH264Decoder? _decoder;
    private RemoteVideoRenderer? _renderer;
    private RemoteSessionController? _controller;
    private Task? _runTask;
    private Task? _monitorTask;
    private FirstFrameWaitStateMachine? _waitMachine;
    private FirstFrameWaitState? _lastPublishedWaitState;
    private int _attemptId;
    private bool _retryInProgress;
    private bool _started;
    private bool _disposed;

    // 功能模块（信道 3 剪贴板 / 信道 5 文件传输 / 信道 7 端口映射）
    private bool _sameAccount = true;
    private ClipboardSession? _clipboardSession;
    private ClipboardSyncService? _clipboardSync;
    private Task? _clipboardRunTask;
    private bool _clipboardSyncEnabled;
    private FileTransferClient? _fileClient;
    private Task? _fileRunTask;
    private CancellationTokenSource? _fileCts;
    private PortMappingClient? _portClient;
    private Task? _portRunTask;
    private bool _isFileTransferOpen;
    private string _fileRemotePath = string.Empty;
    private string _fileTransferStatusText = "选择远端文件下载，或上传本地文件/目录";
    private double _fileTransferProgress;
    private bool _isFileTransferBusy;
    private RemoteFileEntryModel? _selectedFileEntry;
    private bool _isPortMapOpen;
    private string _newMapLocalPort = string.Empty;
    private string _newMapTargetHost = "127.0.0.1";
    private string _newMapTargetPort = string.Empty;
    private bool _newMapNonLoopbackAuth;
    private string _portMapMessage = string.Empty;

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
    private string _networkBitrateText = "-- Mbps";
    private string _bitrateChipText = "-- Mbps";
    private string _linkPolicyNoticeText = string.Empty;
    private bool _showLinkPolicyNotice;
    private ConnectionPath _connectionPath = ConnectionPath.Unknown;
    private bool _isRelayPath;
    private int _targetBitrateKbps;
    private long _lastReceivedBytes;
    private long _lastReceivedTick;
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

    // 输入注入（信道 2）
    private InputController? _inputController;
    private Task? _inputRunTask;
    private bool _isInputPaused;
    private bool _sendShortcuts = true;
    private bool _isShortcutsOpen;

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
        _waitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _waitTimer.Tick += (_, _) => OnWaitTimerTick();

        Wait = new FirstFrameWaitViewModel(
            DeviceName,
            DeviceCodeText,
            DeviceInitial,
            BackdropWallpaperUri,
            ContinueWaiting,
            RetryAsync,
            CancelWaiting);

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
        RetryCommand = new AsyncRelayCommand(RetryAsync, () => !IsConnecting && !_retryInProgress);
        SetControlModeCommand = new RelayCommand(() => SetMode(viewOnly: false));
        SetViewModeCommand = new RelayCommand(() => SetMode(viewOnly: true));
        TogglePauseControlCommand = new RelayCommand(TogglePauseControl);
        OpenFileTransferCommand = new AsyncRelayCommand(OpenFileTransferAsync);
        OpenTerminalCommand = new RelayCommand(() => ShowPlaceholder(
            "远程命令行",
            "shell 消息类型与被控端 agent 执行/回传 stdout 尚未接入；当前为入口占位（TODO），不会在受控端执行命令。"));
        OpenPortMapCommand = new AsyncRelayCommand(OpenPortMapAsync);
        CaptureScreenCommand = new RelayCommand(() => ShowPlaceholder(
            "截取远程屏幕",
            "当前版本未保留可导出的 RGB 帧缓冲，截屏保存尚未接入（TODO）；已建立的视频流不受影响。"));
        ConfigureShortcutsCommand = new RelayCommand(OpenShortcuts);
        CloseShortcutsCommand = new RelayCommand(() => IsShortcutsOpen = false);
        ClosePlaceholderCommand = new RelayCommand(() => IsPlaceholderOpen = false);

        // 文件传输面板命令（信道 5）
        FileRefreshCommand = new AsyncRelayCommand(() => RefreshFileListAsync(FileRemotePath));
        FileGoCommand = new AsyncRelayCommand(() => RefreshFileListAsync(FileRemotePath));
        FileGoUpCommand = new AsyncRelayCommand(FileGoUpAsync);
        FileOpenEntryCommand = new AsyncRelayCommand(p => OpenFileEntryAsync(p as RemoteFileEntryModel ?? SelectedFileEntry));
        FileDownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync, () => !IsFileTransferBusy);
        FileUploadFilesCommand = new AsyncRelayCommand(() => UploadFromDialogAsync(folder: false), () => !IsFileTransferBusy);
        FileUploadFolderCommand = new AsyncRelayCommand(() => UploadFromDialogAsync(folder: true), () => !IsFileTransferBusy);
        FileCancelCommand = new RelayCommand(CancelFileTransfer);
        CloseFileTransferCommand = new RelayCommand(CloseFileTransfer);

        // 端口映射面板命令（信道 7）
        RefreshPortMapsCommand = new RelayCommand(RefreshPortMappings);
        AddPortMappingCommand = new AsyncRelayCommand(AddPortMappingAsync);
        TogglePortMappingCommand = new AsyncRelayCommand(p => TogglePortMappingAsync(p as PortMappingRow));
        DeletePortMappingCommand = new AsyncRelayCommand(p => DeletePortMappingAsync(p as PortMappingRow));
        ClosePortMapCommand = new RelayCommand(() => IsPortMapOpen = false);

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
    public FirstFrameWaitViewModel Wait { get; }
    public string DeviceName => string.IsNullOrWhiteSpace(_request.Device.DisplayName)
        ? $"设备 {DeviceCodeSuffix}"
        : _request.Device.DisplayName;
    public string DeviceInitial => string.IsNullOrEmpty(DeviceName) ? "P" : DeviceName[..1];
    private string DeviceCodeSuffix
    {
        get
        {
            string digits = new(_request.Device.DeviceId.Where(char.IsDigit).ToArray());
            if (digits.Length >= 4)
            {
                return digits[^4..];
            }
            return string.IsNullOrEmpty(_request.Device.DeviceId) ? "----" : _request.Device.DeviceId;
        }
    }
    public string DeviceCodeText => DeviceModel.FormatDeviceCode(_request.Device.DeviceId);
    public string FailureContextText => $"目标设备码：{DeviceCodeText}   ·   本机：{SessionUser}";
    public bool IsAssist => _request.IsAssist;
    public bool HasBackdropWallpaper => !string.IsNullOrEmpty(_request.Device.WallpaperUri) && !_request.IsAssist;
    public string? BackdropWallpaperUri => _request.IsAssist ? null : _request.Device.WallpaperUri;
    public string SessionUser => _auth.Session?.Username ?? "本机";
    public string ModeShortLabel => IsViewOnly ? "仅观看" : IsInputPaused ? "控制已暂停" : "鼠标控制";
    public string SessionCapsuleText => $"{SessionUser} · {ModeShortLabel}";
    public string DisconnectText => IsViewOnly ? "结束观看" : "断开";
    public string ModeStatusText => IsViewOnly ? "仅观看 · 只读模式" : IsInputPaused ? "鼠标控制 · 已暂停" : "鼠标控制 · 输入已开启";

    public bool IsInputPaused => _isInputPaused;
    public bool IsStreaming => _waitMachine?.State == FirstFrameWaitState.Streaming;
    public bool IsWaitActive => _waitMachine is { IsOverlayVisible: true };
    public bool IsTimedOut => _waitMachine?.State == FirstFrameWaitState.TimedOut;
    public bool IsRetrying => _retryInProgress;
    public bool CanPauseControl => IsConnected && !IsFailed && IsControlMode;
    public bool CanSendInput => IsConnected && !IsFailed && IsControlMode && !IsInputPaused
        && _inputController is not null && HasVideoFrame && IsStreaming;
    public bool IsInputActive => CanSendInput;

    public string PauseControlText => IsInputPaused ? "恢复控制" : "暂停控制";

    public string InputStatusText
    {
        get
        {
            if (!IsConnected || IsFailed)
            {
                return "未连接";
            }
            if (IsViewOnly)
            {
                return "仅观看";
            }
            if (IsInputPaused)
            {
                return "已暂停";
            }
            return _inputController is null ? "等待连接" : "控制中";
        }
    }

    public string InputStatusTooltip
    {
        get
        {
            if (!IsConnected || IsFailed)
            {
                return "未建立远控连接";
            }
            if (IsViewOnly)
            {
                return "仅观看模式：不发送键盘鼠标事件（信道 2 输入已禁用）";
            }
            if (IsInputPaused)
            {
                return "控制已暂停：已释放按下的键鼠，点击「恢复控制」继续注入";
            }
            return _inputController is null ? "等待控制信道就绪" : "控制中：键盘鼠标经 ARQ 信道 2 注入被控端";
        }
    }

    public ObservableCollection<string> Logs { get; } = new();
    public ObservableCollection<RemoteFileEntryModel> FileEntries { get; } = new();
    public ObservableCollection<PortMappingRow> PortMappings { get; } = new();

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
    public RelayCommand TogglePauseControlCommand { get; }
    public AsyncRelayCommand OpenFileTransferCommand { get; }
    public RelayCommand OpenTerminalCommand { get; }
    public AsyncRelayCommand OpenPortMapCommand { get; }
    public RelayCommand CaptureScreenCommand { get; }
    public RelayCommand ConfigureShortcutsCommand { get; }
    public RelayCommand CloseShortcutsCommand { get; }
    public RelayCommand ClosePlaceholderCommand { get; }
    public AsyncRelayCommand FileRefreshCommand { get; }
    public AsyncRelayCommand FileGoCommand { get; }
    public AsyncRelayCommand FileGoUpCommand { get; }
    public AsyncRelayCommand FileOpenEntryCommand { get; }
    public AsyncRelayCommand FileDownloadSelectedCommand { get; }
    public AsyncRelayCommand FileUploadFilesCommand { get; }
    public AsyncRelayCommand FileUploadFolderCommand { get; }
    public RelayCommand FileCancelCommand { get; }
    public RelayCommand CloseFileTransferCommand { get; }
    public RelayCommand RefreshPortMapsCommand { get; }
    public AsyncRelayCommand AddPortMappingCommand { get; }
    public AsyncRelayCommand TogglePortMappingCommand { get; }
    public AsyncRelayCommand DeletePortMappingCommand { get; }
    public RelayCommand ClosePortMapCommand { get; }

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
                UpdateInputGate();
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
                UpdateInputGate();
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
                UpdateInputGate();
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
    public bool ShowFailedOverlay => IsFailed && string.IsNullOrEmpty(RenderErrorText);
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

    public string NetworkBitrateText
    {
        get => _networkBitrateText;
        private set => SetProperty(ref _networkBitrateText, value);
    }

    public string BitrateChipText
    {
        get => _bitrateChipText;
        private set => SetProperty(ref _bitrateChipText, value);
    }

    public string LinkPolicyNoticeText
    {
        get => _linkPolicyNoticeText;
        private set => SetProperty(ref _linkPolicyNoticeText, value);
    }

    public bool ShowLinkPolicyNotice
    {
        get => _showLinkPolicyNotice;
        private set => SetProperty(ref _showLinkPolicyNotice, value);
    }

    public bool IsRelayPath
    {
        get => _isRelayPath;
        private set => SetProperty(ref _isRelayPath, value);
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
                UpdateInputGate();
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

    // ===== 文件传输面板（信道 5） =====
    public bool IsFileTransferOpen
    {
        get => _isFileTransferOpen;
        set => SetProperty(ref _isFileTransferOpen, value);
    }

    public string FileRemotePath
    {
        get => _fileRemotePath;
        set => SetProperty(ref _fileRemotePath, value ?? string.Empty);
    }

    public string FileTransferStatusText
    {
        get => _fileTransferStatusText;
        private set => SetProperty(ref _fileTransferStatusText, value);
    }

    public double FileTransferProgress
    {
        get => _fileTransferProgress;
        private set => SetProperty(ref _fileTransferProgress, value);
    }

    public bool IsFileTransferBusy
    {
        get => _isFileTransferBusy;
        private set
        {
            if (SetProperty(ref _isFileTransferBusy, value))
            {
                FileDownloadSelectedCommand.RaiseCanExecuteChanged();
                FileUploadFilesCommand.RaiseCanExecuteChanged();
                FileUploadFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public RemoteFileEntryModel? SelectedFileEntry
    {
        get => _selectedFileEntry;
        set => SetProperty(ref _selectedFileEntry, value);
    }

    // ===== 端口映射面板（信道 7） =====
    public bool IsPortMapOpen
    {
        get => _isPortMapOpen;
        set => SetProperty(ref _isPortMapOpen, value);
    }

    public string NewMapLocalPort
    {
        get => _newMapLocalPort;
        set => SetProperty(ref _newMapLocalPort, value ?? string.Empty);
    }

    public string NewMapTargetHost
    {
        get => _newMapTargetHost;
        set => SetProperty(ref _newMapTargetHost, value ?? string.Empty);
    }

    public string NewMapTargetPort
    {
        get => _newMapTargetPort;
        set => SetProperty(ref _newMapTargetPort, value ?? string.Empty);
    }

    public bool NewMapNonLoopbackAuth
    {
        get => _newMapNonLoopbackAuth;
        set => SetProperty(ref _newMapNonLoopbackAuth, value);
    }

    public string PortMapMessage
    {
        get => _portMapMessage;
        private set => SetProperty(ref _portMapMessage, value);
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
        var selected = Resolutions[index];
        int selectedHz = index == 3 ? Math.Min(Fps, 60) : Fps;
        if (index != 0 && IsRelayPath && (selected.Width > VideoStreamPolicy.RelayMaxWidth || selected.Height > VideoStreamPolicy.RelayMaxHeight || selectedHz > VideoStreamPolicy.RelayMaxFps))
        {
            string capNotice = $"当前为 Relay 中继低带宽档：上限 2560×1600@60，初始 {VideoStreamPolicy.RelayInitialWidth}×{VideoStreamPolicy.RelayInitialHeight}@{VideoStreamPolicy.RelayInitialFps} / {RelayAdaptiveBitrateController.RelayInitialBitrateKbps} kbps；{selected.Width}×{selected.Height}@{selectedHz} 请求将显式降级（不静默）";
            OnUi(() =>
            {
                LinkPolicyNoticeText = capNotice;
                ShowLinkPolicyNotice = true;
                _toast.Show(capNotice, ToastKind.Warning, 3600);
            });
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
                result = await controller.SetDisplayModeAsync(selected.Width, selected.Height, selectedHz).ConfigureAwait(true);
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
                    if (result.Degraded == true)
                    {
                        string notice = result.Message ?? $"当前链路已显式降级为 {result.Display.Width}×{result.Display.Height}@{result.Display.RefreshHz}";
                        LinkPolicyNoticeText = notice;
                        ShowLinkPolicyNotice = true;
                        _toast.Show($"已降级：{notice}", ToastKind.Warning, 4200);
                    }
                    else
                    {
                        _toast.Show($"被控端显示已应用并回执：{result.Display.Width}×{result.Display.Height}@{result.Display.RefreshHz}Hz（临时模式，断开自动恢复）", ToastKind.Success, 3200);
                    }
                }
                else
                {
                    string err = result.ErrorText ?? "未知错误";
                    if (!string.IsNullOrEmpty(result.Message))
                    {
                        err += " · " + result.Message;
                        LinkPolicyNoticeText = result.Message!;
                        ShowLinkPolicyNotice = true;
                    }
                    _toast.Show($"被控端应用分辨率失败：{err}", ToastKind.Warning, 4200);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() => _toast.Show($"分辨率请求失败：{ex.Message}", ToastKind.Warning, 3200));
        }
    }

    private void ApplyVideoPolicy(int attemptId, ControlMessage policy)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        if (policy.Width is > 0 && policy.Height is > 0)
        {
            _hostWidth = policy.Width.Value;
            _hostHeight = policy.Height.Value;
            ResolutionChipText = $"{policy.Width}×{policy.Height}";
        }
        if (policy.BitrateKbps is > 0)
        {
            _targetBitrateKbps = policy.BitrateKbps.Value;
        }
        bool relay = string.Equals(policy.Path, "relay", StringComparison.OrdinalIgnoreCase) || IsRelayPath;
        if (relay)
        {
            IsRelayPath = true;
        }
        string summary = relay
            ? $"Relay 中继低带宽档 · 上限 2560×1600@60 · 实际 {policy.Width ?? _hostWidth}×{policy.Height ?? _hostHeight}@{policy.Fps ?? Fps} · 目标 {(policy.BitrateKbps ?? _targetBitrateKbps)} kbps"
            : $"直连 · 实际 {policy.Width ?? _hostWidth}×{policy.Height ?? _hostHeight}@{policy.Fps ?? Fps}";
        if (policy.Degraded == true)
        {
            LinkPolicyNoticeText = string.IsNullOrEmpty(policy.Message)
                ? $"{summary} · 已降级：{policy.Reason ?? "超过链路策略上限"}"
                : policy.Message!;
            ShowLinkPolicyNotice = true;
        }
        else if (relay)
        {
            LinkPolicyNoticeText = string.IsNullOrEmpty(policy.Message) ? summary : policy.Message!;
            ShowLinkPolicyNotice = true;
        }
        else if (ShowLinkPolicyNotice && policy.Degraded != true && string.IsNullOrEmpty(policy.Message))
        {
            ShowLinkPolicyNotice = false;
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
            var controller = _controller;
            if (controller is not null && IsConnected)
            {
                _ = controller.SetVideoFpsAsync(_fps).ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        OnUi(() => _toast.Show($"帧率调整请求失败：{t.Exception?.GetBaseException().Message}", ToastKind.Warning, 3000));
                    }
                    else
                    {
                        OnUi(() => _toast.Show($"帧率请求已发送：{_fps} fps（被控端按路径上限生效并回执）", ToastKind.Info, 2400));
                    }
                }, TaskScheduler.Default);
            }
            else
            {
                _toast.Show($"帧率上限：{_fps} fps（连接建立后生效）", ToastKind.Info, 2400);
            }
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
    public string SecuritySummary => ClipboardSync ? "剪贴板同步已开启" : "本次会话";
    public string PeripheralSummary => _sendShortcuts ? "信道 2 · 快捷键已转发" : "信道 2 · 快捷键不转发";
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
        get => _clipboardSyncEnabled;
        set
        {
            if (value == _clipboardSyncEnabled)
            {
                return;
            }
            if (value)
            {
                if (!IsConnected || _clipboardSession is null)
                {
                    _toast.Show("剪贴板同步需先建立远控连接（信道 3）", ToastKind.Info, 2400);
                    OnPropertyChanged();
                    return;
                }
                if (!_settings.Current.ClipboardSyncEnabled)
                {
                    _toast.Show("已在设置中关闭剪贴板同步，请先在设置页开启", ToastKind.Info, 2600);
                    OnPropertyChanged();
                    return;
                }
                if (ResolveClipboardPolicy() == ClipboardHostPolicy.Off)
                {
                    _toast.Show("设置页的剪贴板接收策略为「关闭」，无法开启同步", ToastKind.Info, 2600);
                    OnPropertyChanged();
                    return;
                }
            }
            SetClipboardSyncState(value);
            _toast.Show(value
                ? "剪贴板同步已开启（信道 3；敏感内容默认不自动发送）"
                : "剪贴板同步已关闭", ToastKind.Info, 2400);
        }
    }

    public bool SendShortcuts
    {
        get => _sendShortcuts;
        set
        {
            if (_sendShortcuts == value)
            {
                return;
            }
            _sendShortcuts = value;
            if (_inputController is not null)
            {
                _inputController.AllowShortcuts = value;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(PeripheralSummary));
        }
    }

    public bool IsShortcutsOpen
    {
        get => _isShortcutsOpen;
        set => SetProperty(ref _isShortcutsOpen, value);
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

    private static TimeSpan Now() => Stopwatch.GetElapsedTime(ClockOrigin);

    private int BeginAttempt(string initialDetail)
    {
        int attemptId = Interlocked.Increment(ref _attemptId);
        var machine = new FirstFrameWaitStateMachine();
        machine.Start(Now(), initialDetail);
        _waitMachine = machine;
        _waitTimer.Start();
        PublishWaitState(attemptId);
        return attemptId;
    }

    private bool IsAttemptCurrent(int attemptId) => !_disposed && attemptId == _attemptId;

    private async Task StartCoreAsync(bool reuseAttempt = false)
    {
        if (_disposed)
        {
            return;
        }
        int attemptId;
        if (!reuseAttempt)
        {
            ResetTransientState();
            attemptId = BeginAttempt("正在准备连接…");
        }
        else
        {
            attemptId = _attemptId;
        }
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        var session = _auth.Session;
        if (session is null || string.IsNullOrEmpty(session.DeviceId) || string.IsNullOrEmpty(session.DeviceSecret))
        {
            const string title = "本机设备未注册";
            const string message = "当前账号缺少本机设备凭证，无法向打洞服务登记。";
            const string hint = "请返回设备列表重新登录或刷新设备列表。";
            FailWaitAttempt(attemptId, title, message, hint);
            SetFailed(title, message, hint);
            return;
        }

        IsConnecting = true;
        StatusText = "正在准备连接";
        HandleLog("[ui] 正在向打洞服务登记本机设备…");

        try
        {
            LanDirectOptions? lanOptions = BuildLanOptions(session);
            int capturedAttempt = attemptId;
            // NEW-R5-01：WAN 连接必须携带本机 E2E 设备身份并先登记公钥到 Auth，
            // 否则 Punch offer e2e=false，RequireE2E fail-closed 拒绝（WPF 远控 502/PEER_E2E_UNAVAILABLE）。
            DeviceIdentity identity;
            try
            {
                identity = await _auth.EnsureDeviceIdentityAsync(ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"设备身份公钥登记失败，无法建立加密远控连接：{ex.Message}", ex);
            }
            var negotiator = new ConnectionNegotiator(
                ServerEndpoints.Default,
                new TransportOptions(),
                HandleLog,
                identity,
                lan: lanOptions,
                onProgress: progress => OnUi(() => ApplyConnectionProgress(capturedAttempt, progress)));
            var conn = await negotiator.ConnectAsync(
                session.DeviceId,
                session.DeviceSecret,
                _request.Device.DeviceId,
                _request.ConnectionPassword,
                ct).ConfigureAwait(true);

            if (_disposed || ct.IsCancellationRequested || attemptId != _attemptId)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _connection = conn;
            _sameAccount = negotiator.LastSameOwner ?? !_request.IsAssist;
            ConnectionPath path = negotiator.LastPathKind != ConnectionPath.Unknown
                ? negotiator.LastPathKind
                : ConnectionPathExtensions.FromLastPath(negotiator.LastPath);
            _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, true);
            _connectionPath = path;
            IsRelayPath = path == ConnectionPath.Relay;
            if (IsRelayPath)
            {
                LinkPolicyNoticeText = $"Relay 中继低带宽档：上限 2560×1600@60，初始 {VideoStreamPolicy.RelayInitialWidth}×{VideoStreamPolicy.RelayInitialHeight}@{VideoStreamPolicy.RelayInitialFps} / {RelayAdaptiveBitrateController.RelayInitialBitrateKbps} kbps 自适应（{RelayAdaptiveBitrateController.RelayMinBitrateKbps}–{RelayAdaptiveBitrateController.RelayMaxBitrateKbps} kbps，帧率最低 {RelayAdaptiveBitrateController.RelayMinFps}fps/缩放最低 {RelayAdaptiveBitrateController.RelayMinScalePercent}%）；4K/超限请求将显式降级，首帧较慢可继续等待或重试";
                ShowLinkPolicyNotice = true;
            }
            else
            {
                ShowLinkPolicyNotice = false;
            }
            ConnectionTypeText = path.ToConnectionTypeText();
            AdvanceWaitState(capturedAttempt, machine =>
                machine.TransportConnected(path, _sameAccount, negotiator.LastAuthMode, Now()));
            IsConnecting = false;
            IsConnected = true;
            // 覆盖窗口完全不透明且位于原生子窗口之上：ARQ 建立后即预显示视频子窗口，
            // 使首帧 Present 面向可见 HWND，避免隐藏 HWND Present 后显示出现黑帧。
            ShowVideoSurface = true;
            StatusText = "已连接，等待视频流…";
            HandleLog($"[ui] ARQ 会话已建立，会话号 0x{conn.SessionId:X8}，开始协商视频流");
            StartFeatureModules(conn, session.DeviceId, ct);

            _inputController = new InputController(conn, InputSender.DefaultMoveIntervalMs, HandleLog)
            {
                AllowShortcuts = _sendShortcuts,
            };
            _inputRunTask = Task.Run(() => _inputController.RunAsync(ct), CancellationToken.None);
            UpdateInputGate();
            HandleLog("[ui] 输入信道就绪：信道 2（首帧呈现并淡出完成后启用键鼠注入）");

            _decoder = new MftH264Decoder(_settings.Current.HardwareAcceleration, HandleLog);
            var renderer = new RemoteVideoRenderer(
                () => VideoHwnd,
                (width, height) => OnFirstFramePresented(capturedAttempt, width, height),
                (width, height) => OnFrameSizeChanged(capturedAttempt, width, height),
                message => OnRenderError(capturedAttempt, message));
            _renderer = renderer;
            var controller = new RemoteSessionController(
                conn,
                _decoder,
                renderer,
                HandleLog,
                helloTimeout: Timeout.InfiniteTimeSpan);
            _controller = controller;
            controller.NegotiatedPath = path switch
            {
                ConnectionPath.Relay => "relay",
                ConnectionPath.LanDirect => "lan",
                _ => "direct",
            };
            controller.RequestedFps = Fps;
            if (_resolutionIndex == 3)
            {
                controller.RequestedWidth = 3840;
                controller.RequestedHeight = 2160;
            }
            else if (_resolutionIndex is 1 or 2)
            {
                controller.RequestedWidth = Resolutions[_resolutionIndex].Width;
                controller.RequestedHeight = Resolutions[_resolutionIndex].Height;
            }
            controller.HostHelloReceived += hello => OnUi(() => ApplyHostHello(capturedAttempt, hello));
            controller.VideoPolicyReceived += policy => OnUi(() => ApplyVideoPolicy(capturedAttempt, policy));
            controller.FirstFrameRetryRequested += retryCount => OnUi(() => OnFirstFrameRetry(capturedAttempt, retryCount));

            _runTask = Task.Run(async () =>
            {
                try
                {
                    await controller.RunAsync(ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        OnUi(() => OnSessionEnded(capturedAttempt, "会话已结束", "被控端已断开连接或视频流已结束。", "可点击「重试」重新连接，或返回设备列表。"));
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        OnUi(() => OnSessionEnded(capturedAttempt, "会话异常", ex.Message, "视频流传输中断，可尝试重试。"));
                    }
                }
            }, CancellationToken.None);

            _monitorTask = MonitorAsync(capturedAttempt, ct);
            RestartHideTimer();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && !_disposed && attemptId == _attemptId)
            {
                HandleConnectError(attemptId, ex);
            }
        }
    }

    private void ApplyConnectionProgress(int attemptId, ConnectionProgress progress)
    {
        if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
        {
            return;
        }
        _waitMachine.ReportProgress(progress);
        PublishWaitState(attemptId);
    }

    private void ApplyHostHello(int attemptId, ControlMessage hello)
    {
        if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
        {
            return;
        }
        if (_waitMachine.State is FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut)
        {
            _waitMachine.HostHelloReceived(hello.Width, hello.Height, hello.Fps, hello.Encoder, hello.Hardware, hello.Reason);
            PublishWaitState(attemptId);
        }
        if (!string.IsNullOrEmpty(hello.Encoder))
        {
            HostEncoderText = $"{hello.Encoder}{(hello.Hardware == true ? " · 硬件" : " · 软件")}";
            string size = hello.Width is > 0 && hello.Height is > 0 ? $" · {hello.Width}×{hello.Height}" : string.Empty;
            Wait.SetHostInfo($"编码器：{HostEncoderText}{size}");
        }
        if (!string.IsNullOrEmpty(hello.Path) || hello.BitrateKbps is > 0 || hello.Degraded is not null)
        {
            ApplyVideoPolicy(attemptId, hello);
        }
    }

    /// <summary>BLK-03：首帧等待中自动重试请求关键帧，更新等待详情并显示中继低带宽降档提示。</summary>
    private void OnFirstFrameRetry(int attemptId, int retryCount)
    {
        if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
        {
            return;
        }
        AdvanceWaitState(attemptId, machine => machine.FirstFrameRetryRequested(retryCount, Now()));
        HandleLog($"[ui] 首帧等待较慢，已自动重试请求关键帧 x{retryCount}（中继低带宽将自动降档）");
        if (IsRelayPath)
        {
            LinkPolicyNoticeText = $"中继低带宽：首帧传输较慢，已自动重试请求关键帧 x{retryCount}；低带宽档初始 {RelayAdaptiveBitrateController.RelayInitialBitrateKbps} kbps（{RelayAdaptiveBitrateController.RelayMinBitrateKbps}–{RelayAdaptiveBitrateController.RelayMaxBitrateKbps} kbps），将自动降低帧率/分辨率";
            ShowLinkPolicyNotice = true;
        }
    }

    private void AdvanceWaitState(int attemptId, Action<FirstFrameWaitStateMachine> action)
    {
        if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
        {
            return;
        }
        action(_waitMachine);
        PublishWaitState(attemptId);
    }

    private void PublishWaitState(int attemptId)
    {
        if (_waitMachine is null || attemptId != _attemptId)
        {
            return;
        }
        FirstFrameWaitSnapshot snapshot = _waitMachine.Snapshot;
        Wait.Apply(attemptId, snapshot);
        FirstFrameWaitState state = snapshot.State;
        bool stateChanged = _lastPublishedWaitState != state;
        _lastPublishedWaitState = state;
        if (stateChanged)
        {
            OnPropertyChanged(nameof(IsStreaming));
            OnPropertyChanged(nameof(IsWaitActive));
            OnPropertyChanged(nameof(IsTimedOut));
            NotifyConnectionFlags();
        }
        if (state is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut)
        {
            if (!_waitTimer.IsEnabled)
            {
                _waitTimer.Start();
            }
        }
        else
        {
            _waitTimer.Stop();
        }
        if (stateChanged)
        {
            if (state == FirstFrameWaitState.Streaming)
            {
                UpdateInputGate();
                RestartHideTimer();
            }
            else if (state is FirstFrameWaitState.Fading or FirstFrameWaitState.Failed or FirstFrameWaitState.Cancelled)
            {
                UpdateInputGate();
            }
        }
    }

    private void OnWaitTimerTick()
    {
        if (_disposed || _waitMachine is null)
        {
            _waitTimer.Stop();
            return;
        }
        int attemptId = _attemptId;
        _waitMachine.Tick(Now());
        PublishWaitState(attemptId);
        if (_waitMachine.State is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut))
        {
            _waitTimer.Stop();
        }
    }

    private void ContinueWaiting()
    {
        if (_disposed || _waitMachine is null || _waitMachine.State != FirstFrameWaitState.TimedOut)
        {
            return;
        }
        int attemptId = _attemptId;
        _waitMachine.ContinueWaiting();
        HandleLog("[ui] 用户选择继续等待首帧（不重连、不重置耗时）");
        PublishWaitState(attemptId);
    }

    private void CancelWaiting()
    {
        if (_disposed)
        {
            return;
        }
        // Fading（首帧已 Present、240ms 淡出中）不可取消/关窗（M2）：命令 CanExecute 与编排双重门控。
        if (_waitMachine is not { State: FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame
            or FirstFrameWaitState.TimedOut })
        {
            return;
        }
        int attemptId = _attemptId;
        _waitMachine.Cancel();
        PublishWaitState(attemptId);
        HandleLog("[ui] 用户取消等待首帧，关闭远控窗口");
        RequestClose?.Invoke();
    }

    private void FailWaitAttempt(int attemptId, string title, string message, string hint)
    {
        if (_waitMachine is null || attemptId != _attemptId)
        {
            return;
        }
        _waitMachine.Fail(title, message, hint);
        PublishWaitState(attemptId);
    }

    public void CompleteWaitFade(int attemptId)
    {
        if (_disposed || attemptId != _attemptId || _waitMachine is null)
        {
            return;
        }
        if (_waitMachine.State != FirstFrameWaitState.Fading)
        {
            return;
        }
        _waitMachine.FadeCompleted();
        PublishWaitState(attemptId);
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
        if (_disposed || _retryInProgress)
        {
            return;
        }
        _retryInProgress = true;
        OnPropertyChanged(nameof(IsRetrying));
        Wait.SetRetrying(true);
        RetryCommand.RaiseCanExecuteChanged();
        try
        {
            HandleLog("[ui] 断开重试：立即显示等待画面，清理旧连接后完整重建");
            // 点击后立即进入新的等待尝试（新 t0/新 AttemptId），旧回调按 AttemptId 丢弃；随后完整清理旧资源并重新取票/选路。
            ResetTransientState();
            int attemptId = BeginAttempt("正在重试连接…");
            await CleanupSessionAsync().ConfigureAwait(true);
            if (_disposed || attemptId != _attemptId)
            {
                return;
            }
            await StartCoreAsync(reuseAttempt: true).ConfigureAwait(true);
        }
        finally
        {
            _retryInProgress = false;
            OnPropertyChanged(nameof(IsRetrying));
            Wait.SetRetrying(false);
            RetryCommand.RaiseCanExecuteChanged();
        }
    }

    private void ResetTransientState()
    {
        _waitTimer.Stop();
        _waitMachine = null;
        _lastPublishedWaitState = null;
        Wait.SetHostInfo(string.Empty);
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
        NetworkBitrateText = "-- Mbps";
        BitrateChipText = "-- Mbps";
        LinkPolicyNoticeText = string.Empty;
        ShowLinkPolicyNotice = false;
        IsRelayPath = false;
        _lastReceivedBytes = 0;
        _lastReceivedTick = 0;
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
        IsShortcutsOpen = false;
        IsControlCenterOpen = false;
        ActiveSubmenu = string.Empty;
        IsChromeVisible = true;
        _isInputPaused = false;
        IsFileTransferOpen = false;
        IsPortMapOpen = false;
        FileEntries.Clear();
        PortMappings.Clear();
        SelectedFileEntry = null;
        FileTransferProgress = 0;
        IsFileTransferBusy = false;
        FileTransferStatusText = "选择远端文件下载，或上传本地文件/目录";
        PortMapMessage = string.Empty;
        NotifyDisplayChanged();
        NotifyConnectionFlags();
        NotifyInputState();
        OnPropertyChanged(nameof(ResolutionHeaderText));
        OnPropertyChanged(nameof(DisplaySummary));
    }

    private void HandleConnectError(int attemptId, Exception ex)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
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
        FailWaitAttempt(attemptId, title, message, hint);
        SetFailed(title, message, hint);
    }

    private void OnSessionEnded(int attemptId, string title, string message, string hint)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        if (_waitMachine is { IsOverlayVisible: true })
        {
            _waitMachine.Fail(title, message, hint);
            PublishWaitState(attemptId);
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
        UpdateInputGate();
    }

    private void OnFirstFramePresented(int attemptId, int width, int height)
    {
        OnUi(() =>
        {
            if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
            {
                return;
            }
            if (_waitMachine.State is FirstFrameWaitState.Failed or FirstFrameWaitState.Cancelled or FirstFrameWaitState.Streaming)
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
            _waitMachine.FirstFramePresented(Now());
            PublishWaitState(attemptId);
        });
    }

    private void OnFrameSizeChanged(int attemptId, int width, int height)
    {
        OnUi(() =>
        {
            if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
            {
                return;
            }
            if (_waitMachine.State is FirstFrameWaitState.Failed or FirstFrameWaitState.Cancelled)
            {
                return;
            }
            _hostWidth = width;
            _hostHeight = height;
            HasVideoFrame = true;
            ResolutionChipText = $"{width}×{height}";
            NotifyDisplayChanged();
            OnPropertyChanged(nameof(ResolutionHeaderText));
            OnPropertyChanged(nameof(DisplaySummary));
        });
    }

    private void OnRenderError(int attemptId, string message)
    {
        OnUi(() =>
        {
            if (!IsAttemptCurrent(attemptId))
            {
                return;
            }
            bool preFirstFrame = _waitMachine is { IsOverlayVisible: true };
            RenderErrorText = message;
            HasVideoFrame = false;
            ShowVideoSurface = false;
            StatusText = "视频渲染不可用";
            HandleLog($"[渲染] D3D11 视频表面初始化/渲染失败: {message}");
            _toast.Show($"视频渲染不可用：{message}", ToastKind.Error, 3600);
            if (preFirstFrame && _waitMachine is not null)
            {
                _waitMachine.Fail("视频渲染不可用", message, "请检查显卡驱动与 D3D11 可用性，或点击重试。");
                PublishWaitState(attemptId);
            }
            IsConnecting = false;
            IsConnected = false;
            IsFailed = true;
            NotifyConnectionFlags();
            UpdateInputGate();
        });
    }

    private async Task MonitorAsync(int attemptId, CancellationToken ct)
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
            long receivedBytes = 0;
            try
            {
                receivedBytes = conn.Stats.BytesReceived;
            }
            catch
            {
            }
            long nowTick = Stopwatch.GetTimestamp();
            double mbps = 0;
            if (_lastReceivedTick > 0 && nowTick > _lastReceivedTick && receivedBytes >= _lastReceivedBytes)
            {
                double sec = (nowTick - _lastReceivedTick) / (double)Stopwatch.Frequency;
                if (sec > 0.05)
                {
                    mbps = (receivedBytes - _lastReceivedBytes) * 8.0 / sec / 1_000_000.0;
                }
            }
            _lastReceivedBytes = receivedBytes;
            _lastReceivedTick = nowTick;
            var policy = controller?.VideoPolicy;
            var hello = controller?.HostHello;
            OnUi(() =>
            {
                if (!IsAttemptCurrent(attemptId))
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
                if (mbps > 0.001 && double.IsFinite(mbps))
                {
                    NetworkBitrateText = $"{mbps:F2} Mbps";
                    BitrateChipText = $"{mbps:F2} Mbps";
                }
                if (policy is not null)
                {
                    if (policy.Width is > 0 && policy.Height is > 0)
                    {
                        ResolutionChipText = $"{policy.Width}×{policy.Height}";
                    }
                    if (IsRelayPath && policy.BitrateKbps is > 0)
                    {
                        _targetBitrateKbps = policy.BitrateKbps.Value;
                    }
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
        UpdateInputGate();
        if (viewOnly)
        {
            IsControlCenterOpen = false;
            _toast.Show("已切换为仅观看模式（只读，输入已禁用并释放按下的键鼠）", ToastKind.Info, 2400);
        }
        else
        {
            _toast.Show("已切换为控制模式（键盘鼠标经信道 2 注入被控端）", ToastKind.Info, 2600);
        }
    }

    private void TogglePauseControl()
    {
        if (!IsConnected || IsFailed)
        {
            _toast.Show("需先建立远控连接", ToastKind.Info, 2200);
            return;
        }
        if (IsViewOnly)
        {
            _toast.Show("仅观看模式下输入已禁用；请先切换到控制模式", ToastKind.Info, 2400);
            return;
        }
        _isInputPaused = !_isInputPaused;
        UpdateInputGate();
        _toast.Show(_isInputPaused
            ? "已暂停控制：不再发送键鼠事件，已释放按下的按键"
            : "已恢复控制：键盘鼠标将注入被控端", ToastKind.Info, 2400);
    }

    private void OpenShortcuts()
    {
        IsControlCenterOpen = false;
        ActiveSubmenu = string.Empty;
        IsShortcutsOpen = true;
        KeepChromeAlive();
    }

    private void UpdateInputGate()
    {
        var controller = _inputController;
        if (controller is not null)
        {
            // 首帧门控：只有首帧已 Present、覆盖层淡出完成进入 Streaming 后才启用输入注入。
            controller.SetEnabled(IsConnected && !IsFailed && !IsViewOnly && HasVideoFrame && IsStreaming);
            controller.SetPaused(_isInputPaused);
        }
        NotifyInputState();
    }

    private void NotifyInputState()
    {
        OnPropertyChanged(nameof(IsInputPaused));
        OnPropertyChanged(nameof(CanPauseControl));
        OnPropertyChanged(nameof(CanSendInput));
        OnPropertyChanged(nameof(IsInputActive));
        OnPropertyChanged(nameof(PauseControlText));
        OnPropertyChanged(nameof(InputStatusText));
        OnPropertyChanged(nameof(InputStatusTooltip));
        OnPropertyChanged(nameof(ModeShortLabel));
        OnPropertyChanged(nameof(SessionCapsuleText));
        OnPropertyChanged(nameof(ModeStatusText));
    }

    // ===== 控制端输入捕获（由 RemoteWindow 原生子窗口消息调用） =====

    public void OnRemoteMouseMove(int normalizedX, int normalizedY)
    {
        if (!CanSendInput)
        {
            return;
        }
        _inputController?.SendMouseMove(normalizedX, normalizedY);
    }

    public void OnRemoteMouseButton(MouseButton button, bool down, int normalizedX, int normalizedY)
    {
        if (!CanSendInput)
        {
            return;
        }
        _inputController?.SendMouseButton(button, down, normalizedX, normalizedY);
    }

    public void OnRemoteMouseWheel(int delta, int normalizedX, int normalizedY)
    {
        if (!CanSendInput)
        {
            return;
        }
        _inputController?.SendMouseWheel(delta, normalizedX, normalizedY);
    }

    public void OnRemoteKey(bool down, ushort virtualKey, ushort scanCode, bool extended)
    {
        if (!CanSendInput)
        {
            return;
        }
        _inputController?.SendKey(down, virtualKey, scanCode, extended);
    }

    /// <summary>焦点丢失/断开/切换模式时释放所有已按下的键鼠。</summary>
    public void ReleaseInput()
    {
        _inputController?.ReleaseAll();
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
        // 等待首帧/超时/淡出期间不启动工具栏自动隐藏，保证顶栏关闭/控制中心可用；进入 Streaming 后才恢复 2.2s 隐藏。
        if (IsConnected && !IsFailed && IsStreaming)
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
        bool canAutoHideSession = IsConnected && !IsFailed && IsStreaming;
        if (IsPinned || IsControlCenterOpen || IsPlaceholderOpen || IsShortcutsOpen || !canAutoHideSession)
        {
            if (canAutoHideSession && !IsPinned && !IsControlCenterOpen && !IsPlaceholderOpen && !IsShortcutsOpen)
            {
                return;
            }
            if (canAutoHideSession)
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
        // 清理串行化：DisposeAsync 与 RetryAsync 共享同一门，避免重复 dispose/并发操作连接与任务。
        await _cleanupGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CleanupSessionCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    private async Task CleanupSessionCoreAsync()
    {
        _hideTimer.Stop();
        var inputController = _inputController;
        var inputRunTask = _inputRunTask;
        _inputController = null;
        _inputRunTask = null;
        NotifyInputState();
        if (inputController is not null)
        {
            try
            {
                inputController.SetEnabled(false);
                inputController.ReleaseAll();
                await inputController.WaitForIdleAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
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
        try
        {
            _fileCts?.Cancel();
        }
        catch
        {
        }
        _fileCts = null;
        try
        {
            _clipboardSync?.Dispose();
        }
        catch
        {
        }
        _clipboardSync = null;
        _clipboardSyncEnabled = false;
        OnPropertyChanged(nameof(ClipboardSync));
        OnPropertyChanged(nameof(SecuritySummary));
        if (_portClient is not null)
        {
            _portClient.Changed -= OnPortMappingsChanged;
        }
        var runTask = _runTask;
        var monitorTask = _monitorTask;
        var fileRunTask = _fileRunTask;
        var portRunTask = _portRunTask;
        var clipboardRunTask = _clipboardRunTask;
        _runTask = null;
        _monitorTask = null;
        _fileRunTask = null;
        _portRunTask = null;
        _clipboardRunTask = null;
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
        foreach (Task? featureTask in new[] { fileRunTask, portRunTask, clipboardRunTask, inputRunTask })
        {
            if (featureTask is not null)
            {
                try
                {
                    await featureTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        if (inputController is not null)
        {
            try
            {
                await inputController.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _fileClient = null;
        _portClient = null;
        _clipboardSession = null;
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

    // ===== 功能模块：剪贴板（3）/ 文件传输（5）/ 端口映射（7） =====
    private ClipboardHostPolicy ResolveClipboardPolicy()
    {
        return _settings.Current.ClipboardHostPolicy switch
        {
            1 => ClipboardHostPolicy.Allow,
            2 => ClipboardHostPolicy.Ask,
            3 => ClipboardHostPolicy.Off,
            _ => _sameAccount ? ClipboardHostPolicy.Allow : ClipboardHostPolicy.Ask,
        };
    }

    private void SetClipboardSyncState(bool enabled)
    {
        _clipboardSyncEnabled = enabled;
        if (_clipboardSession is not null)
        {
            _clipboardSession.Policy = enabled ? ResolveClipboardPolicy() : ClipboardHostPolicy.Off;
            _clipboardSession.AllowSensitiveAutoSend = _settings.Current.ClipboardAllowSensitiveContent;
        }
        if (enabled)
        {
            _clipboardSync?.Start();
        }
        else
        {
            _clipboardSync?.Stop();
        }
        OnPropertyChanged(nameof(ClipboardSync));
        OnPropertyChanged(nameof(SecuritySummary));
    }

    private void StartFeatureModules(ArqConnection conn, string localDeviceId, CancellationToken ct)
    {
        var s = _settings.Current;
        ClipboardHostPolicy policy = ResolveClipboardPolicy();
        _clipboardSession = new ClipboardSession(
            conn,
            string.IsNullOrEmpty(localDeviceId) ? "local" : localDeviceId,
            new ClipboardSessionOptions
            {
                Policy = policy,
                SameAccount = _sameAccount,
            });
        _clipboardSession.AllowSensitiveAutoSend = s.ClipboardAllowSensitiveContent;
        _clipboardSession.ApprovalCallback = ConfirmClipboardOfferAsync;
        _clipboardSync = new ClipboardSyncService(_clipboardSession,
            message => _toast.Show(message, ToastKind.Info, 2200));
        _clipboardRunTask = Task.Run(() => _clipboardSession.RunAsync(ct), CancellationToken.None);
        SetClipboardSyncState(s.ClipboardSyncEnabled && policy != ClipboardHostPolicy.Off);

        _fileClient = new FileTransferClient(conn, HandleLog);
        _fileRunTask = Task.Run(() => _fileClient.RunAsync(ct), CancellationToken.None);

        _portClient = new PortMappingClient(
            conn,
            new PortMappingClientOptions
            {
                AllowNonLoopbackListen = s.PortMappingAllowNonLoopback,
                AllowedListenHosts = ParseHostList(s.PortMappingAllowedHosts),
            },
            HandleLog);
        _portClient.Changed += OnPortMappingsChanged;
        _portRunTask = Task.Run(() => _portClient.RunAsync(ct), CancellationToken.None);
        HandleLog("[ui] 功能信道就绪：剪贴板(3) / 文件传输(5) / 端口映射(7)（输入信道 2 随控制闸门启用）");
    }

    private static IReadOnlyList<string> ParseHostList(string? text)
    {
        return (text ?? string.Empty)
            .Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private Task<bool> ConfirmClipboardOfferAsync(ClipboardOffer offer)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return Task.FromResult(false);
        }
        if (dispatcher.CheckAccess())
        {
            return Task.FromResult(ConfirmClipboardOfferCore(offer));
        }
        return dispatcher.InvokeAsync(() => ConfirmClipboardOfferCore(offer)).Task;
    }

    private static bool ConfirmClipboardOfferCore(ClipboardOffer offer)
    {
        string preview = offer.Preview ?? $"{offer.SizeBytes} 字节";
        string source = string.IsNullOrEmpty(offer.SourceDeviceId) ? "对端设备" : offer.SourceDeviceId;
        return MessageBox.Show(
            $"收到来自设备 {source} 的剪贴板内容：\n{preview}\n\n是否接收并应用到本机剪贴板？",
            "剪贴板同步确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private void OnPortMappingsChanged()
    {
        OnUi(() =>
        {
            if (!_disposed)
            {
                RefreshPortMappings();
            }
        });
    }

    // ----- 文件传输 -----
    private async Task OpenFileTransferAsync()
    {
        if (!IsConnected || _fileClient is null)
        {
            _toast.Show("文件传输需先建立远控连接（信道 5）", ToastKind.Info, 2600);
            return;
        }
        if (!_settings.Current.FileTransferEnabled)
        {
            _toast.Show("已在设置中关闭文件传输，请在设置页开启", ToastKind.Info, 2600);
            return;
        }
        IsControlCenterOpen = false;
        ActiveSubmenu = string.Empty;
        IsFileTransferOpen = true;
        KeepChromeAlive();
        await RefreshFileListAsync(FileRemotePath).ConfigureAwait(true);
    }

    private void CloseFileTransfer()
    {
        try
        {
            _fileCts?.Cancel();
        }
        catch
        {
        }
        IsFileTransferOpen = false;
    }

    private void CancelFileTransfer()
    {
        try
        {
            _fileCts?.Cancel();
        }
        catch
        {
        }
        FileTransferStatusText = "正在取消传输…";
    }

    private async Task RefreshFileListAsync(string path)
    {
        var client = _fileClient;
        if (client is null || !IsConnected)
        {
            FileTransferStatusText = "未连接，无法浏览远端目录";
            return;
        }
        try
        {
            FileTransferStatusText = "正在读取远端目录…";
            FileListResult result = await client.ListAsync(path).ConfigureAwait(true);
            if (!result.Ok)
            {
                FileEntries.Clear();
                SelectedFileEntry = null;
                FileTransferStatusText = $"打开目录失败：{result.Error}";
                return;
            }
            FileRemotePath = result.Path;
            FileEntries.Clear();
            foreach (FileTransferEntry entry in result.Entries)
            {
                FileEntries.Add(new RemoteFileEntryModel
                {
                    Name = entry.Name,
                    RelativePath = entry.RelativePath,
                    IsDirectory = entry.IsDirectory,
                    Size = entry.Size,
                    ModifiedUnixMs = entry.ModifiedUnixMs,
                });
            }
            SelectedFileEntry = null;
            FileTransferStatusText = $"远端目录 /{FileRemotePath} · {FileEntries.Count} 项";
        }
        catch (Exception ex)
        {
            FileTransferStatusText = $"读取远端目录失败：{ex.Message}";
        }
    }

    private async Task FileGoUpAsync()
    {
        await RefreshFileListAsync(FileTransferPaths.Parent(FileRemotePath)).ConfigureAwait(true);
    }

    private async Task OpenFileEntryAsync(RemoteFileEntryModel? entry)
    {
        if (entry is null)
        {
            return;
        }
        if (entry.IsDirectory)
        {
            await RefreshFileListAsync(entry.RelativePath).ConfigureAwait(true);
            return;
        }
        SelectedFileEntry = entry;
        FileTransferStatusText = $"已选择 {entry.Name}，点击「下载选中」保存到本机";
    }

    private IProgress<FileTransferProgress> CreateFileProgress()
    {
        return new Progress<FileTransferProgress>(p => OnUi(() =>
        {
            FileTransferProgress = p.Percent;
            string verb = p.Direction == FileTransferDirection.Upload ? "上传" : "下载";
            FileTransferStatusText =
                $"{verb} {FileTransferPaths.FileName(p.Path)} · {RemoteFileEntryModel.FormatSize(p.BytesTransferred)} / {RemoteFileEntryModel.FormatSize(p.TotalBytes)}（{p.Percent:F0}%）";
        }));
    }

    private static bool ConfirmOverwrite(string target)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            return dispatcher.Invoke(() => ConfirmOverwriteCore(target));
        }
        return ConfirmOverwriteCore(target);
    }

    private static bool ConfirmOverwriteCore(string target)
    {
        return MessageBox.Show(
            $"目标已存在：\n{target}\n\n是否覆盖？",
            "覆盖确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private async Task DownloadSelectedAsync()
    {
        var client = _fileClient;
        RemoteFileEntryModel? entry = SelectedFileEntry;
        if (client is null || !IsConnected)
        {
            _toast.Show("未连接，无法下载", ToastKind.Info, 2200);
            return;
        }
        if (entry is null)
        {
            _toast.Show("请先选择远端文件或目录", ToastKind.Info, 2200);
            return;
        }
        if (IsFileTransferBusy)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _fileCts = cts;
        IsFileTransferBusy = true;
        FileTransferProgress = 0;
        try
        {
            IProgress<FileTransferProgress> progress = CreateFileProgress();
            if (entry.IsDirectory)
            {
                var dialog = new OpenFolderDialog { Title = "选择目录下载位置" };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }
                string target = Path.Combine(dialog.FolderName, entry.Name);
                try
                {
                    await client.DownloadPathAsync(entry.RelativePath, target, overwrite: false, progress, cts.Token).ConfigureAwait(true);
                }
                catch (FileTransferException ex) when (ex.Code == "exists")
                {
                    if (!ConfirmOverwrite(target))
                    {
                        FileTransferStatusText = "已取消覆盖下载";
                        return;
                    }
                    await client.DownloadPathAsync(entry.RelativePath, target, overwrite: true, progress, cts.Token).ConfigureAwait(true);
                }
                FileTransferStatusText = $"目录下载完成：{entry.Name} → {target}";
            }
            else
            {
                var dialog = new SaveFileDialog
                {
                    Title = "保存远端文件",
                    FileName = entry.Name,
                    OverwritePrompt = false,
                };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }
                string target = dialog.FileName;
                try
                {
                    await client.DownloadAsync(entry.RelativePath, target, overwrite: false, progress, cts.Token).ConfigureAwait(true);
                }
                catch (FileTransferException ex) when (ex.Code == "exists")
                {
                    if (!ConfirmOverwrite(target))
                    {
                        FileTransferStatusText = "已取消覆盖下载";
                        return;
                    }
                    await client.DownloadAsync(entry.RelativePath, target, overwrite: true, progress, cts.Token).ConfigureAwait(true);
                }
                FileTransferStatusText = $"下载完成：{entry.Name} → {target}";
            }
            FileTransferProgress = 100;
        }
        catch (OperationCanceledException)
        {
            FileTransferStatusText = "已取消下载";
        }
        catch (Exception ex)
        {
            FileTransferStatusText = $"下载失败：{ex.Message}";
            _toast.Show($"下载失败：{ex.Message}", ToastKind.Error, 3200);
        }
        finally
        {
            if (ReferenceEquals(_fileCts, cts))
            {
                _fileCts = null;
            }
            cts.Dispose();
            IsFileTransferBusy = false;
        }
    }

    private async Task UploadFromDialogAsync(bool folder)
    {
        var client = _fileClient;
        if (client is null || !IsConnected)
        {
            _toast.Show("未连接，无法上传", ToastKind.Info, 2200);
            return;
        }
        if (!_settings.Current.FileTransferEnabled)
        {
            _toast.Show("已在设置中关闭文件传输，请在设置页开启", ToastKind.Info, 2400);
            return;
        }
        if (IsFileTransferBusy)
        {
            return;
        }
        string[] paths;
        if (folder)
        {
            var dialog = new OpenFolderDialog { Title = "选择要上传的目录" };
            if (dialog.ShowDialog() != true)
            {
                return;
            }
            paths = new[] { dialog.FolderName };
        }
        else
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择要上传的文件",
                Multiselect = true,
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }
            paths = dialog.FileNames;
        }

        var cts = new CancellationTokenSource();
        _fileCts = cts;
        IsFileTransferBusy = true;
        FileTransferProgress = 0;
        try
        {
            IProgress<FileTransferProgress> progress = CreateFileProgress();
            foreach (string localPath in paths)
            {
                cts.Token.ThrowIfCancellationRequested();
                try
                {
                    await UploadOneAsync(client, localPath, FileRemotePath, progress, cts.Token).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    FileTransferStatusText = $"上传失败：{ex.Message}";
                    _toast.Show($"上传失败：{ex.Message}", ToastKind.Error, 3200);
                }
            }
            FileTransferProgress = 100;
            await RefreshFileListAsync(FileRemotePath).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            FileTransferStatusText = "已取消上传";
        }
        finally
        {
            if (ReferenceEquals(_fileCts, cts))
            {
                _fileCts = null;
            }
            cts.Dispose();
            IsFileTransferBusy = false;
        }
    }

    private async Task UploadOneAsync(
        FileTransferClient client,
        string localPath,
        string remoteDirectory,
        IProgress<FileTransferProgress> progress,
        CancellationToken ct)
    {
        bool isDirectory = Directory.Exists(localPath);
        try
        {
            if (isDirectory)
            {
                await client.UploadPathAsync(localPath, remoteDirectory, overwrite: false, progress, ct).ConfigureAwait(true);
            }
            else
            {
                await client.UploadAsync(localPath, remoteDirectory, overwrite: false, progress, ct).ConfigureAwait(true);
            }
        }
        catch (FileTransferException ex) when (ex.Code == "exists")
        {
            string trimmed = localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            string remotePath = FileTransferPaths.Combine(remoteDirectory, name);
            if (!ConfirmOverwrite(remotePath))
            {
                FileTransferStatusText = $"已跳过覆盖：{remotePath}";
                return;
            }
            if (isDirectory)
            {
                await client.UploadPathAsync(localPath, remoteDirectory, overwrite: true, progress, ct).ConfigureAwait(true);
            }
            else
            {
                await client.UploadAsync(localPath, remoteDirectory, overwrite: true, progress, ct).ConfigureAwait(true);
            }
        }
    }

    // ----- 端口映射 -----
    private async Task OpenPortMapAsync()
    {
        if (!IsConnected || _portClient is null)
        {
            _toast.Show("端口映射需先建立远控连接（信道 7）", ToastKind.Info, 2600);
            return;
        }
        IsControlCenterOpen = false;
        ActiveSubmenu = string.Empty;
        IsPortMapOpen = true;
        KeepChromeAlive();
        RefreshPortMappings();
        await Task.CompletedTask;
    }

    private void RefreshPortMappings()
    {
        var client = _portClient;
        if (client is null)
        {
            return;
        }
        var infos = client.GetMappings();
        PortMappings.Clear();
        foreach (PortMappingInfo info in infos)
        {
            bool enabled = info.Status != PortMappingStatus.Disabled;
            string status = info.Status switch
            {
                PortMappingStatus.Listening => "监听中",
                PortMappingStatus.Disabled => "已停用",
                _ => "错误",
            };
            int localPort = info.BoundLocalPort > 0 ? info.BoundLocalPort : info.Definition.LocalPort;
            string label = string.IsNullOrWhiteSpace(info.Definition.Label) ? string.Empty : info.Definition.Label + " · ";
            string stats = $"流 {info.ActiveStreams}（累计 {info.TotalStreams}）· ↑{RemoteFileEntryModel.FormatSize(info.BytesUp)} ↓{RemoteFileEntryModel.FormatSize(info.BytesDown)}";
            PortMappings.Add(new PortMappingRow
            {
                MappingId = info.MappingId,
                Enabled = enabled,
                LocalText = $"{label}{info.Definition.LocalHost}:{localPort}",
                TargetText = $"{info.Definition.TargetHost}:{info.Definition.TargetPort}",
                StatusText = status,
                StatsText = stats,
                ErrorText = info.Error ?? string.Empty,
            });
        }
    }

    private async Task AddPortMappingAsync()
    {
        var client = _portClient;
        if (client is null || !IsConnected)
        {
            _toast.Show("端口映射需先建立远控连接（信道 7）", ToastKind.Info, 2400);
            return;
        }
        if (!int.TryParse(NewMapLocalPort.Trim(), out int localPort) || localPort < 0 || localPort > 65535)
        {
            PortMapMessage = "本地端口需为 0-65535（0 表示自动分配）";
            return;
        }
        if (string.IsNullOrWhiteSpace(NewMapTargetHost))
        {
            PortMapMessage = "目标主机不能为空（默认 127.0.0.1）";
            return;
        }
        if (!int.TryParse(NewMapTargetPort.Trim(), out int targetPort) || targetPort < 1 || targetPort > 65535)
        {
            PortMapMessage = "目标端口需为 1-65535";
            return;
        }
        try
        {
            PortMappingInfo info = await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalHost = PortMappingLimits.DefaultLoopbackHost,
                LocalPort = localPort,
                TargetHost = NewMapTargetHost.Trim(),
                TargetPort = targetPort,
                Enabled = true,
                ExplicitNonLoopbackAuthorization = NewMapNonLoopbackAuth,
            }).ConfigureAwait(true);
            if (info.Status == PortMappingStatus.Error)
            {
                PortMapMessage = $"添加失败：{info.Error}";
                _toast.Show(PortMapMessage, ToastKind.Warning, 3200);
            }
            else
            {
                PortMapMessage = $"已添加映射：127.0.0.1:{(info.BoundLocalPort > 0 ? info.BoundLocalPort : info.Definition.LocalPort)} → {info.Definition.TargetHost}:{info.Definition.TargetPort}";
                NewMapLocalPort = string.Empty;
                NewMapTargetPort = string.Empty;
                RefreshPortMappings();
            }
        }
        catch (PortMappingException ex)
        {
            PortMapMessage = $"添加失败：{ex.Message}";
            _toast.Show(PortMapMessage, ToastKind.Warning, 3200);
        }
        catch (Exception ex)
        {
            PortMapMessage = $"添加失败：{ex.Message}";
            _toast.Show(PortMapMessage, ToastKind.Warning, 3200);
        }
    }

    private async Task TogglePortMappingAsync(PortMappingRow? row)
    {
        var client = _portClient;
        if (row is null || client is null || !IsConnected)
        {
            return;
        }
        PortMappingInfo? current = client.GetMappings().FirstOrDefault(m => m.MappingId == row.MappingId);
        if (current is null)
        {
            RefreshPortMappings();
            return;
        }
        bool currentlyEnabled = current.Status != PortMappingStatus.Disabled;
        try
        {
            PortMappingInfo? updated = await client.SetEnabledAsync(row.MappingId, !currentlyEnabled).ConfigureAwait(true);
            if (updated is null)
            {
                PortMapMessage = "映射不存在";
            }
            else if (updated.Status == PortMappingStatus.Error)
            {
                PortMapMessage = $"操作失败：{updated.Error}";
            }
            else
            {
                PortMapMessage = currentlyEnabled ? "已停用映射" : "已启用映射";
            }
        }
        catch (Exception ex)
        {
            PortMapMessage = $"操作失败：{ex.Message}";
        }
        RefreshPortMappings();
    }

    private async Task DeletePortMappingAsync(PortMappingRow? row)
    {
        var client = _portClient;
        if (row is null || client is null || !IsConnected)
        {
            return;
        }
        try
        {
            bool removed = await client.RemoveMappingAsync(row.MappingId).ConfigureAwait(true);
            PortMapMessage = removed ? "已删除映射" : "映射不存在";
        }
        catch (Exception ex)
        {
            PortMapMessage = $"删除失败：{ex.Message}";
        }
        RefreshPortMappings();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _hideTimer.Stop();
        _waitTimer.Stop();
        try
        {
            _waitMachine?.Cancel();
            if (_waitMachine is not null)
            {
                Wait.Apply(_attemptId, _waitMachine.Snapshot);
            }
        }
        catch
        {
        }
        await CleanupSessionAsync().ConfigureAwait(false);
    }
}
