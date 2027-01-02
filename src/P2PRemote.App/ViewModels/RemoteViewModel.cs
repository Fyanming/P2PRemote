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
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Audio;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
using P2PRemote.Session.PortMapping;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Shell;
using P2PRemote.Transport;
using P2PRemote.Update;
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

    // 缩放语义：0=适应窗口（本机渲染适应），1-3=被控端屏幕缩放档位（Windows 显示 DPI，经控制信道下发）。
    private static readonly string[] ScaleNames = { "适应窗口", "100%", "125%", "150%" };
    private static readonly int[] ScalePercentValues = { 100, 100, 125, 150 };
    // 画质档位对应被控端平均码率（kbps；0=自动=保持被控端当前码率）。
    private static readonly int[] QualityBitrateKbps = { 0, 8000, 16000, 32000 };
    private static readonly string[] QualityNames = { "自动", "流畅", "高清", "真彩" };
    private static readonly string[] QualityDetails = { "按带宽调节", "低码率", "高码率", "4:4:4 采样" };

    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();

    private readonly RemoteRequest _request;
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly UpdateCoordinator? _updateCoordinator;
    private readonly UpdateResumeStore? _updateResumeStore;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _waitTimer;
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private IDisposable? _updateHook;
    private SessionPauseState? _sessionPause;
    private bool _sessionPausedByUpdate;
    private bool _isUpdatingLocal;
    private string _updateBannerText = string.Empty;
    private bool _isPeerUpdating;
    private int _peerRetryAfterMs = 3000;
    private bool _silentReconnect;
    private CancellationTokenSource? _peerReconnectCts;
    private Task? _peerReconnectTask;
    private int _peerReconnectGeneration;
    private readonly string _updateResumeSessionKey = Guid.NewGuid().ToString("N");
    private bool _resumeAfterUpdate;
    private long _resumeDeadlineUnixMs;
    private bool _resumeRetryScheduled;

    private CancellationTokenSource? _cts;
    private ArqConnection? _connection;
    private LocalDeviceEndpoint? _localEndpoint;
    private IDisposable? _endpointSessionLease;
    private MftH264Decoder? _decoder;
    private RemoteVideoRenderer? _renderer;
    private RemoteSessionController? _controller;
    private Task? _runTask;
    private Task? _monitorTask;
    private FirstFrameWaitStateMachine? _waitMachine;
    private FirstFrameWaitState? _lastPublishedWaitState;
    private int _attemptId;
    private double _transportConnectedAtMs = -1;
    private double _helloAtMs = -1;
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

    // 远程命令行（信道 4）
    private ShellClient? _shellClient;
    private Task? _shellRunTask;
    private bool _isShellOpen;
    private bool _shellRunning;
    private bool _shellOpening;
    private string _shellInput = string.Empty;
    private string _shellStatusText = "未连接";
    private readonly System.Text.StringBuilder _shellBuffer = new();
    private readonly System.Text.Decoder _shellDecoder = System.Text.Encoding.UTF8.GetDecoder();
    private readonly object _shellGate = new();
    private bool _shellRenderPending;
    private const int ShellRenderDebounceMs = 60;
    private bool _isFileTransferOpen;
    private string _fileRemotePath = string.Empty;
    private string _fileTransferStatusText = "选择远端文件下载，或上传本地文件/目录";
    private double _fileTransferProgress;
    private bool _isFileTransferBusy;
    private bool _isFileListLoading;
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
    private string _errorCode = string.Empty;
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

    // 输入注入（信道 2）
    private InputController? _inputController;
    private Task? _inputRunTask;
    private bool _isInputPaused;
    private string[] _hostCapabilities = Array.Empty<string>();
    private bool _sasBusy;
    private bool _showRecoverySuccessChip;
    private CancellationTokenSource? _recoveryChipCts;
    private DesktopStateWire? _hostDesktopState;
    private bool _sendShortcuts = true;
    private bool _isShortcutsOpen;
    private int _mouseModeIndex;
    private readonly TouchPointerMapper _touchMapper = new();

    // 音频（信道 6）/ 静音 / 键鼠锁 / 隐私屏（信道 0 信令）
    private AudioClientSession? _audioClient;
    private Task? _audioRunTask;
    private WasapiAudioPlayer? _audioPlayer;
    private bool _soundEnabled;
    private bool _hostMuted;
    private bool _privacyScreenOn;
    private bool _lockHostInputOn;
    private bool _featureToggleBusy;

    private int _resolutionIndex;
    private int _scaleIndex;
    private int _hostScalePercent;
    private int _fps;
    private int _qualityIndex;
    private bool _showNetworkStatus = true;
    private bool _hideOrbOnFullscreen;
    private bool _monitorOff;
    private bool _virtualDisplayOn;
    private bool _displayStateSynced;

    public RemoteViewModel(
        RemoteRequest request,
        AuthService auth,
        SettingsService settings,
        ToastService toast,
        UpdateCoordinator? updateCoordinator = null)
    {
        _request = request;
        _auth = auth;
        _settings = settings;
        _toast = toast;
        _updateCoordinator = updateCoordinator;
        if (updateCoordinator is not null)
        {
            _updateResumeStore = new UpdateResumeStore(settings.DataDirectory);
            _updateHook = updateCoordinator.RegisterInstallHook(
                PrepareForUpdateAsync,
                ResumeAfterUpdateCanceledAsync,
                isActive: () => IsConnected && !IsFailed && _controller is not null,
                reportProgress: ReportLocalUpdateProgressAsync,
                applying: SendLocalApplyingAsync,
                finalize: SendLocalByeUpdatingAsync,
                persistResume: SaveUpdateResumeAsync);
            updateCoordinator.StateChanged += OnUpdateCoordinatorStateChanged;
        }
        _resumeAfterUpdate = request.ResumeAfterUpdate;
        _resumeDeadlineUnixMs = request.ResumeDeadlineUnixMs;

        var s = settings.Current;
        _resolutionIndex = Math.Clamp(s.ResolutionIndex, 0, 3);
        _scaleIndex = Math.Clamp(s.ScaleIndex, 0, ScaleNames.Length - 1);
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
        _networkFpsText = "-- fps";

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
        SendSasCommand = new AsyncRelayCommand(SendSasAsync, () => CanSendSas);
        OpenSubmenuCommand = new RelayCommand(p =>
        {
            if (p is not string key)
            {
                return;
            }
            ActiveSubmenu = _activeSubmenu == key ? string.Empty : key;
            if (key == "display")
            {
                // 打开显示屏子菜单时向被控端请求真实显示器列表（display.request/list_monitors）。
                _ = LoadMonitorsAsync();
            }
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
        OpenTerminalCommand = new AsyncRelayCommand(OpenShellAsync);
        OpenPortMapCommand = new AsyncRelayCommand(OpenPortMapAsync);
        CaptureScreenCommand = new AsyncRelayCommand(CaptureScreenAsync, () => HasVideoFrame);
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

        // 远程命令行面板命令（信道 4）
        ShellSendCommand = new AsyncRelayCommand(ShellSendAsync, () => CanShellSend);
        ShellKillCommand = new AsyncRelayCommand(ShellKillAsync, () => _shellRunning);
        ShellClearCommand = new RelayCommand(() => { lock (_shellGate) { _shellBuffer.Clear(); } RenderShellBuffer(true); });
        CloseShellCommand = new AsyncRelayCommand(CloseShellAsync);

        // 全局热键触发（设置页录制 + RegisterHotKey 注册）：映射到已实现的会话内动作。
        GlobalHotkeyManager.Triggered += OnGlobalHotkeyTriggered;

        NotifyDerived();
    }

    private void OnGlobalHotkeyTriggered(string action)
    {
        OnUi(() =>
        {
            if (!IsConnected)
            {
                return;
            }
            switch (action)
            {
                case "全屏 / 退出全屏":
                    ToggleFullscreen();
                    break;
                case "显示 / 隐藏控制中心":
                    ToggleControlCenter();
                    break;
            }
        });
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
    public bool IsUpdating => _isUpdatingLocal || _isPeerUpdating;
    public bool IsPeerUpdating => _isPeerUpdating;
    /// <summary>更新横幅与断线错误卡片严格互斥。</summary>
    public bool ShowUpdateBanner => IsUpdating && !IsFailed;
    public string UpdateBannerText => _updateBannerText;

    public string ModeShortLabel => IsUpdating
        ? "正在更新"
        : !IsConnected || IsFailed
            ? "未连接"
            : IsViewOnly
                ? "仅观看"
                : !HasVideoFrame || !IsStreaming
                    ? "等待首帧"
                    : IsInputPaused ? "控制已暂停" : "鼠标控制";
    public string SessionCapsuleText => $"{SessionUser} · {ModeShortLabel}";
    public string DisconnectText => IsViewOnly ? "结束观看" : "断开";
    public string ModeStatusText
    {
        get
        {
            if (IsUpdating)
            {
                return _isPeerUpdating ? "被控端正在更新 · 等待自动重连" : "正在更新 · 远控会话已暂停";
            }
            if (!IsConnected || IsFailed)
            {
                return "未连接";
            }
            if (IsViewOnly)
            {
                return "仅观看 · 只读模式";
            }
            if (!HasVideoFrame || !IsStreaming)
            {
                return "等待首帧 · 输入未启用";
            }
            return IsInputPaused ? "鼠标控制 · 已暂停" : "鼠标控制 · 输入已开启";
        }
    }

    public bool IsInputPaused => _isInputPaused;
    public bool HasSasCapability => _hostCapabilities.Contains("sas", StringComparer.Ordinal);

    /// <summary>被控端是否声明音频采集能力（hello capabilities 含 audio）。</summary>
    public bool HasAudioCapability => _hostCapabilities.Contains(P2PRemote.Session.Host.HostCapabilities.Audio, StringComparer.Ordinal);

    /// <summary>被控端是否声明静音控制能力（hello capabilities 含 mute）。</summary>
    public bool HasMuteCapability => _hostCapabilities.Contains(P2PRemote.Session.Host.HostCapabilities.Mute, StringComparer.Ordinal);

    /// <summary>被控端是否声明键鼠锁能力（hello capabilities 含 input_lock）。</summary>
    public bool HasInputLockCapability => _hostCapabilities.Contains(P2PRemote.Session.Host.HostCapabilities.InputLock, StringComparer.Ordinal);

    /// <summary>被控端是否声明隐私屏能力（尽力而为；完整隐私屏需 IddCx，规划中）。</summary>
    public bool HasPrivacyScreenCapability => _hostCapabilities.Contains(P2PRemote.Session.Host.HostCapabilities.PrivacyScreen, StringComparer.Ordinal);
    public bool IsDesktopActive => IsConnected && !IsFailed && _hostDesktopState?.IsActive == true;
    public bool IsSecureDesktop => IsDesktopActive && _hostDesktopState?.SecureDesktop == true;
    public bool IsLoginDesktop => IsDesktopActive
        && string.Equals(_hostDesktopState?.DesktopKind, "winlogon", StringComparison.OrdinalIgnoreCase);
    public string SecureDesktopTitle => IsLoginDesktop ? "登录界面 · Winlogon" : "安全桌面";
    public bool InputAvailable => _hostDesktopState?.InputAvailable != false;
    public bool ClipboardAvailable => _hostDesktopState?.ClipboardAvailable != false;
    public bool ShowClipboardIsolated => IsSecureDesktop && !ClipboardAvailable;
    public bool CanToggleClipboard => !ShowClipboardIsolated;
    public string LoginInputText => IsViewOnly
        ? "仅观看 · 输入受限"
        : IsInputPaused
            ? "已暂停输入"
            : !InputAvailable ? "输入受限" : "可输入";
    public string LoginInputTooltip => IsViewOnly
        ? "仅观看模式不可操作登录界面；切换为「控制」后可输入。"
        : IsInputPaused
            ? "输入已暂停，可在控制中心恢复控制。"
            : !InputAvailable
                ? "被控端当前桌面未开放键鼠输入（安全桌面策略或助手未就绪）；仍可通过 Ctrl+Alt+Del 唤起安全桌面"
                : "登录界面可操作";
    public bool IsSasSending => _sasBusy;
    private bool IsLocalHostMode => !HasSasCapability
        && (_hostCapabilities.Contains("dxgi", StringComparer.Ordinal) || _hostCapabilities.Contains("gdi", StringComparer.Ordinal))
        && !_hostCapabilities.Contains("waiting_desktop", StringComparer.Ordinal);
    public bool CanSendSas => HasSasCapability && IsConnected && !IsFailed && !IsViewOnly && !_sasBusy
        && IsDesktopActive && IsStreaming;
    public string SasDisabledReason
    {
        get
        {
            if (!IsConnected || IsFailed)
            {
                return "未连接";
            }
            if (_sasBusy)
            {
                return "发送中…";
            }
            if (IsViewOnly)
            {
                return "仅观看不可用";
            }
            if (!HasSasCapability)
            {
                return IsLocalHostMode ? "本地模式不支持" : "需开机自启服务";
            }
            if (!IsDesktopActive || !IsStreaming)
            {
                return "桌面未就绪";
            }
            return string.Empty;
        }
    }
    public string SasButtonTooltip
    {
        get
        {
            if (CanSendSas)
            {
                return "发送 Ctrl+Alt+Del（由被控端 Session 0 服务调用 SendSAS）";
            }
            if (!IsConnected || IsFailed)
            {
                return "连接建立后可发送 Ctrl+Alt+Del";
            }
            if (_sasBusy)
            {
                return "正在请求被控端发送 Ctrl+Alt+Del…";
            }
            if (IsViewOnly)
            {
                return "仅观看模式不可发送 Ctrl+Alt+Del；切换为「控制」后可用";
            }
            if (!HasSasCapability)
            {
                return IsLocalHostMode
                    ? "本地兼容模式不支持 Ctrl+Alt+Del（开启开机自启服务后可用）"
                    : "当前被控端不支持 Ctrl+Alt+Del（需在被控端设置中开启开机自启服务）";
            }
            if (!IsDesktopActive || !IsStreaming)
            {
                return "当前桌面未就绪，恢复后可发送 Ctrl+Alt+Del";
            }
            return "发送 Ctrl+Alt+Del（由被控端 Session 0 服务调用 SendSAS）";
        }
    }
    public bool ShowRecoverySuccessChip => _showRecoverySuccessChip && !IsUpdating;
    public string? HostDesktopStateText => _hostDesktopState?.State;
    public bool IsStreaming => _waitMachine?.State == FirstFrameWaitState.Streaming;
    public bool IsWaitActive => _waitMachine is { IsOverlayVisible: true };
    public bool IsTimedOut => _waitMachine?.State == FirstFrameWaitState.TimedOut;
    public bool IsRetrying => _retryInProgress;
    public bool CanPauseControl => IsConnected && !IsFailed && !IsUpdating && IsControlMode && HasVideoFrame && IsStreaming;
    public bool CanSendInput => IsConnected && !IsFailed && !IsUpdating && !_sessionPausedByUpdate && IsControlMode && !IsInputPaused
        && _inputController is not null && HasVideoFrame && IsStreaming;
    public bool IsInputActive => CanSendInput;

    public string PauseControlText => IsInputPaused ? "恢复控制" : "暂停控制";

    public string InputStatusText
    {
        get
        {
            if (IsUpdating)
            {
                return "更新中";
            }
            if (!IsConnected || IsFailed)
            {
                return "未连接";
            }
            if (IsViewOnly)
            {
                return "仅观看";
            }
            if (!HasVideoFrame || !IsStreaming)
            {
                return "等待首帧";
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
            if (!HasVideoFrame || !IsStreaming)
            {
                return "已建立连接，等待首帧呈现并淡出完成后启用输入（信道 2）";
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
    public AsyncRelayCommand SendSasCommand { get; }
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
    public AsyncRelayCommand OpenTerminalCommand { get; }
    public AsyncRelayCommand ShellSendCommand { get; }
    public AsyncRelayCommand ShellKillCommand { get; }
    public RelayCommand ShellClearCommand { get; }
    public AsyncRelayCommand CloseShellCommand { get; }
    public AsyncRelayCommand OpenPortMapCommand { get; }
    public AsyncRelayCommand CaptureScreenCommand { get; }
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
    public bool ShowFailedOverlay => IsFailed && !IsUpdating && string.IsNullOrEmpty(RenderErrorText);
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

    /// <summary>可区分的错误码（如 APPROVAL_TIMEOUT / RELAY_ARQ_TIMEOUT / FIRST_FRAME_TIMEOUT / LAN_PORT_IN_USE）。</summary>
    public string ErrorCode
    {
        get => _errorCode;
        private set
        {
            if (SetProperty(ref _errorCode, value))
            {
                OnPropertyChanged(nameof(HasErrorCode));
            }
        }
    }

    public bool HasErrorCode => !string.IsNullOrEmpty(ErrorCode);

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

    // 首帧淡出完成进入 Streaming 前不显示浮动胶囊，避免误报“输入已开启/绿色信号”及遮挡等待层（FFW-04）。
    public bool ShowNetworkCapsule => ShowNetworkStatus && IsChromeVisible && IsConnected && !IsFailed && HasVideoFrame && IsStreaming;
    public bool ShowSessionCapsule => IsChromeVisible && !(IsFullscreen && HideOrbOnFullscreen) && IsConnected && !IsFailed && HasVideoFrame && IsStreaming;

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

    /// <summary>远端目录列表是否正在加载（控制面板空态文案用：加载中显示“正在加载”，失败/空目录不显示）。</summary>
    public bool IsFileListLoading
    {
        get => _isFileListLoading;
        private set => SetProperty(ref _isFileListLoading, value);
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

    // ===== 远程命令行面板（信道 4） =====
    public bool IsShellOpen
    {
        get => _isShellOpen;
        set => SetProperty(ref _isShellOpen, value);
    }

    public bool ShellRunning
    {
        get => _shellRunning;
        private set
        {
            if (SetProperty(ref _shellRunning, value))
            {
                ShellSendCommand.RaiseCanExecuteChanged();
                ShellKillCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(CanShellSend));
            }
        }
    }

    public bool ShellOpening
    {
        get => _shellOpening;
        private set => SetProperty(ref _shellOpening, value);
    }

    public string ShellInput
    {
        get => _shellInput;
        set
        {
            if (SetProperty(ref _shellInput, value ?? string.Empty))
            {
                ShellSendCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(CanShellSend));
            }
        }
    }

    public bool CanShellSend => ShellRunning && !string.IsNullOrEmpty(_shellInput);

    public string ShellStatusText
    {
        get => _shellStatusText;
        private set => SetProperty(ref _shellStatusText, value);
    }

    public string ShellOutputText
    {
        get
        {
            lock (_shellGate)
            {
                return _shellBuffer.ToString();
            }
        }
    }

    private void SetShellStatus(string text)
    {
        ShellStatusText = text;
    }

    private async Task OpenShellAsync()
    {
        if (_shellClient is null || !_isConnected)
        {
            _toast.Show("远程命令行需要已建立的远控会话", ToastKind.Warning, 2600);
            return;
        }
        if (_shellOpening)
        {
            return;
        }
        IsShellOpen = true;
        if (_shellRunning)
        {
            return;
        }
        ShellOpening = true;
        SetShellStatus("正在请求被控端打开命令行…");
        try
        {
            ShellOpenResult result = await _shellClient.OpenAsync(cols: 120, rows: 30).ConfigureAwait(true);
            if (result.Ok)
            {
                lock (_shellGate)
                {
                    _shellBuffer.Clear();
                }
                RenderShellBuffer(true);
                ShellRunning = true;
                SetShellStatus($"已连接被控端 {result.Shell ?? "shell"} · 输入命令后回车执行");
            }
            else
            {
                ShellRunning = false;
                SetShellStatus($"打开失败：{result.Error ?? result.ErrorCode ?? "未知错误"}");
            }
        }
        catch (Exception ex)
        {
            ShellRunning = false;
            SetShellStatus($"打开失败：{ex.Message}");
        }
        finally
        {
            ShellOpening = false;
        }
    }

    private async Task ShellSendAsync()
    {
        ShellClient? client = _shellClient;
        string line = ShellInput;
        if (client is null || !ShellRunning || string.IsNullOrEmpty(line))
        {
            return;
        }
        ShellInput = string.Empty;
        try
        {
            await client.SendStdinTextAsync(line).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _toast.Show($"命令发送失败：{ex.Message}", ToastKind.Warning, 2600);
        }
    }

    private async Task ShellKillAsync()
    {
        ShellClient? client = _shellClient;
        if (client is null)
        {
            return;
        }
        try
        {
            await client.SendKillAsync().ConfigureAwait(true);
            SetShellStatus("已请求结束命令行进程");
        }
        catch (Exception ex)
        {
            _toast.Show($"结束进程失败：{ex.Message}", ToastKind.Warning, 2600);
        }
    }

    private async Task CloseShellAsync()
    {
        IsShellOpen = false;
        ShellClient? client = _shellClient;
        if (client is not null && ShellRunning)
        {
            try
            {
                await client.SendCloseAsync().ConfigureAwait(true);
            }
            catch
            {
            }
        }
    }

    private void OnShellStdout(byte[] data) => AppendShellOutput(data);

    private void OnShellStderr(byte[] data) => AppendShellOutput(data);

    private void AppendShellOutput(byte[] data)
    {
        OnUi(() =>
        {
            char[] chars = new char[System.Text.Encoding.UTF8.GetMaxCharCount(data.Length)];
            int charCount;
            lock (_shellGate)
            {
                charCount = _shellDecoder.GetChars(data, 0, data.Length, chars, 0, flush: false);
                if (charCount > 0)
                {
                    _shellBuffer.Append(chars, 0, charCount);
                    TrimShellBufferLocked();
                }
            }
            RenderShellBuffer(false);
        });
    }

    private void TrimShellBufferLocked()
    {
        int maxChars = _shellClient?.MaxUiBufferBytes ?? (1024 * 1024);
        maxChars /= 2;
        if (_shellBuffer.Length > maxChars)
        {
            _shellBuffer.Remove(0, _shellBuffer.Length - maxChars);
        }
    }

    private void RenderShellBuffer(bool immediate)
    {
        if (immediate)
        {
            _shellRenderPending = false;
            OnPropertyChanged(nameof(ShellOutputText));
            return;
        }
        if (_shellRenderPending)
        {
            return;
        }
        _shellRenderPending = true;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            _shellRenderPending = false;
            OnPropertyChanged(nameof(ShellOutputText));
            return;
        }
        _ = dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(ShellRenderDebounceMs).ConfigureAwait(true);
            _shellRenderPending = false;
            OnPropertyChanged(nameof(ShellOutputText));
        });
    }

    private void OnShellExited(int code)
    {
        OnUi(() =>
        {
            ShellRunning = false;
            lock (_shellGate)
            {
                _shellBuffer.Append($"\n[进程已退出，退出码 {code}]\n");
            }
            RenderShellBuffer(true);
            SetShellStatus($"命令行进程已退出（code={code}）");
        });
    }

    private void OnShellHostError(string errorCode, string message)
    {
        OnUi(() =>
        {
            lock (_shellGate)
            {
                _shellBuffer.Append($"\n[被控端] {message}\n");
            }
            RenderShellBuffer(true);
            if (errorCode is "session_paused" or "shell_disabled" or "output_overflow" or "shell_closed")
            {
                ShellRunning = false;
            }
            SetShellStatus(message);
        });
    }

    private void OnShellClosed()
    {
        OnUi(() =>
        {
            ShellRunning = false;
            lock (_shellGate)
            {
                _shellBuffer.Append("\n[连接已断开，命令行通道关闭]\n");
            }
            RenderShellBuffer(true);
            SetShellStatus("连接已断开");
            IsShellOpen = true;
        });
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

    /// <summary>本机渲染缩放系数：缩放改造后控制端始终按「适应窗口」渲染（原 100-200% 本机缩放已改为被控端屏幕缩放）。</summary>
    public double ScaleFactor => 1.0;

    /// <summary>最近一帧视频宽度（物理像素），供窗口侧等比适配（避免 16:9 帧在 16:10 等不同宽高比屏幕上被裁切）。</summary>
    public double VideoFrameWidth => _hostWidth;

    /// <summary>最近一帧视频高度（物理像素）。</summary>
    public double VideoFrameHeight => _hostHeight;

    public int ScaleIndex
    {
        get => _scaleIndex;
        set
        {
            if (value < 0 || value >= ScaleNames.Length || value == _scaleIndex)
            {
                return;
            }
            _scaleIndex = value;
            OnPropertyChanged();
            NotifyDisplayChanged();
            if (value == 0)
            {
                // 适应窗口：仅本机渲染适应，不修改被控端缩放。
                _toast.Show("本机画面适应窗口（不改变被控端缩放）", ToastKind.Info, 2200);
            }
            else
            {
                _ = ApplyScaleAsync(ScalePercentValues[value], ScaleNames[value]);
            }
        }
    }

    private async Task ApplyScaleAsync(int scalePercent, string displayName)
    {
        var controller = _controller;
        if (controller is null || !IsConnected)
        {
            _toast.Show($"已选择被控端屏幕缩放 {displayName}（连接建立后应用到被控端并回执）", ToastKind.Info, 2600);
            return;
        }
        try
        {
            ControlMessage result = await controller.SetDisplayScaleAsync(scalePercent).ConfigureAwait(true);
            OnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }
                if (result.Ok == true)
                {
                    int readback = result.Display?.ScalePercent ?? 0;
                    _hostScalePercent = readback > 0 ? readback : scalePercent;
                    if (readback > 0 && readback != scalePercent)
                    {
                        _toast.Show($"被控端已写入缩放 {displayName}，回读实际生效 {_hostScalePercent}%（Windows 可能需注销后完全生效）", ToastKind.Warning, 4200);
                    }
                    else
                    {
                        _toast.Show($"被控端屏幕缩放已应用并回执：{_hostScalePercent}%", ToastKind.Success, 2600);
                    }
                }
                else
                {
                    _toast.Show($"被控端屏幕缩放失败：{result.ErrorText ?? "未知错误"}", ToastKind.Warning, 4200);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                if (!_disposed)
                {
                    _toast.Show($"缩放请求失败：{ex.Message}", ToastKind.Warning, 3200);
                }
            });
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
            _ = ApplyRenegotiateAsync(fps: _fps, label: $"{_fps} fps");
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
            int kbps = QualityBitrateKbps[value];
            _ = ApplyRenegotiateAsync(bitrateKbps: kbps > 0 ? kbps : null, label: $"{QualityNames[value]} · {QualityDetails[value]}");
        }
    }

    /// <summary>发送 video.renegotiate（帧率/码率热重配，下一关键帧生效）；失败回退并提示，不伪造成功。</summary>
    private async Task ApplyRenegotiateAsync(int? fps = null, int? bitrateKbps = null, string label = "")
    {
        var controller = _controller;
        if (controller is null || !IsConnected)
        {
            _toast.Show($"已选择 {label}（连接建立后重新协商生效）", ToastKind.Info, 2600);
            return;
        }
        try
        {
            ControlMessage result = await controller.SendVideoRenegotiateAsync(fps, bitrateKbps).ConfigureAwait(true);
            OnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }
                if (result.Ok == true)
                {
                    string applied = string.Join(" · ", new[]
                    {
                        result.AppliedFps is int af ? $"{af} fps" : null,
                        result.AppliedBitrateKbps is int ab ? $"{ab / 1000.0:F1} Mbps" : null,
                    }.Where(s => s is not null));
                    _toast.Show($"被控端编码参数已应用：{label}（{(string.IsNullOrEmpty(applied) ? "下一关键帧生效" : $"生效值 {applied}")}）", ToastKind.Success, 3200);
                }
                else
                {
                    _toast.Show($"{label} 协商失败，保持原参数：{result.ErrorText ?? "未知错误"}", ToastKind.Warning, 4200);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                if (!_disposed)
                {
                    _toast.Show($"{label} 协商请求失败：{ex.Message}", ToastKind.Warning, 3200);
                }
            });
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

    public string ScaleHeaderText => ScaleIndex == 0
        ? "本机 · 适应窗口"
        : $"被控端 · {ScaleNames[ScaleIndex]}";
    public string FpsHeaderText => $"{Fps} fps";
    public string QualityHeaderText => $"{QualityNames[QualityIndex]} · {QualityDetails[QualityIndex]}";

    public string DisplaySummary
    {
        get
        {
            var selected = Monitors.FirstOrDefault(m => m.IsSelected);
            if (selected is not null && selected.Width > 0)
            {
                return $"{selected.Title}（{selected.Width} × {selected.Height}）";
            }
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
                    _toast.Show($"虚拟屏不可用：{result.ErrorText ?? "被控端无法创建虚拟屏（未安装 RustDeskIddDriver 或驱动加载失败）"}", ToastKind.Warning, 4200);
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
        get => _soundEnabled;
        set
        {
            if (value == _soundEnabled || _featureToggleBusy)
            {
                OnPropertyChanged();
                return;
            }
            _ = SetSoundEnabledAsync(value);
        }
    }

    private async Task SetSoundEnabledAsync(bool value)
    {
        RemoteSessionController? controller = _controller;
        if (controller is null || !IsConnected)
        {
            OnPropertyChanged(nameof(SoundEnabled));
            _toast.Show("连接建立后可开启声音传输", ToastKind.Info, 2400);
            return;
        }
        if (!HasAudioCapability)
        {
            OnPropertyChanged(nameof(SoundEnabled));
            _toast.Show("被控端不支持音频回传（需被控端开启「允许音频采集」且为 Windows）", ToastKind.Warning, 3600);
            return;
        }
        _featureToggleBusy = true;
        try
        {
            if (value)
            {
                _audioClient ??= new AudioClientSession(_connection!, log: HandleLog);
                _audioRunTask ??= Task.Run(() => _audioClient.RunAsync(_cts!.Token), CancellationToken.None);
                ControlMessage result = await controller.SendAudioRequestAsync(true).ConfigureAwait(true);
                if (result.Ok == true)
                {
                    _audioPlayer ??= new WasapiAudioPlayer(_audioClient.Buffer, HandleLog);
                    try
                    {
                        await _audioPlayer.StartAsync().ConfigureAwait(true);
                        _soundEnabled = true;
                        _toast.Show("声音传输已开启（被控端系统声音经信道 6 回传）", ToastKind.Success, 2600);
                    }
                    catch (Exception ex)
                    {
                        _soundEnabled = false;
                        _toast.Show($"本机播放设备启动失败: {ex.Message}", ToastKind.Warning, 3600);
                    }
                }
                else
                {
                    _soundEnabled = false;
                    _toast.Show($"被控端无法开启音频采集：{result.ErrorText ?? "未知原因"}", ToastKind.Warning, 4200);
                }
            }
            else
            {
                try
                {
                    await controller.SendAudioRequestAsync(false).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    HandleLog($"[ui] 关闭音频采集请求失败: {ex.Message}");
                }
                if (_audioPlayer is not null)
                {
                    try
                    {
                        await _audioPlayer.StopAsync().ConfigureAwait(true);
                    }
                    catch
                    {
                    }
                }
                _soundEnabled = false;
                _toast.Show("声音传输已关闭", ToastKind.Info, 2200);
            }
        }
        catch (TimeoutException)
        {
            _soundEnabled = value ? _soundEnabled : false;
            _toast.Show("被控端音频请求超时（10s）", ToastKind.Warning, 3200);
        }
        catch (Exception ex)
        {
            _soundEnabled = false;
            _toast.Show($"声音传输请求失败: {ex.Message}", ToastKind.Warning, 3200);
        }
        finally
        {
            _featureToggleBusy = false;
            OnPropertyChanged(nameof(SoundEnabled));
        }
    }

    public bool HostMuted
    {
        get => _hostMuted;
        set
        {
            if (value == _hostMuted || _featureToggleBusy)
            {
                OnPropertyChanged();
                return;
            }
            _ = SetHostMutedAsync(value);
        }
    }

    private async Task SetHostMutedAsync(bool value)
    {
        RemoteSessionController? controller = _controller;
        if (controller is null || !IsConnected)
        {
            OnPropertyChanged(nameof(HostMuted));
            _toast.Show("连接建立后可请求被控端静音", ToastKind.Info, 2400);
            return;
        }
        if (!HasMuteCapability)
        {
            OnPropertyChanged(nameof(HostMuted));
            _toast.Show("被控端不支持静音控制（需被控端允许「远程静音」）", ToastKind.Warning, 3400);
            return;
        }
        _featureToggleBusy = true;
        try
        {
            ControlMessage result = await controller.SendHostMuteAsync(value).ConfigureAwait(true);
            if (result.Ok == true)
            {
                _hostMuted = result.Muted ?? value;
                _toast.Show(_hostMuted ? "被控端已静音（会话结束自动还原）" : "被控端已取消静音", ToastKind.Success, 2600);
            }
            else
            {
                OnPropertyChanged(nameof(HostMuted));
                _toast.Show($"被控端静音失败: {result.ErrorText ?? "未知原因"}", ToastKind.Warning, 3800);
            }
        }
        catch (TimeoutException)
        {
            OnPropertyChanged(nameof(HostMuted));
            _toast.Show("被控端静音请求超时（10s）", ToastKind.Warning, 3200);
        }
        catch (Exception ex)
        {
            OnPropertyChanged(nameof(HostMuted));
            _toast.Show($"被控端静音请求失败: {ex.Message}", ToastKind.Warning, 3200);
        }
        finally
        {
            _featureToggleBusy = false;
            OnPropertyChanged(nameof(HostMuted));
        }
    }

    public bool PrivacyScreen
    {
        get => _privacyScreenOn;
        set
        {
            if (value == _privacyScreenOn || _featureToggleBusy)
            {
                OnPropertyChanged();
                return;
            }
            _ = SetPrivacyScreenAsync(value);
        }
    }

    private async Task SetPrivacyScreenAsync(bool value)
    {
        RemoteSessionController? controller = _controller;
        if (controller is null || !IsConnected)
        {
            OnPropertyChanged(nameof(PrivacyScreen));
            _toast.Show("连接建立后可请求隐私屏", ToastKind.Info, 2400);
            return;
        }
        if (!HasPrivacyScreenCapability)
        {
            OnPropertyChanged(nameof(PrivacyScreen));
            _toast.Show("被控端未允许隐私屏（需被控端设置开启）；虚拟屏驱动（RustDeskIddDriver）已内置，可在显示屏子菜单创建虚拟屏", ToastKind.Warning, 4200);
            return;
        }
        _featureToggleBusy = true;
        try
        {
            ControlMessage result = await controller.SendPrivacyScreenAsync(value).ConfigureAwait(true);
            if (result.Ok == true)
            {
                _privacyScreenOn = value;
                _toast.Show(value
                    ? $"隐私屏已开启（{result.Mode ?? "尽力而为"}）：{result.Warning ?? "远端画面会受影响"}"
                    : "隐私屏已关闭", ToastKind.Info, 4200);
            }
            else
            {
                OnPropertyChanged(nameof(PrivacyScreen));
                _toast.Show($"隐私屏请求失败: {result.ErrorText ?? "未知原因"}", ToastKind.Warning, 4200);
            }
        }
        catch (TimeoutException)
        {
            OnPropertyChanged(nameof(PrivacyScreen));
            _toast.Show("隐私屏请求超时（10s）", ToastKind.Warning, 3200);
        }
        catch (Exception ex)
        {
            OnPropertyChanged(nameof(PrivacyScreen));
            _toast.Show($"隐私屏请求失败: {ex.Message}", ToastKind.Warning, 3200);
        }
        finally
        {
            _featureToggleBusy = false;
            OnPropertyChanged(nameof(PrivacyScreen));
        }
    }

    public bool LockHostInput
    {
        get => _lockHostInputOn;
        set
        {
            if (value == _lockHostInputOn || _featureToggleBusy)
            {
                OnPropertyChanged();
                return;
            }
            _ = SetLockHostInputAsync(value);
        }
    }

    private async Task SetLockHostInputAsync(bool value)
    {
        RemoteSessionController? controller = _controller;
        if (controller is null || !IsConnected)
        {
            OnPropertyChanged(nameof(LockHostInput));
            _toast.Show("连接建立后可请求锁定被控端键鼠", ToastKind.Info, 2400);
            return;
        }
        if (!HasInputLockCapability)
        {
            OnPropertyChanged(nameof(LockHostInput));
            _toast.Show("被控端未允许锁定键鼠（安全敏感，需被控端设置显式开启）", ToastKind.Warning, 4200);
            return;
        }
        _featureToggleBusy = true;
        try
        {
            ControlMessage result = await controller.SendHostLockAsync(value).ConfigureAwait(true);
            if (result.Ok == true)
            {
                _lockHostInputOn = value;
                _toast.Show(value
                    ? "已锁定被控端键鼠（心跳中断/会话结束将自动释放）"
                    : "已解锁被控端键鼠", ToastKind.Success, 3000);
            }
            else
            {
                OnPropertyChanged(nameof(LockHostInput));
                _toast.Show($"锁定被控端键鼠失败: {result.ErrorText ?? "未知原因"}", ToastKind.Warning, 4200);
            }
        }
        catch (TimeoutException)
        {
            OnPropertyChanged(nameof(LockHostInput));
            _toast.Show("键鼠锁请求超时（10s）；被控端看门狗将自行释放", ToastKind.Warning, 3800);
        }
        catch (Exception ex)
        {
            OnPropertyChanged(nameof(LockHostInput));
            _toast.Show($"键鼠锁请求失败: {ex.Message}", ToastKind.Warning, 3200);
        }
        finally
        {
            _featureToggleBusy = false;
            OnPropertyChanged(nameof(LockHostInput));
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

    /// <summary>鼠标模式：0=远程（事件直接注入）/ 1=本地（暂停注入并释放按键）/ 2=触控（单指触摸映射）。</summary>
    public int MouseModeIndex
    {
        get => _mouseModeIndex;
        set
        {
            int mode = Math.Clamp(value, 0, 2);
            if (mode == _mouseModeIndex)
            {
                OnPropertyChanged();
                return;
            }
            // 触控指针按下中切换模式：补发左键抬起，防止被控端卡住左键
            InputEvent? touchRelease = _touchMapper.Release();
            if (touchRelease is not null)
            {
                _inputController?.SendMouseButton(MouseButton.Left, down: false, touchRelease.Value.X, touchRelease.Value.Y);
            }
            _mouseModeIndex = mode;
            UpdateInputGate();
            HandleLog($"[ui] 鼠标模式切换: {mode switch { 0 => "远程", 1 => "本地", _ => "触控" }}");
            OnPropertyChanged();
        }
    }

    // ===== 显示屏切换（display.request / list_monitors + set_monitor）=====
    private bool _switchingMonitor;
    public ObservableCollection<RemoteMonitorModel> Monitors { get; } = new();
    public bool MonitorsLoaded => Monitors.Count > 0;
    public string MonitorsSummary => Monitors.Count == 0 ? "连接后自动获取被控端显示器列表" : $"被控端共 {Monitors.Count} 块显示器";

    private async Task LoadMonitorsAsync()
    {
        var controller = _controller;
        if (controller is null || !IsConnected)
        {
            return;
        }
        try
        {
            ControlMessage result = await controller.ListHostMonitorsAsync().ConfigureAwait(true);
            if (result.Monitors is not { Length: > 0 } list)
            {
                OnUi(() =>
                {
                    if (!_disposed)
                    {
                        _toast.Show("被控端未上报显示器列表（旧版本被控端或无多屏）", ToastKind.Info, 2600);
                    }
                });
                return;
            }
            OnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }
                int previous = SelectedMonitorIndexInternal;
                Monitors.Clear();
                foreach (var m in list)
                {
                    var model = new RemoteMonitorModel(m)
                    {
                        IsSelected = previous < 0 ? m.IsCurrentCaptureTarget || m.IsPrimary : m.Index == previous,
                    };
                    model.SelectRequested += async self => await SelectMonitorAsync(self).ConfigureAwait(false);
                    Monitors.Add(model);
                }
                OnPropertyChanged(nameof(MonitorsLoaded));
                OnPropertyChanged(nameof(MonitorsSummary));
                OnPropertyChanged(nameof(DisplaySummary));
            });
        }
        catch (Exception ex)
        {
            HandleLog($"[ui] 获取被控端显示器列表失败: {ex.Message}");
        }
    }

    private int SelectedMonitorIndexInternal => Monitors.FirstOrDefault(m => m.IsSelected)?.Index ?? -1;

    private async Task SelectMonitorAsync(RemoteMonitorModel monitor)
    {
        if (monitor.IsSelected || _switchingMonitor)
        {
            return;
        }
        var controller = _controller;
        if (controller is null || !IsConnected)
        {
            _toast.Show("连接建立后可切换采集显示器", ToastKind.Info, 2400);
            monitor.IsSelected = !monitor.IsSelected;
            return;
        }
        _switchingMonitor = true;
        try
        {
            ControlMessage result = await controller.SetHostMonitorAsync(monitor.Index).ConfigureAwait(true);
            OnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }
                if (result.Ok == true)
                {
                    foreach (var m in Monitors)
                    {
                        m.IsSelected = m.Index == monitor.Index;
                        m.Refresh(result.Monitors?.FirstOrDefault(x => x.Index == m.Index));
                    }
                    OnPropertyChanged(nameof(DisplaySummary));
                    _toast.Show($"已切换到显示屏 {monitor.Index + 1}（{monitor.Summary}）", ToastKind.Success, 2800);
                }
                else
                {
                    monitor.IsSelected = false;
                    _toast.Show($"切换显示器失败：{result.ErrorText ?? "未知错误"}", ToastKind.Warning, 4200);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                if (!_disposed)
                {
                    monitor.IsSelected = false;
                    _toast.Show($"切换显示器请求失败：{ex.Message}", ToastKind.Warning, 3200);
                }
            });
        }
        finally
        {
            _switchingMonitor = false;
        }
    }

    // ===== 截屏保存（真实解码帧 NV12 → PNG）=====
    private bool _isCapturingScreen;

    private async Task CaptureScreenAsync()
    {
        var controller = _controller;
        if (controller is null || !HasVideoFrame || _isCapturingScreen)
        {
            if (!_isCapturingScreen)
            {
                _toast.Show("需画面呈现后才可截屏保存", ToastKind.Info, 2200);
            }
            return;
        }
        _isCapturingScreen = true;
        try
        {
            VideoFrameSnapshot? snapshot = await controller.CaptureLatestFrameAsync(TimeSpan.FromMilliseconds(800)).ConfigureAwait(true);
            if (snapshot is null || snapshot.Nv12.Length == 0)
            {
                _toast.Show("未能取到当前解码帧（稍后重试）", ToastKind.Warning, 2600);
                return;
            }
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "保存远程屏幕截图",
                Filter = "PNG 图片|*.png",
                FileName = $"P2PRemote_{DateTime.Now:yyyyMMdd_HHmmss}_{snapshot.Width}x{snapshot.Height}.png",
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }
            string path = dialog.FileName;
            VideoFrameSnapshot frame = snapshot;
            await Task.Run(() =>
            {
                byte[] bgra = Nv12ToBgra(frame.Nv12, frame.Width, frame.Height, frame.YStride, frame.UvStride);
                WritePng(bgra, frame.Width, frame.Height, path);
            }).ConfigureAwait(true);
            HandleLog($"[ui] 截屏已保存: {path}（{snapshot.Width}×{snapshot.Height}）");
            _toast.Show($"截屏已保存：{path}", ToastKind.Success, 3200);
        }
        catch (Exception ex)
        {
            _toast.Show($"截屏保存失败：{ex.Message}", ToastKind.Error, 3600);
        }
        finally
        {
            _isCapturingScreen = false;
        }
    }

    /// <summary>NV12 → BGRA（BT.601，与渲染管线 VideoProcessor 默认色彩空间一致口径）。</summary>
    internal static byte[] Nv12ToBgra(byte[] nv12, int width, int height, int yStride, int uvStride)
    {
        var bgra = new byte[width * height * 4];
        int uvHeight = height / 2;
        for (int y = 0; y < height; y++)
        {
            int yRow = y * yStride;
            int uvRow = (y / 2) * uvStride + yStride * height;
            int outRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int yy = nv12[yRow + x];
                int u = nv12[uvRow + (x & ~1)] - 128;
                int v = nv12[uvRow + (x | 1)] - 128;
                int c = yy;
                int d = u;
                int e = v;
                int r = (298 * c + 409 * e + 128) >> 8;
                int g = (298 * c - 100 * d - 208 * e + 128) >> 8;
                int b = (298 * c + 516 * d + 128) >> 8;
                int o = outRow + x * 4;
                bgra[o] = (byte)Math.Clamp(b, 0, 255);
                bgra[o + 1] = (byte)Math.Clamp(g, 0, 255);
                bgra[o + 2] = (byte)Math.Clamp(r, 0, 255);
                bgra[o + 3] = 255;
            }
        }
        return bgra;
    }

    private static void WritePng(byte[] bgra, int width, int height, string path)
    {
        var bitmap = new System.Windows.Media.Imaging.WriteableBitmap(
            width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), bgra, width * 4, 0);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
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
        if (_updateCoordinator?.IsForcedUpdatePending == true)
        {
            const string title = "需要先完成强制更新";
            const string message = "检测到强制更新，未完成更新前无法发起新的远控。";
            const string hint = "请在设置「软件更新」中完成强制更新后重试。";
            int blockedAttempt = reuseAttempt ? _attemptId : BeginAttempt("需要先完成强制更新…");
            FailWaitAttempt(blockedAttempt, title, message, hint);
            SetFailed(title, message, hint);
            HandleLog("[ui] 强制待更新期间阻断发起新远控");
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
            if (_silentReconnect)
            {
                IsConnecting = false;
                return;
            }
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
        DiagEvent("connect_attempt_start", attemptId, null,
            ("local_device", DiagnosticMask.DeviceId(session.DeviceId)),
            ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
            ("view_only", _request.IsViewOnly),
            ("assist", _request.IsAssist),
            ("has_password", !string.IsNullOrEmpty(_request.ConnectionPassword)),
            ("reuse_attempt", reuseAttempt));

        try
        {
            LanDirectOptions? lanOptions = BuildLanOptions(session);
            int capturedAttempt = attemptId;
            // 复用进程内同一 device_id 的常驻设备端点（与被控端监听共用单 socket / 注册，避免临时 socket 覆盖常驻端点）。
            LocalDeviceEndpoint endpoint = LocalDeviceEndpointRegistry.Acquire(
                session.DeviceId,
                session.DeviceSecret,
                ServerEndpoints.Default,
                lanOptions,
                HandleLog);
            _localEndpoint = endpoint;
            _endpointSessionLease = await endpoint.AcquireSessionAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(true);
            var negotiator = new ConnectionNegotiator(
                log: HandleLog,
                lan: lanOptions,
                onProgress: progress => OnUi(() => ApplyConnectionProgress(capturedAttempt, progress)),
                relayEnabled: _settings.Current.RelayEnabled);
            var conn = await negotiator.ConnectOnEndpointAsync(
                endpoint,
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
            _sessionPause = new SessionPauseState();
            _sameAccount = negotiator.LastSameOwner ?? !_request.IsAssist;
            ConnectionPath path = negotiator.LastPathKind != ConnectionPath.Unknown
                ? negotiator.LastPathKind
                : ConnectionPathExtensions.FromLastPath(negotiator.LastPath);
            _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, DevicePresence.Online);
            ConnectionTypeText = path.ToConnectionTypeText();
            _transportConnectedAtMs = Now().TotalMilliseconds;
            DiagEvent("connect_attempt_connected", attemptId, null,
                ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
                ("path", path.ToString()),
                ("auth_mode", negotiator.LastAuthMode),
                ("same_account", _sameAccount),
                ("arq_session", $"0x{conn.SessionId:X8}"),
                ("elapsed_ms", _waitMachine?.Elapsed.TotalMilliseconds ?? 0));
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
                helloTimeout: Timeout.InfiniteTimeSpan,
                agentVersion: P2PRemote.App.Infrastructure.BuildInfo.Version);
            _controller = controller;
            controller.HostHelloReceived += hello => OnUi(() => ApplyHostHello(capturedAttempt, hello));
            controller.DesktopStateReceived += state => OnUi(() => ApplyHostDesktopState(capturedAttempt, state));
            controller.SessionUpdatingReceived += msg => OnUi(() => OnHostUpdating(capturedAttempt, msg));
            controller.ByeReceived += msg =>
            {
                if (string.Equals(msg.ByeReason ?? msg.Reason, "updating", StringComparison.OrdinalIgnoreCase) || msg.Updating == true)
                {
                    OnUi(() => OnHostUpdating(capturedAttempt, msg));
                }
            };
            controller.SessionPauseReceived += msg => OnUi(() => OnHostPausedByPeer(capturedAttempt, msg));
            controller.SessionResumed += msg => OnUi(() => OnHostResumed(capturedAttempt));
            controller.HostLockStateReceived += msg => OnUi(() =>
            {
                // 被控端看门狗/会话收尾强制释放键鼠锁：复位 UI 开关并提示
                if (_lockHostInputOn)
                {
                    _lockHostInputOn = false;
                    OnPropertyChanged(nameof(LockHostInput));
                    _toast.Show($"被控端键鼠锁已由被控端释放（{msg.Reason ?? msg.Code ?? "未知原因"}）", ToastKind.Warning, 4200);
                }
            });
            controller.ErrorReceived += msg =>
            {
                if (msg.Updating == true)
                {
                    OnUi(() => OnHostUpdating(capturedAttempt, msg));
                    return;
                }
                string? errorCode = msg.ErrorCode ?? msg.Code;
                if (string.IsNullOrEmpty(errorCode))
                {
                    return;
                }
                OnUi(() =>
                {
                    if (IsAttemptCurrent(capturedAttempt))
                    {
                        HandleConnectError(capturedAttempt, new HostErrorException(
                            errorCode,
                            msg.Message ?? "被控端报告会话错误",
                            msg.Retryable == true));
                    }
                });
            };

            _runTask = Task.Run(async () =>
            {
                try
                {
                    await controller.RunAsync(ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        bool peerUpdating = controller.HostUpdating
                            || string.Equals(controller.ByeReason, "updating", StringComparison.OrdinalIgnoreCase);
                        OnUi(() =>
                        {
                            if (peerUpdating)
                            {
                                OnPeerUpdateDisconnected(capturedAttempt);
                            }
                            else
                            {
                                OnSessionEnded(capturedAttempt, "会话已结束", "被控端已断开连接或视频流已结束。", "可点击「重试」重新连接，或返回设备列表。");
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        bool peerUpdating = controller.HostUpdating
                            || string.Equals(controller.ByeReason, "updating", StringComparison.OrdinalIgnoreCase);
                        OnUi(() =>
                        {
                            if (peerUpdating)
                            {
                                OnPeerUpdateDisconnected(capturedAttempt);
                            }
                            else
                            {
                                OnSessionEnded(capturedAttempt, "会话异常", ex.Message, "视频流传输中断，可尝试重试。");
                            }
                        });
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
        // 顶栏连接类型与等待层路径 chip 使用同一快照：候选阶段显示“LAN Direct · 连接中”等，避免只显示“连接中”（FFW-09）。
        FirstFrameWaitSnapshot snapshot = _waitMachine.Snapshot;
        if (progress.Sequence > 0)
        {
            ConnectionTypeText = ResolveConnectionTypeText(snapshot);
        }
        PublishWaitState(attemptId);
    }

    /// <summary>顶层工具栏连接类型与等待层路径 chip 同源映射（FFW-09）。</summary>
    internal static string ResolveConnectionTypeText(FirstFrameWaitSnapshot snapshot)
    {
        if (snapshot.ConfirmedPath is ConnectionPath confirmed && confirmed != ConnectionPath.Unknown)
        {
            return confirmed.ToConnectionTypeText();
        }
        return FirstFrameWaitViewModel.PathDisplayText(snapshot);
    }

    private void ApplyHostHello(int attemptId, ControlMessage hello)
    {
        if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
        {
            return;
        }
        UpdateHostCapabilities();
        if (hello.DesktopState is not null)
        {
            _hostDesktopState = hello.DesktopState;
            if (hello.DesktopState.IsActive)
            {
                _waitMachine.DesktopActive(Now());
            }
            OnPropertyChanged(nameof(HostDesktopStateText));
            NotifyDesktopDerived();
        }
        if (_waitMachine.State is FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut
            or FirstFrameWaitState.WaitingForDesktop)
        {
            _helloAtMs = Now().TotalMilliseconds;
            _waitMachine.HostHelloReceived(hello.Width, hello.Height, hello.Fps, hello.Encoder, hello.Hardware, hello.Reason, Now());
            PublishWaitState(attemptId);
        }
        if (!string.IsNullOrEmpty(hello.Encoder))
        {
            HostEncoderText = $"{hello.Encoder}{(hello.Hardware == true ? " · 硬件" : " · 软件")}";
            string size = hello.Width is > 0 && hello.Height is > 0 ? $" · {hello.Width}×{hello.Height}" : string.Empty;
            Wait.SetHostInfo($"编码器：{HostEncoderText}{size}");
        }
        if (hello.DesktopState is { } ds)
        {
            HandleLog($"[ui] 收到被控端 hello：桌面状态={ds.State} 类型={ds.DesktopKind} 来源={ds.CaptureSource} 世代={ds.HelperGeneration}");
        }
    }

    private void UpdateHostCapabilities()
    {
        string[] caps = _controller?.HostCapabilities ?? Array.Empty<string>();
        if (caps.SequenceEqual(_hostCapabilities, StringComparer.Ordinal))
        {
            return;
        }
        _hostCapabilities = caps;
        NotifyDesktopDerived();
    }

    private void NotifyDesktopDerived()
    {
        OnPropertyChanged(nameof(HasSasCapability));
        OnPropertyChanged(nameof(HasAudioCapability));
        OnPropertyChanged(nameof(HasMuteCapability));
        OnPropertyChanged(nameof(HasInputLockCapability));
        OnPropertyChanged(nameof(HasPrivacyScreenCapability));
        OnPropertyChanged(nameof(IsDesktopActive));
        OnPropertyChanged(nameof(IsSecureDesktop));
        OnPropertyChanged(nameof(IsLoginDesktop));
        OnPropertyChanged(nameof(SecureDesktopTitle));
        OnPropertyChanged(nameof(InputAvailable));
        OnPropertyChanged(nameof(ClipboardAvailable));
        OnPropertyChanged(nameof(ShowClipboardIsolated));
        OnPropertyChanged(nameof(CanToggleClipboard));
        OnPropertyChanged(nameof(LoginInputText));
        OnPropertyChanged(nameof(LoginInputTooltip));
        OnPropertyChanged(nameof(IsSasSending));
        OnPropertyChanged(nameof(CanSendSas));
        OnPropertyChanged(nameof(SasDisabledReason));
        OnPropertyChanged(nameof(SasButtonTooltip));
        SendSasCommand.RaiseCanExecuteChanged();
    }

    private void ApplyHostDesktopState(int attemptId, DesktopStateWire state)
    {
        if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
        {
            return;
        }
        UpdateHostCapabilities();
        _hostDesktopState = state;
        OnPropertyChanged(nameof(HostDesktopStateText));
        NotifyDesktopDerived();
        if (state.IsActive)
        {
            AdvanceWaitState(attemptId, m => m.DesktopActive(Now()));
            return;
        }
        string detail = state.State switch
        {
            "switching" => "被控端正在切换桌面/会话，画面稍后自动恢复…",
            "waiting_for_login" => "等待被控端用户登录或桌面可用…",
            "helper_unavailable" => "被控端桌面助手正在恢复，网络连接保持…",
            _ => "被控端暂无可用桌面，等待恢复…",
        };
        HandleLog($"[ui] 被控端桌面状态：{state.State}（{state.Reason ?? "无原因"}）");
        // 切换/无桌面时暂停输入、清空旧画面，不显示旧桌面或黑帧。
        HasVideoFrame = false;
        ShowVideoSurface = false;
        if (!state.IsActive)
        {
            UpdateInputGate();
        }
        AdvanceWaitState(attemptId, m => m.DesktopWaiting(
            state.State ?? "no_desktop",
            state.Reason,
            state.DesktopKind,
            state.RetryAfterMs,
            Now(),
            detail));
    }

    private async Task SendSasAsync()
    {
        if (_sasBusy)
        {
            return;
        }
        RemoteSessionController? controller = _controller;
        if (controller is null || !HasSasCapability)
        {
            _toast.Show(SasButtonTooltip, ToastKind.Warning, 3000);
            return;
        }
        _sasBusy = true;
        NotifyDesktopDerived();
        try
        {
            ControlMessage result = await controller.SendSasAsync().ConfigureAwait(true);
            if (result.Ok == true)
            {
                HandleLog("[ui] 已发送 Ctrl+Alt+Del（SendSAS）");
                _toast.Show("已发送 Ctrl+Alt+Del", ToastKind.Success, 2200);
            }
            else
            {
                string error = result.ErrorText ?? "被控端拒绝/发送失败";
                HandleLog($"[ui] Ctrl+Alt+Del 失败: {error}");
                _toast.Show($"Ctrl+Alt+Del 失败：{error}", ToastKind.Error, 3600);
            }
        }
        catch (Exception ex)
        {
            HandleLog($"[ui] Ctrl+Alt+Del 异常: {ex.Message}");
            _toast.Show($"Ctrl+Alt+Del 失败：{ex.Message}", ToastKind.Error, 3600);
        }
        finally
        {
            _sasBusy = false;
            NotifyDesktopDerived();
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
        if (state == FirstFrameWaitState.Streaming && Wait.ConsumeRecoveryCompleted())
        {
            TriggerRecoverySuccessChip(attemptId);
        }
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
            if (state == FirstFrameWaitState.TimedOut)
            {
                ErrorCode = DiagnosticCodes.FirstFrameTimeout;
                DiagEvent("first_frame_timeout", attemptId, DiagnosticCodes.FirstFrameTimeout,
                    ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
                    ("path", ConnectionTypeText),
                    ("elapsed_ms", snapshot.Elapsed.TotalMilliseconds));
            }
            if (state == FirstFrameWaitState.Streaming)
            {
                UpdateInputGate();
                RestartHideTimer();
            }
            else if (state is FirstFrameWaitState.Fading or FirstFrameWaitState.Failed or FirstFrameWaitState.Cancelled)
            {
                UpdateInputGate();
            }
            if (state == FirstFrameWaitState.WaitingForDesktop)
            {
                NotifyDesktopDerived();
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
            or FirstFrameWaitState.WaitingForDesktop or FirstFrameWaitState.TimedOut })
        {
            return;
        }
        int attemptId = _attemptId;
        // 先隐藏预显示的原生视频子窗口，再关闭覆盖层/关闭窗口，避免黑窗先暴露（FFW-07）。
        HasVideoFrame = false;
        ShowVideoSurface = false;
        _waitMachine.Cancel();
        PublishWaitState(attemptId);
        HandleLog("[ui] 用户取消等待首帧，关闭远控窗口");
        RequestClose?.Invoke();
    }

    private void TriggerRecoverySuccessChip(int attemptId)
    {
        try
        {
            _recoveryChipCts?.Cancel();
            _recoveryChipCts?.Dispose();
        }
        catch
        {
        }
        var cts = new CancellationTokenSource();
        _recoveryChipCts = cts;
        _showRecoverySuccessChip = true;
        OnPropertyChanged(nameof(ShowRecoverySuccessChip));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1800, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (cts.IsCancellationRequested)
            {
                return;
            }
            OnUi(() =>
            {
                if (cts.IsCancellationRequested || attemptId != _attemptId)
                {
                    return;
                }
                _showRecoverySuccessChip = false;
                OnPropertyChanged(nameof(ShowRecoverySuccessChip));
            });
        });
    }

    private void ResetRecoverySuccessChip()
    {
        try
        {
            _recoveryChipCts?.Cancel();
            _recoveryChipCts?.Dispose();
        }
        catch
        {
        }
        _recoveryChipCts = null;
        if (_showRecoverySuccessChip)
        {
            _showRecoverySuccessChip = false;
            OnPropertyChanged(nameof(ShowRecoverySuccessChip));
        }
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

    private void ResetTransientState(bool preserveUpdating = false)
    {
        _waitTimer.Stop();
        ResetRecoverySuccessChip();
        _waitMachine = null;
        _lastPublishedWaitState = null;
        Wait.SetHostInfo(string.Empty);
        IsFailed = false;
        IsConnecting = false;
        IsConnected = false;
        _transportConnectedAtMs = -1;
        _helloAtMs = -1;
        HasVideoFrame = false;
        ShowVideoSurface = false;
        ErrorTitle = string.Empty;
        ErrorMessage = string.Empty;
        ErrorHint = string.Empty;
        ErrorCode = string.Empty;
        RenderErrorText = string.Empty;
        ConnectionTypeText = "连接中";
        LatencyText = "-- ms";
        NetworkFpsText = "-- fps";
        ResolutionChipText = "—";
        HostEncoderText = string.Empty;
        _hostWidth = 0;
        _hostHeight = 0;
        _monitorOff = false;
        _virtualDisplayOn = false;
        _displayStateSynced = false;
        OnPropertyChanged(nameof(MonitorOffOn));
        OnPropertyChanged(nameof(VirtualDisplayOn));
        // 音频/静音/隐私屏/键鼠锁：会话切换时复位为关闭（被控端侧还原由 host 会话收尾负责）
        _soundEnabled = false;
        _hostMuted = false;
        _privacyScreenOn = false;
        _lockHostInputOn = false;
        _featureToggleBusy = false;
        _mouseModeIndex = 0;
        _touchMapper.Release();
        OnPropertyChanged(nameof(SoundEnabled));
        OnPropertyChanged(nameof(HostMuted));
        OnPropertyChanged(nameof(PrivacyScreen));
        OnPropertyChanged(nameof(LockHostInput));
        OnPropertyChanged(nameof(MouseModeIndex));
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
        if (!preserveUpdating)
        {
            CancelPeerReconnect();
            _isPeerUpdating = false;
            _silentReconnect = false;
            if (!_sessionPausedByUpdate)
            {
                _isUpdatingLocal = false;
                _updateBannerText = string.Empty;
            }
            NotifyUpdatingChanged();
        }
        NotifyDisplayChanged();
        NotifyConnectionFlags();
        NotifyInputState();
        OnPropertyChanged(nameof(ResolutionHeaderText));
        OnPropertyChanged(nameof(DisplaySummary));
    }

    private void NotifyUpdatingChanged()
    {
        OnPropertyChanged(nameof(IsUpdating));
        OnPropertyChanged(nameof(IsPeerUpdating));
        OnPropertyChanged(nameof(ShowUpdateBanner));
        OnPropertyChanged(nameof(ShowRecoverySuccessChip));
        OnPropertyChanged(nameof(UpdateBannerText));
        OnPropertyChanged(nameof(ModeShortLabel));
        OnPropertyChanged(nameof(SessionCapsuleText));
        OnPropertyChanged(nameof(ModeStatusText));
        OnPropertyChanged(nameof(InputStatusText));
        OnPropertyChanged(nameof(CanPauseControl));
        OnPropertyChanged(nameof(CanSendInput));
        OnPropertyChanged(nameof(IsInputActive));
        UpdateInputGate();
    }

    private void HandleConnectError(int attemptId, Exception ex)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        if (_silentReconnect)
        {
            // 被控端更新后自动重连中的瞬时失败不呈现为断线错误，由重连循环继续重试。
            IsConnecting = false;
            StatusText = "被控端正在更新，等待自动重连…";
            HandleLog($"[ui] 被控端更新中重连暂未成功（将自动重试）: {ex.Message}");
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
            case RelayDisabledException relayDisabled:
                title = "中继已禁用";
                message = relayDisabled.Message;
                hint = "中继服务器带宽受限，默认仅使用 LAN/打洞直连；当前网络无法直连。请检查双方网络（同一局域网或可打洞的 NAT），或在设置页「允许中继回退」开启后重试。";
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
            case LanPortInUseException portEx:
                title = "LAN 端口被占用";
                message = portEx.Message;
                hint = "UDP 47820 被其他程序或另一 P2PRemote 实例占用（独占绑定）；请关闭占用程序，或在设置中将 LAN 直连设为关闭后重试。";
                break;
            case LanConnectException lanEx:
                title = "局域网连接失败";
                message = lanEx.Message;
                hint = "请检查局域网发现端口 UDP 47820 与防火墙（公用网络需放行本地子网规则，可在设置页一键启用）。";
                break;
            case HostErrorException hostErr:
                string hostCode = (hostErr.Code ?? string.Empty).Trim().ToLowerInvariant();
                (title, message, hint) = hostCode switch
                {
                    "approval_timeout" => (
                        "被控端确认超时（10 秒）",
                        hostErr.Message,
                        "被控端在 10 秒内未点击「允许」。请让对方在看到弹窗时及时确认；若被控端未弹窗，请确认其处于交互桌面且 P2PRemote 弹窗可见（Ask 策略 10 秒预算）。"),
                    "approval_denied" => (
                        "被控端已拒绝连接",
                        hostErr.Message,
                        "请让对方重新发起允许，或将对方设备的准入策略调整为允许。"),
                    "approval_unavailable" => (
                        "被控端无人确认",
                        hostErr.Message,
                        "被控端为 Ask 策略但当前无交互桌面可弹窗（锁屏/无人值守）；请让对方登录桌面并保持 P2PRemote 运行，或改用 Allow 策略。"),
                    "policy_off" => (
                        "被控端已关闭连接策略",
                        hostErr.Message,
                        "请联系对方在被控端「被控」设置中开启连接策略。"),
                    _ => (
                        "被控端拒绝连接",
                        hostErr.Message,
                        $"请检查被控端策略与状态后重试（错误码：{DiagnosticCodes.NormalizeHostErrorCode(hostErr.Code)}）。"),
                };
                break;
            case ConnectionTimeoutException timeoutWithCode:
                (title, message, hint) = timeoutWithCode.Code switch
                {
                    DiagnosticCodes.RelayArqTimeout => (
                        "中继数据通道握手超时（5 秒）",
                        timeoutWithCode.Message,
                        "打洞/中继信令已就绪（两侧 ready=2），但中继上的 ARQ 可靠握手未在 5 秒内完成：可能对端被防火墙拦截、NAT 映射失效或中继拥塞；请重试。"),
                    DiagnosticCodes.RelayReadyTimeout => (
                        "中继信令超时（10 秒）",
                        timeoutWithCode.Message,
                        "服务端未在 10 秒内确认双方已登记（0x03 ready=2）；请检查本机到打洞/中继服务端的 UDP 连通性后重试。"),
                    DiagnosticCodes.LanArqTimeout => (
                        "局域网直连握手超时（5 秒）",
                        timeoutWithCode.Message,
                        "LAN 发现与准入已通过，但 ARQ 可靠握手未在 5 秒内完成；可能被防火墙/AP 隔离拦截了回程 UDP，请检查网络后重试。"),
                    DiagnosticCodes.ArqHandshakeTimeout => (
                        "直连握手超时（5 秒）",
                        timeoutWithCode.Message,
                        "直连 ARQ 握手未在 5 秒预算内完成；请重试或检查双方防火墙。"),
                    _ => (
                        "连接超时",
                        timeoutWithCode.Message,
                        "请在预算时间内重试，并检查网络与防火墙。"),
                };
                break;
            case DeviceEndpointBusyException busyEx:
                title = "本机占用中";
                message = busyEx.Message;
                hint = "本机正在被远程控制或已有远程会话，请关闭当前会话后重试。";
                break;
            case PunchException punchEx:
                title = "无法建立连接";
                message = punchEx.Message;
                hint = "请确认对方设备在线并运行 P2PRemote；同账号免密或跨账号设备码+密码授权后均可发起。";
                // 仅当服务端明确判定目标设备不在线时才标记离线；本机未注册、限速、服务端异常等不代表目标离线。
                if (punchEx.ServerError.Contains("目标设备不在线", StringComparison.Ordinal))
                {
                    _request.ReportDevicePresence?.Invoke(_request.Device.DeviceId, DevicePresence.Offline);
                }
                break;
            case TimeoutException:
                title = "连接超时";
                message = ex.Message;
                hint = "被控端可能未上线或网络不可达；将自动尝试打洞并回退中继，请稍后重试。";
                break;
            case HttpRequestException or SocketException:
                title = "网络不可达";
                message = ex.Message;
                hint = "无法访问 P2PRemote 服务端，请检查本机网络与防火墙。";
                break;
            default:
                title = "连接失败";
                message = ex.Message;
                hint = "请确认被控端在线，并检查网络与打洞/中继服务状态。";
                break;
        }

        string errorCode = DiagnosticCodes.FromException(ex);
        HandleLog($"[错误] {ex.GetType().Name}: {ex.Message} (code={errorCode})");
        DiagEvent("connect_attempt_failed", attemptId, errorCode,
            ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
            ("error_type", ex.GetType().Name),
            ("title", title),
            ("message", DiagnosticMask.SafeText(ex.Message)),
            ("elapsed_ms", _waitMachine?.Elapsed.TotalMilliseconds ?? 0));
        // 先隐藏预显示的视频子窗口，再关闭覆盖层/显示错误卡片（FFW-07）。
        HasVideoFrame = false;
        ShowVideoSurface = false;
        FailWaitAttempt(attemptId, title, message, hint);
        SetFailed(title, message, hint, errorCode);
    }

    private void OnSessionEnded(int attemptId, string title, string message, string hint)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        if (_isPeerUpdating || _controller?.HostUpdating == true)
        {
            OnPeerUpdateDisconnected(attemptId);
            return;
        }
        DiagEvent("session_ended", attemptId, null,
            ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
            ("title", title),
            ("message", DiagnosticMask.SafeText(message)),
            ("elapsed_ms", _waitMachine?.Elapsed.TotalMilliseconds ?? 0));
        // 先隐藏预显示的原生视频子窗口，再切换覆盖层/显示错误卡片，避免黑窗暴露一帧（FFW-07）。
        HasVideoFrame = false;
        ShowVideoSurface = false;
        if (_waitMachine is { IsOverlayVisible: true })
        {
            _waitMachine.Fail(title, message, hint);
            PublishWaitState(attemptId);
        }
        IsConnected = false;
        _monitorOff = false;
        _virtualDisplayOn = false;
        OnPropertyChanged(nameof(MonitorOffOn));
        OnPropertyChanged(nameof(VirtualDisplayOn));
        SetFailed(title, message, hint);
    }

    private void SetFailed(string title, string message, string hint, string? code = null)
    {
        IsConnecting = false;
        IsConnected = false;
        HasVideoFrame = false;
        ShowVideoSurface = false;
        IsFailed = true;
        ErrorTitle = title;
        ErrorMessage = message;
        ErrorHint = hint;
        ErrorCode = code ?? string.Empty;
        StatusText = title;
        IsChromeVisible = true;
        _hideTimer.Stop();
        NotifyConnectionFlags();
        UpdateInputGate();
        // 首帧前/后失败均立即异步清理连接、控制器与功能模块任务，避免错误卡片背后会话继续存活（FFW-03）。
        BeginFailureCleanup();
        ScheduleUpdateResumeRetryIfNeeded();
    }

    /// <summary>更新后自动恢复在宽限期内多次重试（不是单次），直到首帧成功或宽限过期。</summary>
    private void ScheduleUpdateResumeRetryIfNeeded()
    {
        if (!_resumeAfterUpdate || _disposed || _resumeRetryScheduled)
        {
            return;
        }
        if (_updateCoordinator?.IsForcedUpdatePending == true)
        {
            // 强制待更新期间禁止自动重试发起远控，等待用户完成更新后重启恢复。
            return;
        }
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= _resumeDeadlineUnixMs)
        {
            _resumeAfterUpdate = false;
            return;
        }
        _resumeRetryScheduled = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
            }
            catch
            {
            }
            if (_disposed)
            {
                return;
            }
            await RunOnUiAsync(() =>
            {
                _resumeRetryScheduled = false;
                if (_disposed || !_resumeAfterUpdate)
                {
                    return;
                }
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= _resumeDeadlineUnixMs)
                {
                    _resumeAfterUpdate = false;
                    return;
                }
                if (IsFailed || !IsConnected)
                {
                    HandleLog("[ui] 更新后恢复宽限期内自动重试连接");
                    _ = RetryAsync();
                }
            }).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    private void BeginFailureCleanup()
    {
        _ = CleanupAfterFailureAsync();
    }

    private async Task CleanupAfterFailureAsync()
    {
        try
        {
            await CleanupSessionAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HandleLog($"[ui] 失败后清理异常已忽略: {ex.Message}");
        }
    }

    private void OnFirstFramePresented(int attemptId, int width, int height)
    {
        OnUi(() =>
        {
            if (!IsAttemptCurrent(attemptId) || _waitMachine is null)
            {
                return;
            }
            if (IsFailed || !string.IsNullOrEmpty(RenderErrorText))
            {
                return;
            }
            if (_waitMachine.State is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut))
            {
                return;
            }
            _hostWidth = width;
            _hostHeight = height;
            HasVideoFrame = true;
            ShowVideoSurface = true;
            StatusText = "已连接";
            _isPeerUpdating = false;
            _silentReconnect = false;
            _sessionPausedByUpdate = false;
            _isUpdatingLocal = false;
            _updateBannerText = string.Empty;
            _resumeAfterUpdate = false;
            _resumeRetryScheduled = false;
            CancelPeerReconnect();
            NotifyUpdatingChanged();
            ResolutionChipText = $"{width}×{height}";
            NotifyDisplayChanged();
            OnPropertyChanged(nameof(ResolutionHeaderText));
            OnPropertyChanged(nameof(DisplaySummary));
            double firstFrameElapsedMs = _waitMachine.Elapsed.TotalMilliseconds;
            double sinceConnectedMs = _transportConnectedAtMs >= 0 ? Math.Max(0, Now().TotalMilliseconds - _transportConnectedAtMs) : -1;
            double sinceHelloMs = _helloAtMs >= 0 ? Math.Max(0, Now().TotalMilliseconds - _helloAtMs) : -1;
            DiagEvent("first_frame_presented", attemptId, null,
                ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
                ("path", ConnectionTypeText),
                ("width", width),
                ("height", height),
                ("elapsed_ms", firstFrameElapsedMs),
                ("since_transport_connected_ms", sinceConnectedMs),
                ("since_hello_ms", sinceHelloMs),
                ("host_encoder", HostEncoderText));
            _waitMachine.FirstFramePresented(Now());
            PublishWaitState(attemptId);
            if (_request.OpenFileTransferOnConnect)
            {
                _ = OpenFileTransferAsync();
            }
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
            // 首帧后失败（会话结束/渲染错误）时迟到尺寸回调不得把 HasVideoFrame/分辨率重新置真（FFW-08）。
            if (IsFailed || !string.IsNullOrEmpty(RenderErrorText))
            {
                return;
            }
            if (_waitMachine.State is not (FirstFrameWaitState.Fading or FirstFrameWaitState.Streaming))
            {
                return;
            }
            _hostWidth = width;
            _hostHeight = height;
            HasVideoFrame = true;
            ResolutionChipText = $"{width}×{height}";
            NotifyDisplayChanged();
            OnPropertyChanged(nameof(VideoFrameWidth));
            OnPropertyChanged(nameof(VideoFrameHeight));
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
            // 先隐藏预显示的视频子窗口，再关闭覆盖层/显示错误卡片（FFW-07）。
            HasVideoFrame = false;
            ShowVideoSurface = false;
            RenderErrorText = message;
            StatusText = "视频渲染不可用";
            HandleLog($"[渲染] D3D11 视频表面初始化/渲染失败: {message}");
            DiagEvent("render_error", attemptId, DiagnosticCodes.RenderError,
                ("target_device", DiagnosticMask.DeviceId(_request.Device.DeviceId)),
                ("pre_first_frame", preFirstFrame),
                ("message", DiagnosticMask.SafeText(message)),
                ("elapsed_ms", _waitMachine?.Elapsed.TotalMilliseconds ?? 0));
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
            // 渲染错误后立即清理旧会话与功能任务，避免背景帧循环/端口映射继续运行（FFW-03）。
            BeginFailureCleanup();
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
            if (_isPeerUpdating)
            {
                OnUi(() => RefreshPeerUpdatingStatus(attemptId));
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

    internal void HandleLog(string message)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss");
        DiagnosticLog.Write("controller", "ui_log", null, null, ("message", DiagnosticMask.SanitizeLogLine(message)));
        RollingTextLog.Write("client.log", $"{timestamp} {message}");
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

    private void DiagEvent(string eventName, int attemptId, string? code = null, params (string Key, object? Value)[] fields) =>
        DiagnosticLog.Write("controller", eventName, $"att{attemptId}", code, fields);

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
            // 首帧门控：只有首帧已 Present、覆盖层淡出完成进入 Streaming 后才启用输入注入；更新期间暂停且释放按键。
            // 鼠标模式=本地 时暂停注入（已按下的键鼠自动释放），触控模式保持注入但事件经触控映射。
            bool gateEnabled = IsConnected && !IsFailed && !IsViewOnly && HasVideoFrame && IsStreaming
                && !IsUpdating && !_sessionPausedByUpdate;
            bool gatePaused = _isInputPaused || IsUpdating || _sessionPausedByUpdate || _mouseModeIndex == 1;
            HandleLog($"[ui] 输入闸门重算: enabled={gateEnabled} paused={gatePaused} | conn={IsConnected} failed={IsFailed} viewOnly={IsViewOnly} hasFrame={HasVideoFrame} streaming={IsStreaming} updating={IsUpdating} sessionPaused={_sessionPausedByUpdate} inputPaused={_isInputPaused} mouseMode={_mouseModeIndex}");
            controller.SetEnabled(gateEnabled);
            controller.SetPaused(gatePaused);
        }
        NotifyInputState();
    }

    private void NotifyInputState()
    {
        OnPropertyChanged(nameof(IsInputPaused));
        NotifyDesktopDerived();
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
        if (_mouseModeIndex == 2)
        {
            InputEvent? mapped = _touchMapper.MapMove(normalizedX, normalizedY);
            if (mapped is not null)
            {
                _inputController?.SendMouseMove(mapped.Value.X, mapped.Value.Y);
            }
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
        if (_mouseModeIndex == 2)
        {
            InputEvent? mapped = _touchMapper.MapButton(button, down, normalizedX, normalizedY);
            if (mapped is not null)
            {
                _inputController?.SendMouseButton(MouseButton.Left, mapped.Value.IsButtonDown, mapped.Value.X, mapped.Value.Y);
            }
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
        if (_mouseModeIndex == 2)
        {
            // 触控模式无滚轮语义（WM_POINTER 风格映射），丢弃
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
        NotifyDesktopDerived();
        OnPropertyChanged(nameof(ShowFailedOverlay));
        OnPropertyChanged(nameof(ShowRenderError));
        OnPropertyChanged(nameof(ShowBackdrop));
        OnPropertyChanged(nameof(ShowNetworkCapsule));
        OnPropertyChanged(nameof(ShowSessionCapsule));
        OnPropertyChanged(nameof(ModeShortLabel));
        OnPropertyChanged(nameof(SessionCapsuleText));
        OnPropertyChanged(nameof(ModeStatusText));
        OnPropertyChanged(nameof(HasVideoFrame));
        CaptureScreenCommand.RaiseCanExecuteChanged();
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

    private static Task RunOnUiAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }

    // ===== 远控中更新（本地更新暂停会话 + 被控端更新自动重连） =====
    private void OnUpdateCoordinatorStateChanged(object? sender, EventArgs e)
    {
        OnUi(RefreshLocalUpdateBanner);
    }

    private void RefreshLocalUpdateBanner()
    {
        if (_disposed || _updateCoordinator is null || _sessionPausedByUpdate)
        {
            return;
        }
        UpdateCoordinator coordinator = _updateCoordinator;
        if (!IsConnected || IsFailed)
        {
            if (_isUpdatingLocal)
            {
                _isUpdatingLocal = false;
                _updateBannerText = string.Empty;
                NotifyUpdatingChanged();
            }
            return;
        }
        string? version = coordinator.Manifest?.Version;
        string? text = coordinator.Phase switch
        {
            UpdatePhase.Available when coordinator.IsForced => $"正在更新 v{version} · 准备下载…",
            UpdatePhase.Downloading => $"正在更新 v{version} · 下载 {coordinator.DownloadProgress:F0}%",
            UpdatePhase.Verifying => $"正在更新 v{version} · 校验安装包…",
            UpdatePhase.Ready when coordinator.IsForced => $"正在更新 v{version} · 准备安装…",
            UpdatePhase.Installing => $"正在更新 v{version} · 准备重启…",
            _ => null,
        };
        if (text is not null)
        {
            _isUpdatingLocal = true;
            _updateBannerText = text;
        }
        else if (_isUpdatingLocal)
        {
            _isUpdatingLocal = false;
            _updateBannerText = string.Empty;
        }
        NotifyUpdatingChanged();
    }

    /// <summary>更新协调器安装前钩子：保存重连交接并请求被控端暂停会话，不呈现为断线错误。</summary>
    private async Task PrepareForUpdateAsync(CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }
        RemoteSessionController? controller = _controller;
        bool connected = IsConnected;
        string? version = _updateCoordinator?.Manifest?.Version;
        if (!connected || controller is null)
        {
            return;
        }
        if (!controller.HostSupportsUpdateProtocol)
        {
            if (_updateCoordinator?.IsForced != true)
            {
                HandleLog("[ui] 对端未声明 session.update.v1，非强制更新放弃并保持当前远控会话");
                _toast.Show("对端版本不支持远控中更新暂停协议，已取消本次更新并保持当前会话", ToastKind.Warning, 3600);
                throw new UpdateInstallAbortedException("对端未声明 session.update.v1，放弃非强制远控中安装");
            }
            HandleLog("[ui] 对端未声明 session.update.v1，强制更新按 best-effort 告别并重启重连");
        }
        await RunOnUiAsync(() =>
        {
            _sessionPausedByUpdate = true;
            _isUpdatingLocal = true;
            _updateBannerText = string.IsNullOrEmpty(version)
                ? "正在更新 · 已暂停远控会话，准备下载…"
                : $"正在更新到 v{version} · 已暂停远控会话，准备下载…";
            _sessionPause?.SetPaused(true);
            _inputController?.SetEnabled(false);
            _inputController?.SetPaused(true);
            try
            {
                _clipboardSync?.Stop();
            }
            catch
            {
            }
            IsControlCenterOpen = false;
            ActiveSubmenu = string.Empty;
            IsFileTransferOpen = false;
            IsPortMapOpen = false;
            IsPlaceholderOpen = false;
            IsShortcutsOpen = false;
            IsChromeVisible = true;
            NotifyUpdatingChanged();
        }).ConfigureAwait(false);
        HandleLog("[ui] 本地更新：正在按协议暂停远控会话（信道 0 与 ARQ 保活继续）");
        try
        {
            bool acked = await controller.SendSessionPauseAsync("update", TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            HandleLog(acked
                ? "[ui] 本地更新：被控端已确认暂停会话（session.paused）"
                : "[ui] 本地更新：未收到 session.paused 回执，继续本地更新流程");
        }
        catch (Exception ex)
        {
            HandleLog($"[ui] 本地更新：暂停会话请求异常已忽略: {ex.Message}");
        }
        await RunOnUiAsync(() =>
        {
            _updateBannerText = string.IsNullOrEmpty(version)
                ? "正在更新 · 等待下载校验…"
                : $"正在更新到 v{version} · 等待下载校验…";
            NotifyUpdatingChanged();
        }).ConfigureAwait(false);
    }

    /// <summary>下载校验通过、切换前写入重连交接（resume.bin），按本窗口会话区分避免多窗口互相覆盖。</summary>
    private Task SaveUpdateResumeAsync(CancellationToken ct)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }
        try
        {
            _updateResumeStore?.Save(new UpdateResumeInfo
            {
                SessionKey = _updateResumeSessionKey,
                DeviceId = _request.Device.DeviceId,
                DeviceName = DeviceName,
                IsViewOnly = IsViewOnly,
                IsAssist = IsAssist,
                ConnectionPassword = _request.ConnectionPassword,
                WallpaperKey = _request.Device.WallpaperKey,
            });
            HandleLog("[ui] 更新重连交接信息已写入（下载校验通过后、切换前）");
        }
        catch (Exception ex)
        {
            HandleLog($"[ui] 更新重连交接信息保存失败: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    /// <summary>下载阶段钩子：更新本机横幅并通过会话信道 0 广播 session.updating(downloading, progress)。</summary>
    private async Task ReportLocalUpdateProgressAsync(string version, int percent, CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }
        await RunOnUiAsync(() =>
        {
            if (_disposed || !(_sessionPausedByUpdate || _isUpdatingLocal))
            {
                return;
            }
            _updateBannerText = string.IsNullOrEmpty(version)
                ? $"正在更新 · 下载 {percent}%"
                : $"正在更新到 v{version} · 下载 {percent}%";
            NotifyUpdatingChanged();
        }).ConfigureAwait(false);
        RemoteSessionController? controller = _controller;
        if (controller is not null && controller.HostSupportsUpdateProtocol)
        {
            await controller.SendSessionUpdatingAsync("controller", "downloading", version, percent, null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>切换 exe 前钩子：刷新交接 TTL 起点并广播 session.updating(applying)。</summary>
    private async Task SendLocalApplyingAsync(CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }
        // TTL 从切换（applying）时刻起算，而不是下载开始时刻。
        try
        {
            _updateResumeStore?.Touch();
        }
        catch
        {
        }
        string? version = _updateCoordinator?.Manifest?.Version;
        await RunOnUiAsync(() =>
        {
            if (_disposed || !(_sessionPausedByUpdate || _isUpdatingLocal))
            {
                return;
            }
            _updateBannerText = string.IsNullOrEmpty(version)
                ? "正在更新 · 正在切换版本…"
                : $"正在更新到 v{version} · 正在切换版本…";
            NotifyUpdatingChanged();
        }).ConfigureAwait(false);
        RemoteSessionController? controller = _controller;
        if (controller is not null && controller.HostSupportsUpdateProtocol)
        {
            await controller.SendSessionUpdatingAsync("controller", "applying", version, null, 4000, ct).ConfigureAwait(false);
        }
    }

    /// <summary>辅助进程已启动、退出前钩子：发送 bye(byeReason=updating, updateRole=controller) 并短暂等待发送完成。</summary>
    private async Task SendLocalByeUpdatingAsync(CancellationToken ct)
    {
        RemoteSessionController? controller = _controller;
        string? version = _updateCoordinator?.Manifest?.Version;
        if (controller is null || !controller.HostSupportsUpdateProtocol)
        {
            return;
        }
        await controller.SendByeUpdatingAsync("controller", version, 4000, ct).ConfigureAwait(false);
        try
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>安装未能启动时恢复本地会话与远控（session.resume）。</summary>
    private async Task ResumeAfterUpdateCanceledAsync(CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            _updateResumeStore?.ClearSession(_updateResumeSessionKey);
        }
        catch
        {
        }
        RemoteSessionController? controller = _controller;
        bool wasConnected = IsConnected;
        await RunOnUiAsync(() =>
        {
            _sessionPausedByUpdate = false;
            _isUpdatingLocal = false;
            _updateBannerText = string.Empty;
            _sessionPause?.SetPaused(false);
            if (_clipboardSession is not null && _settings.Current.ClipboardSyncEnabled
                && ResolveClipboardPolicy() != ClipboardHostPolicy.Off)
            {
                SetClipboardSyncState(true);
            }
            UpdateInputGate();
            NotifyUpdatingChanged();
        }).ConfigureAwait(false);
        if (wasConnected && controller is not null)
        {
            try
            {
                await controller.SendSessionResumeAsync("update_cancelled", ct).ConfigureAwait(false);
                HandleLog("[ui] 更新未执行，已恢复远控会话（session.resume）");
            }
            catch (Exception ex)
            {
                HandleLog($"[ui] 恢复会话请求失败: {ex.Message}");
            }
        }
    }

    private void OnHostUpdating(int attemptId, ControlMessage msg)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        bool localUpdating = _sessionPausedByUpdate || _isUpdatingLocal;
        if (!localUpdating)
        {
            _isPeerUpdating = true;
        }
        _silentReconnect = false;
        _peerRetryAfterMs = msg.RetryAfterMs ?? _peerRetryAfterMs;
        // 更新横幅与断线错误卡片严格互斥：进入更新态时清掉错误卡片状态。
        IsFailed = false;
        ErrorTitle = string.Empty;
        ErrorMessage = string.Empty;
        ErrorHint = string.Empty;
        string? version = msg.UpdateVersion ?? msg.Version;
        string state = (msg.UpdateState ?? string.Empty).ToLowerInvariant();
        if (!localUpdating)
        {
            _updateBannerText = state switch
            {
                "downloading" when msg.UpdateProgress is int progress =>
                    $"被控端正在更新{(string.IsNullOrEmpty(version) ? string.Empty : " " + version)} · {progress}%",
                "applying" => $"被控端正在更新{(string.IsNullOrEmpty(version) ? string.Empty : " " + version)} · 正在重启…",
                _ => "被控端正在更新，稍后自动重连…",
            };
        }
        IsChromeVisible = true;
        HandleLog($"[ui] 被控端通知正在更新 role={msg.UpdateRole ?? "host"} state={msg.UpdateState ?? "无"} version={version ?? "未知"} progress={msg.UpdateProgress?.ToString() ?? "无"} reason={msg.ByeReason ?? msg.Reason ?? "无"} retryAfterMs={msg.RetryAfterMs?.ToString() ?? "无"}");
        NotifyConnectionFlags();
        NotifyUpdatingChanged();
    }

    private void OnHostPausedByPeer(int attemptId, ControlMessage msg)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        // 被控端发起 session.pause（如被控端本机更新）：暂停本地输入与功能信道，保持连接与信道 0。
        _sessionPause?.SetPaused(true);
        _inputController?.SetEnabled(false);
        _inputController?.SetPaused(true);
        try
        {
            _clipboardSync?.Stop();
        }
        catch
        {
        }
        if (!(_sessionPausedByUpdate || _isUpdatingLocal))
        {
            _isPeerUpdating = true;
            _updateBannerText = "被控端正在更新，已暂停远控会话…";
        }
        IsChromeVisible = true;
        HandleLog($"[ui] 被控端请求暂停会话 reason={msg.Reason ?? "无"} resumeId={msg.ResumeId ?? "无"}");
        NotifyUpdatingChanged();
    }

    private void OnHostResumed(int attemptId)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        _sessionPause?.SetPaused(false);
        _isPeerUpdating = false;
        if (!(_sessionPausedByUpdate || _isUpdatingLocal))
        {
            _updateBannerText = string.Empty;
        }
        if (_clipboardSession is not null && _settings.Current.ClipboardSyncEnabled
            && ResolveClipboardPolicy() != ClipboardHostPolicy.Off)
        {
            SetClipboardSyncState(true);
        }
        UpdateInputGate();
        NotifyUpdatingChanged();
        HandleLog("[ui] 被控端已恢复会话（session.resume）");
    }

    private void RefreshPeerUpdatingStatus(int attemptId)
    {
        if (!IsAttemptCurrent(attemptId) || !_isPeerUpdating)
        {
            return;
        }
        if (string.IsNullOrEmpty(_updateBannerText))
        {
            _updateBannerText = "被控端正在更新，等待自动重连…";
            NotifyUpdatingChanged();
        }
    }

    private void OnPeerUpdateDisconnected(int attemptId)
    {
        if (!IsAttemptCurrent(attemptId))
        {
            return;
        }
        _isPeerUpdating = true;
        _silentReconnect = false;
        int retryMs = _controller?.HostRetryAfterMs ?? _peerRetryAfterMs;
        HasVideoFrame = false;
        ShowVideoSurface = false;
        IsFailed = false;
        IsConnecting = false;
        IsConnected = false;
        ErrorTitle = string.Empty;
        ErrorMessage = string.Empty;
        ErrorHint = string.Empty;
        ErrorCode = string.Empty;
        IsChromeVisible = true;
        _updateBannerText = "被控端正在更新，等待自动重连…";
        HandleLog($"[ui] 被控端正在更新，连接已暂停但按更新处理（非断线报错）；约 {Math.Max(1, retryMs / 1000)} 秒后自动重连");
        NotifyConnectionFlags();
        NotifyUpdatingChanged();
        EnsurePeerReconnectLoop(retryMs);
    }

    private void EnsurePeerReconnectLoop(int retryMs)
    {
        if (_disposed || _peerReconnectTask is { IsCompleted: false })
        {
            return;
        }
        CancelPeerReconnect();
        var cts = new CancellationTokenSource();
        _peerReconnectCts = cts;
        int generation = Interlocked.Increment(ref _peerReconnectGeneration);
        HandleLog("[ui] 启动被控端更新后自动重连循环（最长等待约 3 分钟）");
        _peerReconnectTask = Task.Run(() => PeerReconnectLoopAsync(retryMs, generation, cts.Token), CancellationToken.None);
    }

    private async Task PeerReconnectLoopAsync(int initialDelayMs, int generation, CancellationToken ct)
    {
        try
        {
            await Task.Delay(Math.Clamp(initialDelayMs, 1000, 15000), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        long deadline = Environment.TickCount64 + 180_000;
        while (!ct.IsCancellationRequested && !_disposed && generation == _peerReconnectGeneration
               && Environment.TickCount64 < deadline)
        {
            int attemptId = 0;
            await RunOnUiAsync(() =>
            {
                if (_disposed || ct.IsCancellationRequested || generation != _peerReconnectGeneration)
                {
                    return;
                }
                _silentReconnect = true;
                _isPeerUpdating = true;
                ResetTransientState(preserveUpdating: true);
                attemptId = BeginAttempt("被控端更新中，正在重连…");
                _updateBannerText = "被控端正在更新，等待自动重连…";
                NotifyUpdatingChanged();
            }).ConfigureAwait(false);
            if (attemptId == 0)
            {
                break;
            }
            await CleanupSessionAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed || generation != _peerReconnectGeneration)
            {
                break;
            }
            try
            {
                await StartCoreAsync(reuseAttempt: true).ConfigureAwait(false);
            }
            catch
            {
            }
            if (ct.IsCancellationRequested || _disposed || generation != _peerReconnectGeneration)
            {
                break;
            }
            bool connected = false;
            await RunOnUiAsync(() => { connected = attemptId == _attemptId && IsConnected && !IsFailed; }).ConfigureAwait(false);
            if (connected)
            {
                long waitUntil = Environment.TickCount64 + 20_000;
                while (Environment.TickCount64 < waitUntil && !ct.IsCancellationRequested && !_disposed
                       && generation == _peerReconnectGeneration)
                {
                    bool streaming = false;
                    bool lost = false;
                    await RunOnUiAsync(() =>
                    {
                        streaming = attemptId == _attemptId && IsConnected && IsStreaming && !IsFailed;
                        lost = attemptId != _attemptId || IsFailed || !IsConnected;
                    }).ConfigureAwait(false);
                    if (streaming)
                    {
                        return;
                    }
                    if (lost)
                    {
                        break;
                    }
                    try
                    {
                        await Task.Delay(120, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
            try
            {
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        if (ct.IsCancellationRequested || _disposed || generation != _peerReconnectGeneration)
        {
            return;
        }
        await RunOnUiAsync(() =>
        {
            _silentReconnect = false;
            if (_isPeerUpdating)
            {
                _isPeerUpdating = false;
                _updateBannerText = string.Empty;
                NotifyUpdatingChanged();
                OnSessionEnded(_attemptId, "被控端暂时离线", "被控端更新后未在预期时间内恢复连接。", "可点击「重试连接」重新连接，或返回设备列表。");
            }
        }).ConfigureAwait(false);
    }

    private void CancelPeerReconnect()
    {
        try
        {
            _peerReconnectCts?.Cancel();
        }
        catch
        {
        }
        _peerReconnectCts = null;
        _peerReconnectTask = null;
        Interlocked.Increment(ref _peerReconnectGeneration);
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
        // 音频（信道 6）：停止播放与接收循环（audio.request 停止由被控端会话收尾兜底）
        WasapiAudioPlayer? audioPlayer = _audioPlayer;
        _audioPlayer = null;
        if (audioPlayer is not null)
        {
            try
            {
                await audioPlayer.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (_audioRunTask is not null)
        {
            try
            {
                await _audioRunTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _audioRunTask = null;
        try
        {
            if (_audioClient is not null)
            {
                await _audioClient.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
        _audioClient = null;
        OnUi(() =>
        {
            OnPropertyChanged(nameof(ClipboardSync));
            OnPropertyChanged(nameof(SecuritySummary));
        });
        if (_portClient is not null)
        {
            _portClient.Changed -= OnPortMappingsChanged;
        }
        ShellClient? shellClient = _shellClient;
        if (shellClient is not null)
        {
            shellClient.Stdout -= OnShellStdout;
            shellClient.Stderr -= OnShellStderr;
            shellClient.Exited -= OnShellExited;
            shellClient.HostError -= OnShellHostError;
            shellClient.Closed -= OnShellClosed;
        }
        var runTask = _runTask;
        var monitorTask = _monitorTask;
        var fileRunTask = _fileRunTask;
        var portRunTask = _portRunTask;
        var clipboardRunTask = _clipboardRunTask;
        var shellRunTask = _shellRunTask;
        _runTask = null;
        _monitorTask = null;
        _fileRunTask = null;
        _portRunTask = null;
        _clipboardRunTask = null;
        _shellRunTask = null;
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
        foreach (Task? featureTask in new[] { fileRunTask, portRunTask, clipboardRunTask, inputRunTask, shellRunTask })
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
        if (shellClient is not null)
        {
            shellClient.Stdout -= OnShellStdout;
            shellClient.Stderr -= OnShellStderr;
            shellClient.Exited -= OnShellExited;
            shellClient.HostError -= OnShellHostError;
            shellClient.Closed -= OnShellClosed;
            try
            {
                await shellClient.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _shellClient = null;
        ShellRunning = false;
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
        _sessionPause = null;
        IDisposable? sessionLease = _endpointSessionLease;
        _endpointSessionLease = null;
        try
        {
            sessionLease?.Dispose();
        }
        catch
        {
        }
        LocalDeviceEndpoint? endpoint = _localEndpoint;
        _localEndpoint = null;
        if (endpoint is not null)
        {
            LocalDeviceEndpointRegistry.Release(endpoint, HandleLog);
        }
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
        _sessionPause ??= new SessionPauseState();
        _clipboardSession = new ClipboardSession(
            conn,
            string.IsNullOrEmpty(localDeviceId) ? "local" : localDeviceId,
            new ClipboardSessionOptions
            {
                Policy = policy,
                SameAccount = _sameAccount,
            },
            pause: _sessionPause);
        _clipboardSession.AllowSensitiveAutoSend = s.ClipboardAllowSensitiveContent;
        _clipboardSession.ApprovalCallback = ConfirmClipboardOfferAsync;
        _clipboardSync = new ClipboardSyncService(_clipboardSession,
            message => _toast.Show(message, ToastKind.Info, 2200));
        _clipboardRunTask = Task.Run(() => _clipboardSession.RunAsync(ct), CancellationToken.None);
        SetClipboardSyncState(s.ClipboardSyncEnabled && policy != ClipboardHostPolicy.Off);

        _fileClient = new FileTransferClient(conn, HandleLog, _sessionPause);
        _fileRunTask = Task.Run(() => _fileClient.RunAsync(ct), CancellationToken.None);

        _portClient = new PortMappingClient(
            conn,
            new PortMappingClientOptions
            {
                AllowNonLoopbackListen = s.PortMappingAllowNonLoopback,
                AllowedListenHosts = ParseHostList(s.PortMappingAllowedHosts),
            },
            HandleLog,
            _sessionPause);
        _portClient.Changed += OnPortMappingsChanged;
        _portRunTask = Task.Run(() => _portClient.RunAsync(ct), CancellationToken.None);

        _shellClient = new ShellClient(conn, new ShellClientOptions { MaxUiBufferBytes = 1024 * 1024 }, HandleLog);
        _shellClient.Stdout += OnShellStdout;
        _shellClient.Stderr += OnShellStderr;
        _shellClient.Exited += OnShellExited;
        _shellClient.HostError += OnShellHostError;
        _shellClient.Closed += OnShellClosed;
        _shellRunTask = Task.Run(() => _shellClient.RunAsync(ct), CancellationToken.None);
        HandleLog("[ui] 功能信道就绪：剪贴板(3) / 命令行(4) / 文件传输(5) / 端口映射(7)（输入信道 2 随控制闸门启用）");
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
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            IsFileListLoading = true;
            FileTransferStatusText = "正在读取远端目录…";
            HandleLog($"[file] 列目录请求: /{path}");
            FileListResult result = await client.ListAsync(path).ConfigureAwait(true);
            watch.Stop();
            if (!result.Ok)
            {
                FileEntries.Clear();
                SelectedFileEntry = null;
                FileTransferStatusText = $"打开目录失败：{result.Error}";
                HandleLog($"[file] 列目录失败: /{path} code={result.ErrorCode} 耗时={watch.ElapsedMilliseconds}ms err={result.Error}");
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
            HandleLog($"[file] 列目录完成: /{FileRemotePath} {FileEntries.Count} 项 耗时={watch.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            watch.Stop();
            FileTransferStatusText = $"读取远端目录失败：{ex.Message}";
            HandleLog($"[file] 列目录异常: /{path} 耗时={watch.ElapsedMilliseconds}ms {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsFileListLoading = false;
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
        GlobalHotkeyManager.Triggered -= OnGlobalHotkeyTriggered;
        ResetRecoverySuccessChip();
        CancelPeerReconnect();
        try
        {
            _updateHook?.Dispose();
            _updateHook = null;
            if (_updateCoordinator is not null)
            {
                _updateCoordinator.StateChanged -= OnUpdateCoordinatorStateChanged;
            }
        }
        catch
        {
        }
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

/// <summary>控制端显示屏子菜单的单块被控端显示器（display.result.monitors 映射）。</summary>
public sealed class RemoteMonitorModel : ObservableObject
{
    private bool _isSelected;

    public RemoteMonitorModel(Session.Display.DisplayMonitor source)
    {
        Index = source.Index;
        DeviceName = source.DeviceName;
        Width = source.Width;
        Height = source.Height;
        IsPrimary = source.IsPrimary;
        IsCurrentCaptureTarget = source.IsCurrentCaptureTarget;
        _isSelected = IsCurrentCaptureTarget;
    }

    public int Index { get; }
    public string? DeviceName { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsPrimary { get; private set; }
    public bool IsCurrentCaptureTarget { get; private set; }

    public string Title => $"显示屏 {Index + 1}";
    public string Badge => IsCurrentCaptureTarget ? "当前画面" : IsPrimary ? "主屏" : string.Empty;
    public string Summary
    {
        get
        {
            string size = Width > 0 ? $" · {Width}×{Height}" : string.Empty;
            string device = string.IsNullOrWhiteSpace(DeviceName) ? string.Empty : $" · {DeviceName}";
            string current = IsCurrentCaptureTarget ? " · 正在采集" : string.Empty;
            return $"{Title}{size}{device}{current}";
        }
    }

    /// <summary>勾选变化即请求切换采集目标（避免 ItemsControl 内 RadioButton 双向绑定索引的转换器限制）。</summary>
    public event Func<RemoteMonitorModel, Task>? SelectRequested;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value) && value)
            {
                _ = SelectRequested?.Invoke(this);
            }
            OnPropertyChanged(nameof(Badge));
        }
    }

    /// <summary>用被控端最新回执刷新显示信息（切换成功后）。</summary>
    public void Refresh(Session.Display.DisplayMonitor? source)
    {
        if (source is null)
        {
            return;
        }
        DeviceName = source.DeviceName;
        Width = source.Width;
        Height = source.Height;
        IsPrimary = source.IsPrimary;
        IsCurrentCaptureTarget = source.IsCurrentCaptureTarget;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Badge));
    }
}
