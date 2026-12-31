using System.Collections.ObjectModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Media;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using System.Windows.Threading;
using P2PRemote.App.Autostart;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Host;
using P2PRemote.Session.Lan;

namespace P2PRemote.App.Host;

/// <summary>
/// 合并进 P2PRemote.App 的被控端：设备身份/连接密码/在线与会话状态/准入策略 Off-Ask-Allow/
/// 文件传输·剪贴板·LAN·输入等设置，并托管 HostAgent（Punch 注册与心跳、LAN/Punch/Relay 接受、会话整合）。
/// 同时作为主页「本机被控」的视图模型，设置与 App 的 SettingsService 双向同步。
/// </summary>
public sealed class HostViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly MediaBrush OnlineBrush = Freeze(MediaColor.FromRgb(0x18, 0xB9, 0x2A));
    private static readonly MediaBrush WarnBrush = Freeze(MediaColor.FromRgb(0xFF, 0xB2, 0x00));
    private static readonly MediaBrush OfflineBrush = Freeze(MediaColor.FromRgb(0x9A, 0xA5, 0xAF));
    private static readonly MediaBrush DangerBrush = Freeze(MediaColor.FromRgb(0xE5, 0x48, 0x4D));

    private readonly HostArguments _args;
    private readonly HostConfigStore _store;
    private readonly HostLog _log;
    private readonly Dispatcher? _dispatcher;
    private readonly SettingsService? _settings;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private HostConfig _config;
    private HostRuntimeInfo _status;
    private HostAgent? _agent;
    private CancellationTokenSource? _agentCts;
    private Task? _agentTask;
    private CrossSessionHostLock? _hostLock;
    private string _hostLockMessage = string.Empty;
    private readonly IAutostartService _autostart;
    private ServiceStatusSnapshot? _serviceStatus;
    private bool _serviceBacked;
    private bool _serviceInstalledStopped;
    private string _serviceModeMessage = string.Empty;
    private CancellationTokenSource? _serviceListenerCts;
    private Task? _serviceStatusTask;
    private readonly SemaphoreSlim _modeSwitchGate = new(1, 1);
    private bool _suppressSettingsSync;
    private bool _updateForcedPending;
    private bool _disposed;
    private System.Threading.Timer? _lanMonitorTimer;
    private LanNetworkProfileKind _lanProfile = LanNetworkProfileKind.Unknown;
    private LanEffectiveState? _lanState;
    private string _lanConflictText = string.Empty;

    private bool _passwordVisible;
    private string _setupUsername = string.Empty;
    private string _setupPassword = string.Empty;
    private string _setupConnectionPassword = string.Empty;
    private string _setupMessage = string.Empty;
    private bool _isSetupBusy;
    private string _newPasswordInput = string.Empty;
    private string _message = string.Empty;
    private string _fileRoot = string.Empty;
    private bool _fileTransferEnabled = true;
    private int _clipboardPolicyIndex;
    private int _shellPolicyIndex;
    private int _lanModeIndex;
    private int _lanAdmissionPolicyIndex = 2;
    private bool _portMappingAllowNonLoopback;
    private bool _inputInjectionEnabled = true;
    private int _policyIndex;
    private bool _agentRunning;

    public HostViewModel(HostArguments args, bool autoStart = true, SettingsService? settings = null)
    {
        _args = args ?? throw new ArgumentNullException(nameof(args));
        _store = new HostConfigStore(args.ConfigPath);
        _autostart = new AutostartUacBrokerClient(_store.FilePath);
        bool hostFileExisted = File.Exists(_store.FilePath);
        _config = _store.Load();
        if (!string.IsNullOrWhiteSpace(args.PolicyOverride))
        {
            _config.AccessPolicy = args.PolicyOverride.Trim().ToLowerInvariant();
        }
        _dispatcher = Application.Current?.Dispatcher;
        _log = new HostLog(args.ResolveLogPath(_store.DirectoryPath), AppendLogThreadSafe);
        _settings = settings;
        _status = new HostRuntimeInfo
        {
            DeviceId = _config.DeviceId,
            Username = _config.Username,
            ConnectionPassword = _config.ConnectionPassword,
            Policy = _config.AccessPolicyValue,
            Provisioned = IsProvisioned,
        };

        Logs = new ObservableCollection<string>();
        ClipboardPolicyOptions = new[] { "自动（同账号允许 / 跨账号询问）", "关闭", "始终询问", "始终允许" };
        LanModeOptions = new[] { "自动（专用网络开 / 公用网络关）", "开启", "关闭" };
        LanAdmissionPolicyOptions = new[] { "关闭", "仅同账号", "同账号 + 设备码" };

        TogglePasswordVisibleCommand = new RelayCommand(() => PasswordVisible = !PasswordVisible);
        CopyDeviceCodeCommand = new RelayCommand(CopyDeviceCode);
        CopyPasswordCommand = new RelayCommand(CopyPassword);
        ChangePasswordCommand = new AsyncRelayCommand(ChangePasswordAsync, () => IsProvisioned && !string.IsNullOrEmpty(NewPasswordInput));
        SetPolicyCommand = new RelayCommand(p => SetPolicy(p?.ToString()));
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, () => IsProvisioned);
        ToggleAgentCommand = new AsyncRelayCommand(ToggleAgentAsync, () => IsProvisioned);
        DisconnectSessionCommand = new RelayCommand(DisconnectCurrentSession, () => IsSessionActive);
        SetupLoginCommand = new AsyncRelayCommand(() => SetupAsync(register: false), () => !IsSetupBusy);
        SetupRegisterCommand = new AsyncRelayCommand(() => SetupAsync(register: true), () => !IsSetupBusy);
        ClearMessageCommand = new RelayCommand(() => Message = string.Empty);

        if (_settings is not null)
        {
            if (hostFileExisted)
            {
                SyncConfigToSettings();
            }
            else
            {
                if (SyncSettingsToConfigCore())
                {
                    try
                    {
                        _store.Save(_config);
                    }
                    catch
                    {
                    }
                }
            }
            _settings.Changed += OnSettingsChanged;
        }

        ApplyConfigToProperties();
        InitLanMonitor();
        if (autoStart && _args.AutoStart && IsProvisioned)
        {
            _ = StartAgentAsync();
        }
    }

    private void InitLanMonitor()
    {
        RefreshLanState(force: true, notify: false);
        _lanMonitorTimer = new System.Threading.Timer(_ => RefreshLanState(force: true, notify: true), null,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => RefreshLanState(force: true, notify: true);

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => RefreshLanState(force: true, notify: true);

    private void DisposeLanMonitor()
    {
        try
        {
            _lanMonitorTimer?.Dispose();
            _lanMonitorTimer = null;
        }
        catch
        {
        }
        try
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
        catch
        {
        }
    }

    private void RefreshLanState(bool force, bool notify)
    {
        if (_disposed)
        {
            return;
        }
        LanNetworkProfileKind profile = LanNetworkProfile.Detect(force);
        LanEffectiveState state = LanNetworkProfile.Resolve(_config.LanMode, LanAdmissionPolicyNames.Parse(_config.LanAdmissionPolicy), profile);
        bool profileChanged = _lanProfile != LanNetworkProfileKind.Unknown && _lanProfile != profile;
        bool changed = _lanState is null
            || _lanState.Enabled != state.Enabled
            || _lanState.Profile != state.Profile
            || _lanState.StatusText != state.StatusText;
        _lanProfile = profile;
        _lanState = state;
        IReadOnlyList<string> conflicts = LanNetworkProfile.FindSameSubnetConflicts();
        string conflictText = conflicts.Count > 0
            ? "检测到同网段多网卡：" + string.Join("；", conflicts) + "（LAN 发现已按接口发送定向广播/组播）"
            : string.Empty;
        bool conflictChanged = _lanConflictText != conflictText;
        _lanConflictText = conflictText;
        if (profileChanged)
        {
            _log.Write($"[host][ui] 网络位置变化 {profile}：{state.StatusText}；无需重启，正在重建 LAN 端点");
            DiagnosticLog.Write("host", "lan_profile_changed", null, null,
                ("device", DiagnosticMask.DeviceId(_config.DeviceId)),
                ("to_profile", profile.ToString()),
                ("lan_mode", _config.LanMode),
                ("lan_effective_enabled", state.Enabled),
                ("lan_status", state.StatusText));
            if (!_serviceBacked && _agent is not null)
            {
                _agent.RestartListener();
            }
            else if (_serviceBacked)
            {
                NotifyConfigChanged();
            }
        }
        if (!notify || (!changed && !profileChanged && !conflictChanged))
        {
            return;
        }
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }
            OnPropertyChanged(nameof(LanStatusText));
            OnPropertyChanged(nameof(LanDisabledByPublic));
            OnPropertyChanged(nameof(HasLanWarning));
            OnPropertyChanged(nameof(LanWarningText));
            OnPropertyChanged(nameof(LanConflictHint));
            LanStateChanged?.Invoke();
        });
    }

    /// <summary>LAN 有效状态显性文案（Public+auto 不再静默关闭）。</summary>
    public string LanStatusText => _lanState?.StatusText ?? "LAN 状态检测中…";
    public bool LanDisabledByPublic => _lanState?.DisabledByPublicNetwork == true;
    public bool HasLanWarning => _lanState?.DisabledByPublicNetwork == true;
    public string LanWarningText => _lanState?.DisabledByPublicNetwork == true
        ? "LAN 直连已关闭（网络位置=公用）：自动模式在公用网络下会关闭局域网直连，可在「设置 → 远控与安全」一键启用。"
        : string.Empty;
    public string LanConflictHint => _lanConflictText;

    /// <summary>LAN 模式/网络位置变化时触发，供设置页/托盘同步刷新。</summary>
    public event Action? LanStateChanged;

    public ObservableCollection<string> Logs { get; }
    public IReadOnlyList<string> ClipboardPolicyOptions { get; }
    public IReadOnlyList<string> LanModeOptions { get; }
    public IReadOnlyList<string> LanAdmissionPolicyOptions { get; }

    public RelayCommand TogglePasswordVisibleCommand { get; }
    public RelayCommand CopyDeviceCodeCommand { get; }
    public RelayCommand CopyPasswordCommand { get; }
    public AsyncRelayCommand ChangePasswordCommand { get; }
    public RelayCommand SetPolicyCommand { get; }
    public AsyncRelayCommand SaveSettingsCommand { get; }
    public AsyncRelayCommand ToggleAgentCommand { get; }
    public RelayCommand DisconnectSessionCommand { get; }
    public AsyncRelayCommand SetupLoginCommand { get; }
    public AsyncRelayCommand SetupRegisterCommand { get; }
    public RelayCommand ClearMessageCommand { get; }

    /// <summary>托盘气泡通知（会话开始/结束等）。</summary>
    public event Action<string, string>? NotifyRequested;

    /// <summary>连接密码在服务端更新成功后触发（password, updated），用于同步 App 登录会话状态。</summary>
    public event Action<string, bool>? ConnectionPasswordChanged;

    public HostConfig Config => _config;
    public HostConfigStore ConfigStore => _store;
    public IAutostartService AutostartService => _autostart;

    /// <summary>更新流程：若自启服务已安装则通过 UAC Broker 原子更新服务版本（含健康检查/回滚）。</summary>
    public Task<ServiceUpdateResult> UpdateServiceForAppAsync(string packagePath, string version, string sha256, CancellationToken ct = default)
    {
        if (_autostart is AutostartUacBrokerClient client)
        {
            return client.UpdateServiceBinaryAsync(packagePath, version, sha256, ct);
        }
        return Task.FromResult(new ServiceUpdateResult(false, true));
    }
    public bool IsServiceBacked => _serviceBacked;
    public string ServiceModeText => _serviceBacked
        ? "当前由开机自启服务（Session 0 LocalSystem）托管网络与桌面助手；GUI 不启动本地 Host，不监听 UDP 47820"
        : (_serviceInstalledStopped ? _serviceModeMessage : "本地单进程模式（服务未启用）");
    private string InstanceHash => (_autostart as AutostartUacBrokerClient)?.InstanceHash ?? string.Empty;

    public bool IsProvisioned => !string.IsNullOrEmpty(_config.DeviceId) && !string.IsNullOrEmpty(_config.DeviceSecret);

    public bool HostLockConflict => !string.IsNullOrEmpty(_hostLockMessage);

    public string DeviceCodeText => FormatDeviceCode(_config.DeviceId);

    public string UsernameText => string.IsNullOrEmpty(_config.Username) ? "未绑定账号" : _config.Username;

    public bool PasswordVisible
    {
        get => _passwordVisible;
        set
        {
            if (SetProperty(ref _passwordVisible, value))
            {
                OnPropertyChanged(nameof(ConnectionPasswordText));
                OnPropertyChanged(nameof(PasswordToggleText));
            }
        }
    }

    public string PasswordToggleText => PasswordVisible ? "隐藏" : "显示";

    public string ConnectionPasswordText
    {
        get
        {
            if (string.IsNullOrEmpty(_config.ConnectionPassword))
            {
                return "未设置";
            }
            return PasswordVisible ? _config.ConnectionPassword : new string('•', Math.Min(12, _config.ConnectionPassword.Length));
        }
    }

    public int PolicyIndex
    {
        get => _policyIndex;
        set
        {
            if (SetProperty(ref _policyIndex, value))
            {
                string wire = value switch { 0 => "off", 2 => "allow", _ => "ask" };
                SetPolicy(wire);
            }
        }
    }

    public string PolicyDescription => _status.Policy switch
    {
        HostAccessPolicy.Off => "Off：不接受任何入站连接（本机仍可正常作为控制端使用）",
        HostAccessPolicy.Allow => "Allow：自动接受已通过服务端/LAN 授权的会话（同账号免密、跨账号票据）",
        _ => "Ask：每次入站连接在本机弹窗确认，超时或拒绝即断开（默认，不静默后台）",
    };

    public string StatusText
    {
        get
        {
            if (!IsProvisioned)
            {
                return "未绑定设备";
            }
            if (!string.IsNullOrEmpty(_hostLockMessage))
            {
                return "被其他实例占用";
            }
            if (_serviceInstalledStopped)
            {
                return "服务未运行（需修复）";
            }
            if (_serviceBacked)
            {
                ServiceStatusSnapshot? svc = _serviceStatus;
                if (svc is null)
                {
                    return "开机自启服务运行中";
                }
                if (string.Equals(svc.ServiceState, "STANDBY", StringComparison.OrdinalIgnoreCase))
                {
                    return "服务模式 · 待命中（等待本地监听释放）";
                }
                if (svc.HostBusy)
                {
                    return "服务模式 · 会话中";
                }
                return svc.HelperState switch
                {
                    "active" => "服务模式 · 在线（助手就绪）",
                    "waiting_for_login" => "服务模式 · 在线（等待用户登录/无可用桌面）",
                    "switching" => "服务模式 · 切换桌面中",
                    "no_desktop" => "服务模式 · 无可用桌面",
                    "helper_unavailable" => "服务模式 · 助手重试中",
                    "standby" => "服务模式 · 待命中（等待本地监听释放）",
                    _ => "服务模式 · 状态待确认",
                };
            }
            if (_status.Policy == HostAccessPolicy.Off)
            {
                return "已关闭（不接受连接）";
            }
            if (_status.Busy)
            {
                return "会话中";
            }
            if (_status.Listening)
            {
                return "在线 · 等待连接";
            }
            if (!string.IsNullOrEmpty(_status.LastError))
            {
                return "重连中";
            }
            return _agentRunning ? "正在启动" : "未启动";
        }
    }

    public MediaBrush StatusBrush
    {
        get
        {
            if (!IsProvisioned || _status.Policy == HostAccessPolicy.Off)
            {
                return OfflineBrush;
            }
            if (_serviceBacked)
            {
                if (_serviceStatus is null
                    || string.Equals(_serviceStatus.ServiceState, "STANDBY", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_serviceStatus.HelperState, "standby", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_serviceStatus.HelperState, "unknown", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_serviceStatus.HelperState, "helper_unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    return DangerBrush;
                }
                if (_serviceStatus.HostBusy || _serviceStatus.HelperState == "active")
                {
                    return WarnBrush;
                }
                return OnlineBrush;
            }
            if (_serviceInstalledStopped)
            {
                return DangerBrush;
            }
            if (!string.IsNullOrEmpty(_hostLockMessage) || !string.IsNullOrEmpty(_status.LastError))
            {
                return DangerBrush;
            }
            if (_status.Busy)
            {
                return WarnBrush;
            }
            return _status.Listening ? OnlineBrush : OfflineBrush;
        }
    }

    public bool IsSessionActive => _serviceBacked ? _serviceStatus?.HostBusy == true : _status.CurrentSession is not null;

    public string CurrentSessionText
    {
        get
        {
            if (_serviceBacked)
            {
                return _serviceStatus?.HostBusy == true
                    ? "服务模式下存在远程会话（会话详情由服务日志记录）"
                    : "服务模式由 Session 0 服务托管，当前没有远程会话";
            }
            HostSessionInfo? session = _status.CurrentSession;
            if (session is null)
            {
                return "当前没有远程会话";
            }
            string controller = session.DisplayController;
            string kind = session.SameAccount ? "同账号免密" : "跨账号授权";
            return $"控制端：{controller}  ·  路径：{session.Path}  ·  认证：{kind}\n对端：{session.PeerEndPoint ?? "未知"}  ·  开始：{session.StartedAt.ToLocalTime():HH:mm:ss}";
        }
    }

    public string LastSessionText
    {
        get
        {
            if (_serviceBacked)
            {
                ServiceStatusSnapshot? svc = _serviceStatus;
                return svc is null
                    ? "服务模式：等待服务状态"
                    : $"服务模式：累计会话 {svc.SessionsServed} 次 · 助手 {svc.HelperState}（{svc.DesktopKind} · {svc.CaptureSource} · 世代 {svc.HelperGeneration}）";
            }
            HostSessionRunResult? last = _status.LastSession;
            if (last is null)
            {
                return $"累计会话：{_status.SessionsServed} 次";
            }
            HostSessionStats v = last.Video;
            return $"最近会话：采集 {v.FramesCaptured} 帧 / 编码 {v.FramesEncoded} 帧 / {v.Fps:F1} fps / {v.BitrateMbps:F2} Mbps · 编码器 {v.Encoder}（硬件={v.HardwareEncoder}）\n输入事件：收到 {last.InputEventsReceived}，注入 {last.InputEventsInjected} · 累计会话 {_status.SessionsServed} 次";
        }
    }

    public string LastErrorText
    {
        get
        {
            if (!string.IsNullOrEmpty(_hostLockMessage))
            {
                return _hostLockMessage;
            }
            if (_serviceInstalledStopped)
            {
                return _serviceModeMessage;
            }
            if (_serviceBacked)
            {
                ServiceStatusSnapshot? svc = _serviceStatus;
                if (svc is null)
                {
                    return string.Empty;
                }
                return string.IsNullOrEmpty(svc.LastError)
                    ? (svc.HelperReason ?? string.Empty)
                    : svc.LastError;
            }
            return _status.LastError ?? string.Empty;
        }
    }

    public string CapabilityText => _serviceBacked
        ? $"服务模式：助手 {(_serviceStatus?.HelperState ?? "unknown")} · 抓屏 {(_serviceStatus?.CaptureSource ?? "none")} · 输入 {(_serviceStatus?.InputAvailable == true ? "可用" : "不可用")} · 剪贴板 {(_serviceStatus?.ClipboardAvailable == true ? "可用" : "不可用")}"
        : $"剪贴板桥：{(_status.ClipboardAvailable ? "已接入（本机剪贴板 ↔ 信道 3）" : "未接入")}  ·  输入注入：{(_status.InputInjectionAvailable ? "已接入（信道 2 → Win32 SendInput）" : "当前会话不可注入（需交互式桌面）")}";

    public string AgentButtonText => _serviceBacked ? "服务模式托管" : (_serviceInstalledStopped ? "服务未运行" : (_agentRunning ? "停止监听" : "启动监听"));
    public bool CanToggleAgent => !_serviceBacked && !_serviceInstalledStopped;

    public bool AgentRunning
    {
        get => _agentRunning;
        private set
        {
            if (SetProperty(ref _agentRunning, value))
            {
                OnPropertyChanged(nameof(AgentButtonText));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    // ===== 设置 =====
    public string FileRoot
    {
        get => _fileRoot;
        set => SetProperty(ref _fileRoot, value);
    }

    public bool FileTransferEnabled
    {
        get => _fileTransferEnabled;
        set => SetProperty(ref _fileTransferEnabled, value);
    }

    public int ClipboardPolicyIndex
    {
        get => _clipboardPolicyIndex;
        set => SetProperty(ref _clipboardPolicyIndex, value);
    }

    public int ShellPolicyIndex
    {
        get => _shellPolicyIndex;
        set => SetProperty(ref _shellPolicyIndex, value);
    }

    public int LanModeIndex
    {
        get => _lanModeIndex;
        set => SetProperty(ref _lanModeIndex, value);
    }

    public int LanAdmissionPolicyIndex
    {
        get => _lanAdmissionPolicyIndex;
        set => SetProperty(ref _lanAdmissionPolicyIndex, value);
    }

    public bool PortMappingAllowNonLoopback
    {
        get => _portMappingAllowNonLoopback;
        set => SetProperty(ref _portMappingAllowNonLoopback, value);
    }

    public bool InputInjectionEnabled
    {
        get => _inputInjectionEnabled;
        set => SetProperty(ref _inputInjectionEnabled, value);
    }

    // ===== 初始化绑定 =====
    public string SetupUsername
    {
        get => _setupUsername;
        set => SetProperty(ref _setupUsername, value);
    }

    public string SetupPassword
    {
        get => _setupPassword;
        set => SetProperty(ref _setupPassword, value);
    }

    public string SetupConnectionPassword
    {
        get => _setupConnectionPassword;
        set => SetProperty(ref _setupConnectionPassword, value);
    }

    public string SetupMessage
    {
        get => _setupMessage;
        private set
        {
            if (SetProperty(ref _setupMessage, value))
            {
                OnPropertyChanged(nameof(HasSetupMessage));
            }
        }
    }

    public bool HasSetupMessage => !string.IsNullOrEmpty(SetupMessage);

    public bool IsSetupBusy
    {
        get => _isSetupBusy;
        private set
        {
            if (SetProperty(ref _isSetupBusy, value))
            {
                SetupLoginCommand.RaiseCanExecuteChanged();
                SetupRegisterCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string NewPasswordInput
    {
        get => _newPasswordInput;
        set
        {
            if (SetProperty(ref _newPasswordInput, value))
            {
                ChangePasswordCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string Message
    {
        get => _message;
        private set
        {
            if (SetProperty(ref _message, value))
            {
                OnPropertyChanged(nameof(HasMessage));
            }
        }
    }

    public bool HasMessage => !string.IsNullOrEmpty(Message);

    // ===== 与 App 登录会话联动 =====

    /// <summary>App 登录/恢复/刷新后同步本机设备身份到 host.json，并在未启动时自动启动监听。</summary>
    public async Task SyncFromSessionAsync(AccountSession session)
    {
        if (_disposed || session is null)
        {
            return;
        }
        if (string.IsNullOrEmpty(session.DeviceId) || string.IsNullOrEmpty(session.DeviceSecret))
        {
            return;
        }
        bool changed = false;
        if (!string.Equals(_config.DeviceId, session.DeviceId, StringComparison.Ordinal))
        {
            _config.DeviceId = session.DeviceId;
            changed = true;
        }
        if (!string.Equals(_config.DeviceSecret, session.DeviceSecret, StringComparison.Ordinal))
        {
            _config.DeviceSecret = session.DeviceSecret;
            changed = true;
        }
        if (!string.Equals(_config.Username, session.Username, StringComparison.Ordinal))
        {
            _config.Username = session.Username;
            changed = true;
        }
        if (!string.Equals(_config.AccountToken, session.Token, StringComparison.Ordinal))
        {
            _config.AccountToken = session.Token;
            changed = true;
        }
        if (changed)
        {
            try
            {
                _store.Save(_config);
            }
            catch (Exception ex)
            {
                _log.Write($"[host][ui] 保存 host.json 失败: {ex.Message}");
            }
            NotifyConfigChanged();
            ApplyConfigToProperties();
        }
        await EnsureStartedAsync().ConfigureAwait(true);
    }

    /// <summary>被控端即将本地更新（旧接口）：通知控制端 session.updating + bye(reason=updating) 并结束当前会话。</summary>
    public async Task PrepareForUpdateAsync(CancellationToken ct = default)
    {
        HostAgent? agent = _agent;
        if (agent is null)
        {
            return;
        }
        try
        {
            await agent.PrepareForUpdateAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Write($"[host][ui] 更新前通知控制端失败: {ex.Message}");
        }
    }

    /// <summary>强制/手动更新下载前暂停当前入站会话（session.pause → session.paused）。</summary>
    public async Task PauseForUpdateAsync(CancellationToken ct = default)
    {
        if (_serviceBacked)
        {
            string hash = InstanceHash;
            if (string.IsNullOrEmpty(hash))
            {
                return;
            }
            try
            {
                bool paused = await ServiceControlClient.PauseHostForUpdateAsync(hash, ct).ConfigureAwait(true);
                _log.Write($"[host][ui] 服务模式更新前暂停入站会话 handshake={(paused ? "ok" : "failed")}");
            }
            catch (Exception ex)
            {
                _log.Write($"[host][ui] 服务模式更新前暂停入站会话异常: {ex.Message}");
            }
            return;
        }
        HostAgent? agent = _agent;
        if (agent is null)
        {
            return;
        }
        try
        {
            await agent.PauseForUpdateAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Write($"[host][ui] 更新前暂停入站会话失败: {ex.Message}");
        }
    }

    /// <summary>下载阶段/切换前广播 session.updating（downloading + progress / applying）。</summary>
    public async Task BroadcastUpdateStateAsync(string state, int? progress, string? version, CancellationToken ct = default)
    {
        if (_serviceBacked)
        {
            string hash = InstanceHash;
            if (!string.IsNullOrEmpty(hash))
            {
                try
                {
                    await ServiceControlClient.NotifyHostUpdatingAsync(hash, state, progress, version, ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _log.Write($"[host][ui] 服务模式广播更新状态异常: {ex.Message}");
                }
            }
            return;
        }
        HostAgent? agent = _agent;
        if (agent is null)
        {
            return;
        }
        try
        {
            TimeSpan? retry = string.Equals(state, "applying", StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromSeconds(4)
                : null;
            await agent.BroadcastUpdatingAsync(state, progress, version, retry, ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Write($"[host][ui] 广播更新状态失败: {ex.Message}");
        }
    }

    /// <summary>更新失败/取消：恢复当前入站会话。</summary>
    public async Task ResumeAfterUpdateCanceledAsync(CancellationToken ct = default)
    {
        if (_serviceBacked)
        {
            string hash = InstanceHash;
            if (!string.IsNullOrEmpty(hash))
            {
                try
                {
                    await ServiceControlClient.ResumeHostAfterUpdateCanceledAsync(hash, ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _log.Write($"[host][ui] 服务模式恢复入站会话异常: {ex.Message}");
                }
            }
            return;
        }
        HostAgent? agent = _agent;
        if (agent is null)
        {
            return;
        }
        try
        {
            await agent.ResumeAfterUpdateCanceledAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Write($"[host][ui] 恢复入站会话失败: {ex.Message}");
        }
    }

    /// <summary>辅助替换进程已启动：bye(updating) 告别并结束当前入站会话。</summary>
    public async Task FinalizeForUpdateAsync(CancellationToken ct = default)
    {
        if (_serviceBacked)
        {
            string hash = InstanceHash;
            if (!string.IsNullOrEmpty(hash))
            {
                try
                {
                    await ServiceControlClient.FinalizeHostForUpdateAsync(hash, ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _log.Write($"[host][ui] 服务模式更新告别异常: {ex.Message}");
                }
            }
            return;
        }
        HostAgent? agent = _agent;
        if (agent is null)
        {
            return;
        }
        try
        {
            await agent.FinalizeForUpdateAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Write($"[host][ui] 更新告别失败: {ex.Message}");
        }
    }

    /// <summary>强制待更新时拒绝新入站（errorCode=host_updating）；由更新协调器状态变化驱动。</summary>
    public void SetForcedUpdatePending(bool pending)
    {
        _updateForcedPending = pending;
        HostAgent? agent = _agent;
        agent?.SetForcedUpdatePending(pending);
    }

    /// <summary>已绑定设备身份时自动启动被控端监听（App 启动后调用）。</summary>
    public async Task EnsureStartedAsync()
    {
        if (_disposed || !IsProvisioned || _agent is not null || _serviceBacked || _serviceInstalledStopped)
        {
            return;
        }
        await RefreshAutostartModeAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 重新读取自启服务状态并完成本地 Host ↔ 服务模式交接：
    /// 服务运行 -> 停止本地 Host 释放锁并进入 ServiceBacked；服务停止/已安装未运行 -> 不回退本地；服务已移除 -> 恢复本地 Host。
    /// </summary>
    public async Task RefreshAutostartModeAsync()
    {
        if (_disposed)
        {
            return;
        }
        await _modeSwitchGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_disposed)
            {
                return;
            }
            if (!OperatingSystem.IsWindows())
            {
                if (IsProvisioned && _agent is null && !_serviceBacked && !_serviceInstalledStopped)
                {
                    await StartAgentAsync().ConfigureAwait(true);
                }
                return;
            }
            AutostartStatus status;
            try
            {
                status = await _autostart.ReadAsync().ConfigureAwait(true);
            }
            catch
            {
                status = new AutostartStatus { State = AutostartState.Unknown };
            }
            if (status.ServiceInstalled && (status.Running || status.State == AutostartState.Starting))
            {
                if (_agent is not null)
                {
                    _log.Write("[host][ui] 检测到开机自启服务接管，停止本地 Host 并释放跨会话锁以完成交接");
                    await StopAgentAsync().ConfigureAwait(true);
                    _hostLockMessage = string.Empty;
                }
                _serviceInstalledStopped = false;
                EnsureServiceBackedLoops(status);
                // 等待服务脱离 STANDBY（服务循环每 400ms~2s 重试获取 Host 锁）
                string hash = InstanceHash;
                for (int i = 0; i < 20 && !_disposed; i++)
                {
                    ServiceStatusSnapshot? snapshot = string.IsNullOrEmpty(hash)
                        ? null
                        : await ServiceControlClient.GetStatusAsync(hash, TimeSpan.FromMilliseconds(800)).ConfigureAwait(true);
                    if (snapshot is not null)
                    {
                        _serviceStatus = snapshot;
                        if (!string.Equals(snapshot.ServiceState, "STANDBY", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(snapshot.ServiceState, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                    }
                    await Task.Delay(400).ConfigureAwait(true);
                }
                ApplyStatus(BuildIdleStatus());
                NotifyServiceDerived();
                return;
            }
            if (status.ServiceInstalled && status.StartTypeAuto && status.LocalSystemAccount)
            {
                ExitServiceBackedState();
                _serviceInstalledStopped = true;
                _serviceModeMessage = "检测到开机自启服务已安装但未运行；不自动回退本地 Host（避免双监听），请在设置页修复/重启服务";
                _log.Write("[host][ui] " + _serviceModeMessage);
                ApplyStatus(BuildIdleStatus());
                NotifyServiceDerived();
                return;
            }
            bool wasServiceBacked = _serviceBacked;
            ExitServiceBackedState();
            _serviceInstalledStopped = false;
            _serviceModeMessage = "本地单进程模式（服务未启用）";
            if (wasServiceBacked)
            {
                _log.Write("[host][ui] 开机自启服务已移除，切回本地 Host 模式");
            }
            if (IsProvisioned && _agent is null && _config.AccessPolicyValue != HostAccessPolicy.Off)
            {
                await StartAgentAsync().ConfigureAwait(true);
            }
            ApplyStatus(_agent is null ? BuildIdleStatus() : _status);
            NotifyServiceDerived();
        }
        finally
        {
            _modeSwitchGate.Release();
        }
    }

    private void EnsureServiceBackedLoops(AutostartStatus status)
    {
        _serviceBacked = true;
        _serviceStatus = status.ServiceStatus ?? _serviceStatus;
        _serviceModeMessage = "开机自启服务运行中；GUI 不启动本地 HostAgent、不申请 UDP 47820/Punch 端点";
        _hostLockMessage = string.Empty;
        if (_serviceListenerCts is not null && !_serviceListenerCts.IsCancellationRequested)
        {
            return;
        }
        _log.Write("[host][ui] " + _serviceModeMessage);
        _serviceListenerCts?.Dispose();
        _serviceListenerCts = new CancellationTokenSource();
        CancellationToken token = _serviceListenerCts.Token;
        _serviceStatusTask = Task.Run(() => ServiceStatusLoopAsync(token), CancellationToken.None);
        string hash = InstanceHash;
        if (!string.IsNullOrEmpty(hash))
        {
            _ = Task.Run(() => ServiceControlClient.RunApprovalListenerAsync(hash, async (message, ct) =>
            {
                if (string.Equals(message.ApprovalKind, "clipboard", StringComparison.OrdinalIgnoreCase))
                {
                    return await ShowApprovalDialogAsync("剪贴板同步确认",
                        message.Summary ?? "收到来自对端设备的剪贴板内容，是否接收并应用？",
                        TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                }
                var request = new HostApprovalRequest
                {
                    DeviceId = _config.DeviceId,
                    ControllerDeviceId = message.ControllerDeviceId ?? "未知（WAN）",
                    PeerEndPoint = message.PeerEndPoint,
                    Path = message.Path ?? "unknown",
                    AuthMode = message.AuthMode ?? string.Empty,
                    SameAccount = message.SameAccount == true,
                    Summary = message.Summary ?? $"来自 {message.ControllerDeviceId ?? "未知"} 的远程连接请求",
                };
                return await RequestApprovalAsync(request, ct).ConfigureAwait(false);
            }, token), CancellationToken.None);
        }
        ApplyStatus(BuildIdleStatus());
        NotifyServiceDerived();
    }

    private void ExitServiceBackedState()
    {
        _serviceBacked = false;
        _serviceInstalledStopped = false;
        _serviceStatus = null;
        try
        {
            _serviceListenerCts?.Cancel();
        }
        catch
        {
        }
        _serviceListenerCts?.Dispose();
        _serviceListenerCts = null;
        _serviceStatusTask = null;
    }

    private async Task ServiceStatusLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                string hash = InstanceHash;
                if (!string.IsNullOrEmpty(hash))
                {
                    ServiceStatusSnapshot? snapshot = await ServiceControlClient.GetStatusAsync(hash, TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
                    if (snapshot is not null)
                    {
                        _serviceStatus = snapshot;
                        RunOnUi(NotifyServiceDerived);
                    }
                }
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void NotifyServiceDerived()
    {
        OnPropertyChanged(nameof(IsServiceBacked));
        OnPropertyChanged(nameof(ServiceModeText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(IsSessionActive));
        OnPropertyChanged(nameof(CurrentSessionText));
        OnPropertyChanged(nameof(LastSessionText));
        OnPropertyChanged(nameof(LastErrorText));
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(AgentButtonText));
        OnPropertyChanged(nameof(CanToggleAgent));
        DisconnectSessionCommand.RaiseCanExecuteChanged();
    }

    private void DisconnectCurrentSession()
    {
        if (_serviceBacked)
        {
            string hash = InstanceHash;
            if (!string.IsNullOrEmpty(hash))
            {
                _ = ServiceControlClient.DisconnectSessionAsync(hash, TimeSpan.FromSeconds(1));
            }
            return;
        }
        _agent?.DisconnectCurrentSession();
    }

    private void NotifyConfigChanged()
    {
        if (_serviceBacked)
        {
            string hash = InstanceHash;
            if (!string.IsNullOrEmpty(hash))
            {
                _ = ServiceControlClient.NotifyConfigChangedAsync(hash, TimeSpan.FromSeconds(1));
            }
            return;
        }
        _agent?.ReloadConfig(_config);
    }

    /// <summary>统一设置/更新连接密码：调用 Auth 服务端接口并同步本地 host.json 与 App 会话状态。</summary>
    public async Task<DevicePasswordResult> SetConnectionPasswordAsync(string password, CancellationToken ct = default)
    {
        if (password.Length is < 6 or > 128)
        {
            return new DevicePasswordResult { Ok = false, Error = "连接密码需为 6-128 位" };
        }
        if (!IsProvisioned)
        {
            return new DevicePasswordResult { Ok = false, Error = "本机尚未绑定设备" };
        }
        try
        {
            await using var auth = new AuthClient(_config.BuildEndpoints());
            DevicePasswordResult result = await auth.SetDevicePasswordAsync(_config.DeviceId, _config.DeviceSecret, password, ct).ConfigureAwait(true);
            if (!result.Ok)
            {
                return result;
            }
            _config.ConnectionPassword = password;
            try
            {
                _store.Save(_config);
            }
            catch (Exception ex)
            {
                _log.Write($"[host][ui] 保存连接密码失败: {ex.Message}");
            }
            NotifyConfigChanged();
            ApplyConfigToProperties();
            ConnectionPasswordChanged?.Invoke(password, result.Updated);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DevicePasswordResult { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>供退出流程同步终止（不等待异步任务/不依赖 Dispatcher，避免 OnExit 死锁）。</summary>
    public void DisposeForExit()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        DisposeLanMonitor();
        if (_settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }
        try
        {
            _agentCts?.Cancel();
        }
        catch
        {
        }
        try
        {
            _agent?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }
        CrossSessionHostLock? lockHandle = Interlocked.Exchange(ref _hostLock, null);
        lockHandle?.Dispose();
        try
        {
            _serviceListenerCts?.Cancel();
        }
        catch
        {
        }
        try
        {
            _serviceStatusTask?.Wait(TimeSpan.FromMilliseconds(300));
        }
        catch
        {
        }
        _serviceListenerCts?.Dispose();
        _serviceListenerCts = null;
        _modeSwitchGate.Dispose();
    }

    // ===== 操作 =====
    private async Task SetupAsync(bool register)
    {
        if (IsSetupBusy)
        {
            return;
        }
        SetupMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(SetupUsername) || string.IsNullOrEmpty(SetupPassword))
        {
            SetupMessage = "请输入账号与密码";
            return;
        }
        IsSetupBusy = true;
        try
        {
            HostProvisionResult result = await HostProvisioner.ProvisionAsync(
                _config,
                _store,
                SetupUsername,
                SetupPassword,
                string.IsNullOrEmpty(SetupConnectionPassword) ? null : SetupConnectionPassword,
                register,
                _config.BuildEndpoints(),
                msg => _log.Write(msg)).ConfigureAwait(true);
            if (!result.Ok)
            {
                SetupMessage = result.Error ?? "绑定失败";
                return;
            }
            SetupPassword = string.Empty;
            SetupConnectionPassword = string.Empty;
            SetupMessage = "绑定成功，已启动被控端监听";
            ApplyConfigToProperties();
            await StartAgentAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetupMessage = $"绑定异常: {ex.Message}";
        }
        finally
        {
            IsSetupBusy = false;
        }
    }

    private void SetPolicy(string? wire)
    {
        string normalized = string.IsNullOrWhiteSpace(wire) ? "ask" : wire.Trim().ToLowerInvariant();
        if (normalized is not ("off" or "ask" or "allow"))
        {
            normalized = "ask";
        }
        if (string.Equals(_config.AccessPolicy, normalized, StringComparison.Ordinal))
        {
            if (normalized != "off" && IsProvisioned && _agent is null && !_disposed && !_serviceBacked && !_serviceInstalledStopped)
            {
                _ = StartAgentAsync();
            }
            return;
        }
        _config.AccessPolicy = normalized;
        PersistConfig();
        _log.Write($"[host][ui] 切换准入策略为 {normalized}");
        if (normalized != "off" && IsProvisioned && _agent is null && !_disposed && !_serviceBacked && !_serviceInstalledStopped)
        {
            _ = StartAgentAsync();
        }
    }

    private async Task ChangePasswordAsync()
    {
        string password = NewPasswordInput;
        if (password.Length is < 6 or > 128)
        {
            Message = "连接密码需为 6-128 位";
            return;
        }
        if (!IsProvisioned)
        {
            return;
        }
        try
        {
            DevicePasswordResult result = await SetConnectionPasswordAsync(password).ConfigureAwait(true);
            if (!result.Ok)
            {
                string suffix = result.HttpStatus == 429 && result.RetryAfterSeconds is int sec ? $"（请 {sec} 秒后重试）" : string.Empty;
                Message = $"设置连接密码失败: {result.Error}{suffix}";
                return;
            }
            NewPasswordInput = string.Empty;
            Message = result.Updated ? "已更新连接密码（旧票据已失效）" : "已设置连接密码";
            OnPropertyChanged(nameof(ConnectionPasswordText));
        }
        catch (Exception ex)
        {
            Message = $"设置连接密码异常: {ex.Message}";
        }
    }

    private async Task SaveSettingsAsync()
    {
        string oldLanMode = _config.LanMode;
        string oldLanAdmission = _config.LanAdmissionPolicy;
        _config.FileTransferRoot = FileRoot.Trim();
        _config.FileTransferEnabled = FileTransferEnabled;
        _config.ClipboardPolicy = _clipboardPolicyIndex switch
        {
            1 => "off",
            2 => "ask",
            3 => "allow",
            _ => "auto",
        };
        _config.ShellPolicy = _shellPolicyIndex switch
        {
            1 => "off",
            2 => "ask",
            3 => "allow",
            _ => "auto",
        };
        _config.LanMode = _lanModeIndex switch
        {
            1 => "on",
            2 => "off",
            _ => "auto",
        };
        _config.LanAdmissionPolicy = _lanAdmissionPolicyIndex switch
        {
            0 => "off",
            1 => "same_account_only",
            _ => "same_account_and_device_code",
        };
        _config.PortMappingAllowNonLoopbackTargets = PortMappingAllowNonLoopback;
        _config.InputInjectionEnabled = InputInjectionEnabled;
        bool lanChanged = oldLanMode != _config.LanMode || oldLanAdmission != _config.LanAdmissionPolicy;
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存设置失败: {ex.Message}";
            return;
        }
        NotifyConfigChanged();
        if (lanChanged && !_serviceBacked)
        {
            _agent?.RestartListener();
        }
        SyncConfigToSettings();
        ApplyConfigToProperties();
        Message = _serviceBacked ? "设置已保存并通知服务热更新配置" : "设置已保存";
        _log.Write("[host][ui] 设置已保存");
        if (IsProvisioned && _agent is null && !_disposed && !_serviceBacked && !_serviceInstalledStopped)
        {
            await StartAgentAsync().ConfigureAwait(true);
        }
        await Task.CompletedTask.ConfigureAwait(true);
    }

    private async Task ToggleAgentAsync()
    {
        if (_agent is not null)
        {
            await StopAgentAsync().ConfigureAwait(true);
        }
        else
        {
            await StartAgentAsync().ConfigureAwait(true);
        }
    }

    private async Task StartAgentAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_disposed || _agent is not null || !IsProvisioned || _serviceBacked || _serviceInstalledStopped)
            {
                return;
            }
            var lockHandle = new CrossSessionHostLock(_store.FilePath, LegacyTaskMigration.CurrentUserSid());
            if (!lockHandle.Acquired)
            {
                _hostLockMessage = "检测到另一个 P2PRemote 被控端/服务进程正在使用同一配置（host.json），本实例不重复监听；请先退出其他实例或启用开机自启服务托管";
                _log.Write("[host][ui] " + _hostLockMessage);
                ApplyStatus(BuildIdleStatus());
                Message = _hostLockMessage;
                return;
            }
            CrossSessionHostLock? previousLock = Interlocked.Exchange(ref _hostLock, lockHandle);
            previousLock?.Dispose();
            _hostLockMessage = string.Empty;
            _agentCts = new CancellationTokenSource();
            var agent = new HostAgent(new HostAgentOptions
            {
                ConfigStore = _store,
                Config = _config,
                Media = new WindowsHostMediaFactory(msg => _log.Write(msg)),
                ApprovalCallback = RequestApprovalAsync,
                ClipboardApprovalCallback = RequestClipboardApprovalAsync,
                Log = msg => _log.Write(msg),
                StatusChanged = OnAgentStatus,
                AppVersion = BuildInfo.Version,
            });
            _agent = agent;
            agent.SetForcedUpdatePending(_updateForcedPending);
            AgentRunning = true;
            CancellationToken token = _agentCts.Token;
            _agentTask = Task.Run(async () =>
            {
                try
                {
                    await agent.RunAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _log.Write($"[host][ui] Agent 运行异常: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    // 命名 Mutex 具有线程亲和性：必须在获取它的 UI 线程上释放。
                    RunOnUi(() =>
                    {
                        lockHandle.Dispose();
                        if (ReferenceEquals(_hostLock, lockHandle))
                        {
                            _hostLock = null;
                        }
                        if (ReferenceEquals(_agent, agent))
                        {
                            _agent = null;
                            AgentRunning = false;
                            OnPropertyChanged(nameof(StatusText));
                            OnPropertyChanged(nameof(StatusBrush));
                        }
                    });
                }
            }, CancellationToken.None);
            await Task.CompletedTask.ConfigureAwait(true);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private Task StopAgentAsync() => StopAgentCoreAsync(useGate: true);

    private async Task StopAgentCoreAsync(bool useGate)
    {
        if (useGate)
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(true);
        }
        try
        {
            HostAgent? agent = _agent;
            _agent = null;
            AgentRunning = false;
            try
            {
                _agentCts?.Cancel();
            }
            catch
            {
            }
            if (agent is not null)
            {
                try
                {
                    await agent.DisposeAsync().ConfigureAwait(true);
                }
                catch
                {
                }
            }
            Task? task = _agentTask;
            _agentTask = null;
            _agentCts?.Dispose();
            _agentCts = null;
            if (task is not null)
            {
                try
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
                }
                catch
                {
                }
            }
            CrossSessionHostLock? lockHandle = Interlocked.Exchange(ref _hostLock, null);
            lockHandle?.Dispose();
            _hostLockMessage = string.Empty;
            ApplyStatus(_agent is null ? BuildIdleStatus() : _status);
        }
        finally
        {
            if (useGate)
            {
                _lifecycleGate.Release();
            }
        }
    }

    private HostRuntimeInfo BuildIdleStatus() => new()
    {
        DeviceId = _config.DeviceId,
        Username = _config.Username,
        ConnectionPassword = _config.ConnectionPassword,
        Policy = _config.AccessPolicyValue,
        Provisioned = IsProvisioned,
        LastSession = _status.LastSession,
        SessionsServed = _status.SessionsServed,
        ClipboardAvailable = _status.ClipboardAvailable,
        InputInjectionAvailable = _status.InputInjectionAvailable,
    };

    private void OnAgentStatus(HostRuntimeInfo status)
    {
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }
            bool wasActive = IsSessionActive;
            ApplyStatus(status);
            bool isActive = IsSessionActive;
            if (!wasActive && isActive && status.CurrentSession is not null)
            {
                NotifyRequested?.Invoke("P2PRemote 被控端", $"远程会话已建立：{status.CurrentSession.DisplayController}（{status.CurrentSession.Path}）");
            }
        });
    }

    private void ApplyStatus(HostRuntimeInfo status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(HostLockConflict));
        OnPropertyChanged(nameof(IsSessionActive));
        OnPropertyChanged(nameof(CurrentSessionText));
        OnPropertyChanged(nameof(LastSessionText));
        OnPropertyChanged(nameof(LastErrorText));
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(PolicyDescription));
        DisconnectSessionCommand.RaiseCanExecuteChanged();
    }

    private void ApplyConfigToProperties()
    {
        _fileRoot = _config.ResolveFileRoot(_store.DirectoryPath);
        _fileTransferEnabled = _config.FileTransferEnabled;
        _clipboardPolicyIndex = _config.ClipboardModeValue switch
        {
            HostClipboardMode.Off => 1,
            HostClipboardMode.Ask => 2,
            HostClipboardMode.Allow => 3,
            _ => 0,
        };
        _shellPolicyIndex = _config.ShellModeValue switch
        {
            HostShellMode.Off => 1,
            HostShellMode.Ask => 2,
            HostShellMode.Allow => 3,
            _ => 0,
        };
        _lanModeIndex = _config.LanMode switch
        {
            "on" => 1,
            "off" => 2,
            _ => 0,
        };
        _lanAdmissionPolicyIndex = _config.LanAdmissionPolicy switch
        {
            "off" => 0,
            "same_account_only" => 1,
            _ => 2,
        };
        _portMappingAllowNonLoopback = _config.PortMappingAllowNonLoopbackTargets;
        _inputInjectionEnabled = _config.InputInjectionEnabled;
        _policyIndex = _config.AccessPolicyValue switch
        {
            HostAccessPolicy.Off => 0,
            HostAccessPolicy.Allow => 2,
            _ => 1,
        };
        _status = new HostRuntimeInfo
        {
            DeviceId = _config.DeviceId,
            Username = _config.Username,
            ConnectionPassword = _config.ConnectionPassword,
            Policy = _config.AccessPolicyValue,
            Provisioned = IsProvisioned,
            Listening = _status.Listening,
            CurrentSession = _status.CurrentSession,
            LastError = _status.LastError,
            LastSession = _status.LastSession,
            SessionsServed = _status.SessionsServed,
            LastPath = _status.LastPath,
            ClipboardAvailable = _status.ClipboardAvailable,
            InputInjectionAvailable = _status.InputInjectionAvailable,
        };
        OnPropertyChanged(nameof(IsProvisioned));
        OnPropertyChanged(nameof(DeviceCodeText));
        OnPropertyChanged(nameof(UsernameText));
        OnPropertyChanged(nameof(ConnectionPasswordText));
        OnPropertyChanged(nameof(PasswordToggleText));
        OnPropertyChanged(nameof(PolicyIndex));
        OnPropertyChanged(nameof(PolicyDescription));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(HostLockConflict));
        OnPropertyChanged(nameof(IsSessionActive));
        OnPropertyChanged(nameof(CurrentSessionText));
        OnPropertyChanged(nameof(LastSessionText));
        OnPropertyChanged(nameof(LastErrorText));
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(FileRoot));
        OnPropertyChanged(nameof(FileTransferEnabled));
        OnPropertyChanged(nameof(ClipboardPolicyIndex));
        OnPropertyChanged(nameof(ShellPolicyIndex));
        OnPropertyChanged(nameof(LanModeIndex));
        OnPropertyChanged(nameof(LanAdmissionPolicyIndex));
        OnPropertyChanged(nameof(PortMappingAllowNonLoopback));
        OnPropertyChanged(nameof(InputInjectionEnabled));
        OnPropertyChanged(nameof(LanStatusText));
        OnPropertyChanged(nameof(LanDisabledByPublic));
        OnPropertyChanged(nameof(HasLanWarning));
        OnPropertyChanged(nameof(LanWarningText));
        OnPropertyChanged(nameof(LanConflictHint));
        RefreshLanState(force: false, notify: true);
        DisconnectSessionCommand.RaiseCanExecuteChanged();
    }

    // ===== App 设置同步（单一 host.json 为准，AppSettings 同步共享字段） =====

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_suppressSettingsSync || _disposed || _settings is null)
        {
            return;
        }
        string oldLanMode = _config.LanMode;
        string oldLanAdmission = _config.LanAdmissionPolicy;
        if (!SyncSettingsToConfigCore())
        {
            return;
        }
        bool lanChanged = oldLanMode != _config.LanMode || oldLanAdmission != _config.LanAdmissionPolicy;
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            _log.Write($"[host][ui] 同步设置保存失败: {ex.Message}");
        }
        NotifyConfigChanged();
        if (lanChanged && !_serviceBacked)
        {
            _agent?.RestartListener();
        }
        ApplyConfigToProperties();
        if (_config.AccessPolicyValue != HostAccessPolicy.Off && IsProvisioned && _agent is null && !_disposed && !_serviceBacked && !_serviceInstalledStopped)
        {
            _ = StartAgentAsync();
        }
    }

    private bool SyncSettingsToConfigCore()
    {
        if (_settings is null)
        {
            return false;
        }
        AppSettings s = _settings.Current;
        bool changed = false;
        if (_config.FileTransferEnabled != s.FileTransferEnabled)
        {
            _config.FileTransferEnabled = s.FileTransferEnabled;
            changed = true;
        }
        string clipboard = !s.ClipboardSyncEnabled
            ? "off"
            : Math.Clamp(s.ClipboardHostPolicy, 0, 3) switch
            {
                1 => "allow",
                2 => "ask",
                3 => "off",
                _ => "auto",
            };
        if (!string.Equals(_config.ClipboardPolicy, clipboard, StringComparison.Ordinal))
        {
            _config.ClipboardPolicy = clipboard;
            changed = true;
        }
        if (_config.ClipboardAllowSensitive != s.ClipboardAllowSensitiveContent)
        {
            _config.ClipboardAllowSensitive = s.ClipboardAllowSensitiveContent;
            changed = true;
        }
        if (_config.PortMappingAllowNonLoopbackTargets != s.PortMappingAllowNonLoopback)
        {
            _config.PortMappingAllowNonLoopbackTargets = s.PortMappingAllowNonLoopback;
            changed = true;
        }
        if (!string.Equals(_config.PortMappingAllowedHosts, s.PortMappingAllowedHosts, StringComparison.Ordinal))
        {
            _config.PortMappingAllowedHosts = s.PortMappingAllowedHosts;
            changed = true;
        }
        if (!string.Equals(_config.LanMode, s.LanMode, StringComparison.Ordinal))
        {
            _config.LanMode = s.LanMode;
            changed = true;
        }
        if (!string.Equals(_config.LanAdmissionPolicy, s.LanAdmissionPolicy, StringComparison.Ordinal))
        {
            _config.LanAdmissionPolicy = s.LanAdmissionPolicy;
            changed = true;
        }
        if (s.ConfirmBeforeControl && _config.AccessPolicyValue != HostAccessPolicy.Ask)
        {
            _config.AccessPolicy = "ask";
            changed = true;
        }
        else if (!s.ConfirmBeforeControl && _config.AccessPolicyValue == HostAccessPolicy.Ask)
        {
            _config.AccessPolicy = "allow";
            changed = true;
        }
        return changed;
    }

    private void SyncConfigToSettings()
    {
        if (_settings is null)
        {
            return;
        }
        AppSettings s = _settings.Current;
        bool changed = false;
        void Assign(Action apply, bool different)
        {
            if (different)
            {
                apply();
                changed = true;
            }
        }
        Assign(() => s.FileTransferEnabled = _config.FileTransferEnabled, s.FileTransferEnabled != _config.FileTransferEnabled);
        HostClipboardMode mode = _config.ClipboardModeValue;
        bool syncEnabled = mode != HostClipboardMode.Off;
        int hostPolicy = mode switch
        {
            HostClipboardMode.Allow => 1,
            HostClipboardMode.Ask => 2,
            HostClipboardMode.Off => 3,
            _ => 0,
        };
        Assign(() => s.ClipboardSyncEnabled = syncEnabled, s.ClipboardSyncEnabled != syncEnabled);
        Assign(() => s.ClipboardHostPolicy = hostPolicy, s.ClipboardHostPolicy != hostPolicy);
        Assign(() => s.ClipboardAllowSensitiveContent = _config.ClipboardAllowSensitive, s.ClipboardAllowSensitiveContent != _config.ClipboardAllowSensitive);
        Assign(() => s.PortMappingAllowNonLoopback = _config.PortMappingAllowNonLoopbackTargets, s.PortMappingAllowNonLoopback != _config.PortMappingAllowNonLoopbackTargets);
        Assign(() => s.PortMappingAllowedHosts = _config.PortMappingAllowedHosts, !string.Equals(s.PortMappingAllowedHosts, _config.PortMappingAllowedHosts, StringComparison.Ordinal));
        Assign(() => s.LanMode = _config.LanMode, !string.Equals(s.LanMode, _config.LanMode, StringComparison.Ordinal));
        Assign(() => s.LanAdmissionPolicy = _config.LanAdmissionPolicy, !string.Equals(s.LanAdmissionPolicy, _config.LanAdmissionPolicy, StringComparison.Ordinal));
        bool confirm = _config.AccessPolicyValue == HostAccessPolicy.Ask;
        Assign(() => s.ConfirmBeforeControl = confirm, s.ConfirmBeforeControl != confirm);
        if (!changed)
        {
            return;
        }
        _suppressSettingsSync = true;
        try
        {
            _settings.Save();
        }
        catch
        {
        }
        finally
        {
            _suppressSettingsSync = false;
        }
    }

    private void PersistConfig()
    {
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存设置失败: {ex.Message}";
        }
        NotifyConfigChanged();
        SyncConfigToSettings();
        ApplyConfigToProperties();
    }

    private void CopyDeviceCode()
    {
        if (string.IsNullOrEmpty(_config.DeviceId))
        {
            Message = "本机尚未绑定设备";
            return;
        }
        try
        {
            Clipboard.SetText(_config.DeviceId);
            Message = $"已复制设备码 {DeviceCodeText}";
        }
        catch (Exception ex)
        {
            Message = $"复制失败: {ex.Message}";
        }
    }

    private void CopyPassword()
    {
        if (string.IsNullOrEmpty(_config.ConnectionPassword))
        {
            Message = "尚未设置连接密码";
            return;
        }
        try
        {
            Clipboard.SetText(_config.ConnectionPassword);
            Message = "已复制连接密码";
        }
        catch (Exception ex)
        {
            Message = $"复制失败: {ex.Message}";
        }
    }

    private Task<bool> RequestApprovalAsync(HostApprovalRequest request, CancellationToken ct)
    {
        return ShowApprovalDialogAsync("远程连接请求", request.Summary, HostAgent.DefaultApprovalTimeout, ct);
    }

    private Task<bool> RequestClipboardApprovalAsync(ClipboardOffer offer)
    {
        string source = string.IsNullOrEmpty(offer.SourceDeviceId) ? "对端设备" : offer.SourceDeviceId;
        string preview = offer.Preview ?? $"{offer.SizeBytes} 字节";
        string message = $"收到来自设备 {source} 的剪贴板内容：\n{preview}\n\n是否接收并应用到本机剪贴板？";
        return ShowApprovalDialogAsync("剪贴板同步确认", message, TimeSpan.FromSeconds(15), CancellationToken.None);
    }

    private Task<bool> ShowApprovalDialogAsync(string title, string message, TimeSpan timeout, CancellationToken ct)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return Task.FromResult(false);
        }
        if (dispatcher.CheckAccess())
        {
            return Task.FromResult(ShowApprovalDialogCore(title, message, timeout, ct));
        }
        return dispatcher.InvokeAsync(() => ShowApprovalDialogCore(title, message, timeout, ct)).Task;
    }

    private static bool ShowApprovalDialogCore(string title, string message, TimeSpan timeout, CancellationToken ct)
    {
        var window = new ApprovalWindow(title, message, timeout, ct);
        return window.ShowDialog() == true && window.Approved;
    }

    private void RunOnUi(Action action)
    {
        Dispatcher? dispatcher = _dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        dispatcher.BeginInvoke(action);
    }

    private void AppendLogThreadSafe(string line)
    {
        Dispatcher? dispatcher = _dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            AppendLogCore(line);
            return;
        }
        dispatcher.BeginInvoke(() => AppendLogCore(line));
    }

    private void AppendLogCore(string line)
    {
        if (_disposed)
        {
            return;
        }
        Logs.Add(line);
        while (Logs.Count > 300)
        {
            Logs.RemoveAt(0);
        }
    }

    private static string FormatDeviceCode(string deviceId)
    {
        string digits = new((deviceId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length == 9)
        {
            return $"{digits[..3]} {digits[3..6]} {digits[6..]}";
        }
        return string.IsNullOrEmpty(deviceId) ? "未绑定" : deviceId;
    }

    private static MediaBrush Freeze(MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        DisposeLanMonitor();
        if (_settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }
        try
        {
            _serviceListenerCts?.Cancel();
        }
        catch
        {
        }
        try
        {
            await StopAgentCoreAsync(useGate: true).ConfigureAwait(false);
        }
        catch
        {
        }
        _serviceListenerCts?.Dispose();
        _lifecycleGate.Dispose();
    }
}
