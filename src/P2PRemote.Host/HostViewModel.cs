using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using System.Windows.Threading;
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Host;

namespace P2PRemote.Host;

/// <summary>被控端 Host 最小 UI 视图模型：设备身份/连接密码/在线状态/当前会话/策略/功能开关/日志。</summary>
public sealed class HostViewModel : HostObservable, IAsyncDisposable
{
    private static readonly MediaBrush OnlineBrush = Freeze(MediaColor.FromRgb(0x18, 0xB9, 0x2A));
    private static readonly MediaBrush WarnBrush = Freeze(MediaColor.FromRgb(0xFF, 0xB2, 0x00));
    private static readonly MediaBrush OfflineBrush = Freeze(MediaColor.FromRgb(0x9A, 0xA5, 0xAF));
    private static readonly MediaBrush DangerBrush = Freeze(MediaColor.FromRgb(0xE5, 0x48, 0x4D));

    private readonly HostArguments _args;
    private readonly HostConfigStore _store;
    private readonly HostLog _log;
    private readonly Dispatcher? _dispatcher;
    private HostConfig _config;
    private HostRuntimeInfo _status;
    private HostAgent? _agent;
    private CancellationTokenSource? _agentCts;
    private Task? _agentTask;
    private bool _disposed;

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
    private int _lanModeIndex;
    private bool _portMappingAllowNonLoopback;
    private bool _inputInjectionEnabled = true;
    private int _policyIndex;
    private bool _agentRunning;

    public HostViewModel(HostArguments args, bool autoStart = true)
    {
        _args = args;
        _store = new HostConfigStore(args.ConfigPath);
        _config = _store.Load();
        if (!string.IsNullOrWhiteSpace(args.PolicyOverride))
        {
            _config.AccessPolicy = args.PolicyOverride.Trim().ToLowerInvariant();
        }
        _dispatcher = System.Windows.Application.Current?.Dispatcher;
        _log = new HostLog(args.ResolveLogPath(_store.DirectoryPath), AppendLogThreadSafe);
        _status = new HostRuntimeInfo
        {
            DeviceId = _config.DeviceId,
            Username = _config.Username,
            ConnectionPassword = _config.ConnectionPassword,
            Policy = _config.AccessPolicyValue,
            Provisioned = !string.IsNullOrEmpty(_config.DeviceId) && !string.IsNullOrEmpty(_config.DeviceSecret),
        };

        Logs = new ObservableCollection<string>();
        ClipboardPolicyOptions = new[] { "自动（同账号允许 / 跨账号询问）", "关闭", "始终询问", "始终允许" };
        LanModeOptions = new[] { "自动（专用网络开 / 公用网络关）", "开启", "关闭" };

        TogglePasswordVisibleCommand = new HostRelayCommand(() => PasswordVisible = !PasswordVisible);
        CopyDeviceCodeCommand = new HostRelayCommand(CopyDeviceCode);
        CopyPasswordCommand = new HostRelayCommand(CopyPassword);
        ChangePasswordCommand = new HostAsyncRelayCommand(ChangePasswordAsync, () => IsProvisioned && !string.IsNullOrEmpty(NewPasswordInput));
        SetPolicyCommand = new HostRelayCommand(p => SetPolicy(p?.ToString()));
        SaveSettingsCommand = new HostAsyncRelayCommand(SaveSettingsAsync, () => IsProvisioned);
        ToggleAgentCommand = new HostAsyncRelayCommand(ToggleAgentAsync, () => IsProvisioned);
        DisconnectSessionCommand = new HostRelayCommand(() => _agent?.DisconnectCurrentSession(), () => IsSessionActive);
        SetupLoginCommand = new HostAsyncRelayCommand(() => SetupAsync(register: false), () => !IsSetupBusy);
        SetupRegisterCommand = new HostAsyncRelayCommand(() => SetupAsync(register: true), () => !IsSetupBusy);
        ClearMessageCommand = new HostRelayCommand(() => Message = string.Empty);

        AgentService = new AgentHostService(_config, msg => _log.Write(msg), () => RunOnUi(() => DisconnectSessionCommand.Execute(null)));
        ApplyConfigToProperties();
        if (autoStart && _args.AutoStart && IsProvisioned)
        {
            _ = StartAgentAsync();
        }
    }

    public ObservableCollection<string> Logs { get; }
    public IReadOnlyList<string> ClipboardPolicyOptions { get; }
    public IReadOnlyList<string> LanModeOptions { get; }

    public HostRelayCommand TogglePasswordVisibleCommand { get; }
    public HostRelayCommand CopyDeviceCodeCommand { get; }
    public HostRelayCommand CopyPasswordCommand { get; }
    public HostAsyncRelayCommand ChangePasswordCommand { get; }
    public HostRelayCommand SetPolicyCommand { get; }
    public HostAsyncRelayCommand SaveSettingsCommand { get; }
    public HostAsyncRelayCommand ToggleAgentCommand { get; }
    public HostRelayCommand DisconnectSessionCommand { get; }
    public HostAsyncRelayCommand SetupLoginCommand { get; }
    public HostAsyncRelayCommand SetupRegisterCommand { get; }
    public HostRelayCommand ClearMessageCommand { get; }

    /// <summary>托盘气泡通知（会话开始/结束等）。</summary>
    public event Action<string, string>? NotifyRequested;

    public HostConfig Config => _config;
    public AgentHostService AgentService { get; }

    public void SetAgentEnabled(bool enabled)
    {
        if (_config.AgentEnabled == enabled)
        {
            return;
        }
        _config.AgentEnabled = enabled;
        if (!enabled)
        {
            _config.AgentAdminAllowed = false;
        }
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存 Agent 配置失败: {ex.Message}";
        }
        AgentService.UpdateConfig(_config);
        _log.Write($"[host][ui] Agent 操作总开关={(enabled ? "开" : "关")}");
        ApplyConfigToProperties();
        if (!enabled && AgentService.ActiveChannel4Sessions > 0)
        {
            // 关闭总开关立即停止当前 Agent 会话/作业并断开连接
            AgentService.RequestStop();
        }
    }

    public void SetAgentAdminAllowed(bool allowed)
    {
        _config.AgentAdminAllowed = allowed && _config.AgentEnabled;
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存 Agent 配置失败: {ex.Message}";
        }
        AgentService.UpdateConfig(_config);
        _log.Write($"[host][ui] Agent 管理员请求={(allowed ? "允许" : "关闭")}");
        OnPropertyChanged(nameof(Config));
    }

    public void SetAgentConfirmTimeout(int seconds)
    {
        _config.AgentConfirmTimeoutSec = Math.Clamp(seconds, 5, 600);
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存 Agent 配置失败: {ex.Message}";
        }
        AgentService.UpdateConfig(_config);
        _log.Write($"[host][ui] Agent 确认超时={_config.AgentConfirmTimeoutSec}s");
    }

    public void OpenAgentSettings()
    {
        var window = new AgentHostSettingsWindow
        {
            DataContext = new AgentHostSettingsViewModel(this),
        };
        if (MainHostWindow is { IsVisible: true } owner)
        {
            window.Owner = owner;
        }
        window.Show();
    }

    public void OpenAgentAudit()
    {
        var window = new HostAuditWindow
        {
            DataContext = new HostAuditViewModel(AgentService),
        };
        if (MainHostWindow is { IsVisible: true } owner)
        {
            window.Owner = owner;
        }
        window.Show();
    }

    public void StopAgentSessionNow()
    {
        AgentService.RequestStop();
    }

    public Window? MainHostWindow { get; set; }

    public bool IsProvisioned => _status.Provisioned || (!string.IsNullOrEmpty(_config.DeviceId) && !string.IsNullOrEmpty(_config.DeviceSecret));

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
        HostAccessPolicy.Off => "Off：不接受任何入站连接（本机仍在线心跳由服务端判定离线）",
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
            return "正在启动";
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
            if (!string.IsNullOrEmpty(_status.LastError))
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

    public bool IsSessionActive => _status.CurrentSession is not null;

    public string CurrentSessionText
    {
        get
        {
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
            HostSessionRunResult? last = _status.LastSession;
            if (last is null)
            {
                return $"累计会话：{_status.SessionsServed} 次";
            }
            HostSessionStats v = last.Video;
            return $"最近会话：采集 {v.FramesCaptured} 帧 / 编码 {v.FramesEncoded} 帧 / {v.Fps:F1} fps / {v.BitrateMbps:F2} Mbps · 编码器 {v.Encoder}（硬件={v.HardwareEncoder}）\n输入事件：收到 {last.InputEventsReceived}，注入 {last.InputEventsInjected} · 累计会话 {_status.SessionsServed} 次";
        }
    }

    public string LastErrorText => _status.LastError ?? string.Empty;

    public string CapabilityText =>
        $"剪贴板桥：{(_status.ClipboardAvailable ? "已接入（本机剪贴板 ↔ 信道 3）" : "未接入")}  ·  输入注入：{(_status.InputInjectionAvailable ? "已接入（信道 2 → Win32 SendInput）" : "当前会话不可注入（需交互式桌面）")}";

    public string AgentButtonText => _agentRunning ? "停止监听" : "启动监听";

    public bool AgentRunning
    {
        get => _agentRunning;
        private set
        {
            if (SetProperty(ref _agentRunning, value))
            {
                OnPropertyChanged(nameof(AgentButtonText));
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

    public int LanModeIndex
    {
        get => _lanModeIndex;
        set => SetProperty(ref _lanModeIndex, value);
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
            return;
        }
        _config.AccessPolicy = normalized;
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存策略失败: {ex.Message}";
        }
        _log.Write($"[host][ui] 切换准入策略为 {normalized}");
        _agent?.ReloadConfig(_config);
        ApplyConfigToProperties();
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
            await using var auth = new AuthClient(_config.BuildEndpoints());
            DevicePasswordResult result = await auth.SetDevicePasswordAsync(_config.DeviceId, _config.DeviceSecret, password).ConfigureAwait(true);
            if (!result.Ok)
            {
                string suffix = result.HttpStatus == 429 && result.RetryAfterSeconds is int sec ? $"（请 {sec} 秒后重试）" : string.Empty;
                Message = $"设置连接密码失败: {result.Error}{suffix}";
                return;
            }
            _config.ConnectionPassword = password;
            _store.Save(_config);
            NewPasswordInput = string.Empty;
            Message = result.Updated ? "已更新连接密码（旧票据已失效）" : "已设置连接密码";
            _agent?.ReloadConfig(_config);
            ApplyConfigToProperties();
            OnPropertyChanged(nameof(ConnectionPasswordText));
        }
        catch (Exception ex)
        {
            Message = $"设置连接密码异常: {ex.Message}";
        }
    }

    private async Task SaveSettingsAsync()
    {
        int oldLanIndex = _config.LanMode switch
        {
            "on" => 1,
            "off" => 2,
            _ => 0,
        };
        bool lanChanged = _lanModeIndex != oldLanIndex;
        _config.FileTransferRoot = FileRoot.Trim();
        _config.FileTransferEnabled = FileTransferEnabled;
        _config.ClipboardPolicy = _clipboardPolicyIndex switch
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
        _config.PortMappingAllowNonLoopbackTargets = PortMappingAllowNonLoopback;
        _config.InputInjectionEnabled = InputInjectionEnabled;
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex)
        {
            Message = $"保存设置失败: {ex.Message}";
            return;
        }
        _agent?.ReloadConfig(_config);
        if (lanChanged)
        {
            _agent?.RestartListener();
        }
        Message = "设置已保存";
        _log.Write("[host][ui] 设置已保存");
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
        if (_disposed || _agent is not null || !IsProvisioned)
        {
            return;
        }
        _agentCts = new CancellationTokenSource();
        var agent = new HostAgent(new HostAgentOptions
        {
            ConfigStore = _store,
            Config = _config,
            Media = new WindowsHostMediaFactory(msg => _log.Write(msg)),
            ApprovalCallback = RequestApprovalAsync,
            ClipboardApprovalCallback = RequestClipboardApprovalAsync,
            Channel4Handler = AgentService,
            Log = msg => _log.Write(msg),
            StatusChanged = OnAgentStatus,
        });
        _agent = agent;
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
                RunOnUi(() =>
                {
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

    private async Task StopAgentAsync()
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
        ApplyStatus(_agent is null ? BuildIdleStatus() : _status);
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
        _lanModeIndex = _config.LanMode switch
        {
            "on" => 1,
            "off" => 2,
            _ => 0,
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
        OnPropertyChanged(nameof(IsSessionActive));
        OnPropertyChanged(nameof(CurrentSessionText));
        OnPropertyChanged(nameof(LastSessionText));
        OnPropertyChanged(nameof(LastErrorText));
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(FileRoot));
        OnPropertyChanged(nameof(FileTransferEnabled));
        OnPropertyChanged(nameof(ClipboardPolicyIndex));
        OnPropertyChanged(nameof(LanModeIndex));
        OnPropertyChanged(nameof(PortMappingAllowNonLoopback));
        OnPropertyChanged(nameof(InputInjectionEnabled));
        DisconnectSessionCommand.RaiseCanExecuteChanged();
    }

    private int LanModeIndexFromConfig() => _config.LanMode switch
    {
        "on" => 1,
        "off" => 2,
        _ => 0,
    };

    private void CopyDeviceCode()
    {
        if (string.IsNullOrEmpty(_config.DeviceId))
        {
            Message = "本机尚未绑定设备";
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(_config.DeviceId);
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
            System.Windows.Clipboard.SetText(_config.ConnectionPassword);
            Message = "已复制连接密码";
        }
        catch (Exception ex)
        {
            Message = $"复制失败: {ex.Message}";
        }
    }

    private Task<bool> RequestApprovalAsync(HostApprovalRequest request, CancellationToken ct)
    {
        return ShowApprovalDialogAsync("远程连接请求", request.Summary, TimeSpan.FromSeconds(10), ct);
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
        Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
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
        Dispatcher? dispatcher = _dispatcher ?? System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        dispatcher.BeginInvoke(action);
    }

    private void AppendLogThreadSafe(string line)
    {
        Dispatcher? dispatcher = _dispatcher ?? System.Windows.Application.Current?.Dispatcher;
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
        await StopAgentAsync().ConfigureAwait(false);
        try
        {
            await AgentService.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
