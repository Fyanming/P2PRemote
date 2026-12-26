using System.Collections.ObjectModel;
using System.Windows;
using P2PRemote.Agent;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.Views;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Security;

namespace P2PRemote.App.ViewModels;

public sealed class AgentDeviceItem : ObservableObject
{
    private bool _isSelected;
    private readonly Action<AgentDeviceItem>? _onChanged;

    public required string DeviceId { get; init; }
    public required string DisplayName { get; init; }
    public bool IsCurrent { get; init; }
    public string DeviceCodeText => AgentDeviceFormat.Code(DeviceId);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onChanged?.Invoke(this);
            }
        }
    }

    public AgentDeviceItem(Action<AgentDeviceItem>? onChanged = null)
    {
        _onChanged = onChanged;
    }
}

public sealed class AgentHarnessItem
{
    public required HarnessAuthorization Authorization { get; init; }
    public string ProcessName => string.IsNullOrEmpty(Authorization.ProcessName) ? "unknown" : Authorization.ProcessName;
    public string DetailText => $"允许设备：{AgentDeviceFormat.Scope(Authorization.AllowedDeviceIds)} · 首次接入 {AgentDeviceFormat.Time(Authorization.GrantedAt)} · Token 指纹 {HarnessFingerprint.ShortTokenFingerprint(Authorization.TokenFingerprint)}";
    public string RevokeId => Authorization.Id;
}

public static class AgentDeviceFormat
{
    public static string Code(string id) => id.Length == 9 ? $"{id[..3]} {id[3..6]} {id[6..]}" : id;
    public static string Scope(IReadOnlyList<string> ids) => ids.Count == 0 ? "（无，全部拒绝）" : string.Join("、", ids.Select(i => "设备 " + (i.Length >= 4 ? i[^4..] : i)));
    public static string Time(string? ts) => DateTimeOffset.TryParse(ts, out DateTimeOffset t) ? t.ToLocalTime().ToString("HH:mm") : "-";
}

public sealed class AgentSettingsViewModel : ObservableObject
{
    private readonly AgentControlService? _service;
    private readonly ToastService _toast;
    private bool _loadingDevices;
    private bool _isBusy;
    private bool _isTokenRevealed;
    private string _statusText = "未启用";
    private string _bannerText = "Agent 接入默认关闭；启用后仅监听本机回环 127.0.0.1:47821，不内置模型，所有命令仍需被控端逐条确认。";
    private string _bannerTone = "Info";
    private bool _isVersionGateActive;
    private string _versionGateTitle = string.Empty;
    private string _versionGateMessage = string.Empty;
    private bool _allowAdminRequest;
    private string _tokenMetaText = "64 位 hex · DPAPI 本机存储";
    private int _selectedDeviceCount;
    private int _totalDeviceCount;

    public AgentSettingsViewModel(AgentControlService? service, ToastService toast)
    {
        _service = service;
        _toast = toast;
        Devices = new ObservableCollection<AgentDeviceItem>();
        HarnessItems = new ObservableCollection<AgentHarnessItem>();
        RecentEvents = new ObservableCollection<AuditLogRow>();
        ToggleApiCommand = new AsyncRelayCommand(ToggleApiAsync, () => !IsBusy && !IsVersionGateActive);
        ToggleRevealTokenCommand = new RelayCommand(() => IsTokenRevealed = !IsTokenRevealed);
        CopyTokenCommand = new RelayCommand(CopyToken);
        RotateTokenCommand = new AsyncRelayCommand(RotateTokenAsync, () => !IsBusy && !IsVersionGateActive && IsApiEnabled);
        RefreshDevicesCommand = new AsyncRelayCommand(RefreshDevicesAsync, () => !IsBusy);
        RevokeHarnessCommand = new RelayCommand(p =>
        {
            if (p is AgentHarnessItem item)
            {
                RevokeHarness(item);
            }
        });
        OpenAuditCommand = new RelayCommand(() => OpenAuditRequested?.Invoke());
        CheckUpdateCommand = new RelayCommand(() => _toast.Show("请从发布页下载新版客户端后重试（客户端版本过低时 Agent 操作不可用）", ToastKind.Info));
        if (_service is not null)
        {
            _service.StateChanged += OnServiceStateChanged;
            _service.EventPublished += OnServiceEvent;
            _allowAdminRequest = _service.Settings.AllowAdminRequest;
            RefreshFromState();
        }
    }

    public ObservableCollection<AgentDeviceItem> Devices { get; }
    public ObservableCollection<AgentHarnessItem> HarnessItems { get; }
    public ObservableCollection<AuditLogRow> RecentEvents { get; }
    public AsyncRelayCommand ToggleApiCommand { get; }
    public RelayCommand ToggleRevealTokenCommand { get; }
    public RelayCommand CopyTokenCommand { get; }
    public AsyncRelayCommand RotateTokenCommand { get; }
    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public RelayCommand RevokeHarnessCommand { get; }
    public RelayCommand OpenAuditCommand { get; }
    public RelayCommand CheckUpdateCommand { get; }
    public event Action? OpenAuditRequested;
    
    public bool IsApiEnabled => _service?.IsApiRunning ?? false;
    public bool ApiSwitchChecked
    {
        get => IsApiEnabled;
        set
        {
            if (value != IsApiEnabled)
            {
                ToggleApiCommand.Execute(null);
            }
            OnPropertyChanged();
        }
    }
    public bool IsTokenAvailable => !string.IsNullOrEmpty(_service?.CurrentToken);
    public string TokenDisplayText
    {
        get
        {
            string? token = _service?.CurrentToken;
            if (string.IsNullOrEmpty(token))
            {
                return "尚未生成 Token";
            }
            return IsTokenRevealed ? token : "••…" + token[^4..];
        }
    }
    public string TokenButtonText => IsTokenRevealed ? "隐藏" : "显示";
    public string TokenMetaText { get => _tokenMetaText; private set => SetProperty(ref _tokenMetaText, value); }
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) { ToggleApiCommand.RaiseCanExecuteChanged(); RotateTokenCommand.RaiseCanExecuteChanged(); RefreshDevicesCommand.RaiseCanExecuteChanged(); } } }
    public bool IsTokenRevealed { get => _isTokenRevealed; set { if (SetProperty(ref _isTokenRevealed, value)) { OnPropertyChanged(nameof(TokenDisplayText)); OnPropertyChanged(nameof(TokenButtonText)); } } }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string BannerText { get => _bannerText; private set => SetProperty(ref _bannerText, value); }
    public string BannerTone { get => _bannerTone; private set => SetProperty(ref _bannerTone, value); }
    public bool IsVersionGateActive { get => _isVersionGateActive; private set { if (SetProperty(ref _isVersionGateActive, value)) { ToggleApiCommand.RaiseCanExecuteChanged(); } } }
    public string VersionGateTitle { get => _versionGateTitle; private set => SetProperty(ref _versionGateTitle, value); }
    public string VersionGateMessage { get => _versionGateMessage; private set => SetProperty(ref _versionGateMessage, value); }
    public string ListenText => "127.0.0.1:47821";
    public string HarnessCountText => $"{(IsApiEnabled ? HarnessItems.Count : 0)} 个 Harness 已授权";
    public bool HasHarnessItems => HarnessItems.Count > 0;
    public string DeviceCountText => $"已选 {_selectedDeviceCount} / {_totalDeviceCount} 台";
    public bool ShowEmptyDeviceWarning => IsApiEnabled && _selectedDeviceCount == 0;
    public string EmptyDeviceWarningText => "当前未允许任何设备（空选 = 全部拒绝，返回 403 DEVICE_NOT_ALLOWED）";
    public string RecentEventsEmptyText => "暂无接入事件";
    public string ApiEndpointText => $"http://{ListenText}";
    public string HarnessHint => "新 Harness 首次携带有效 Token 连接时，会在本机弹出「新的 Harness 请求接入」并确认设备范围；撤销后下次连接需重新授权。";
    public string AdvancedLimitsText => "并发会话上限 4 · 默认超时 60s · 输出上限 1 MiB · 请求体 ≤ 64 KiB · 限流 120 req/min";
    public string AdminSwitchDescription => "允许 Harness 为单个会话请求管理员模式；仍需被控端本机允许（且被控端已开启管理员权限），每条管理员命令仍逐条确认。默认关闭，API 无法开启。";

    public bool AllowAdminRequest
    {
        get => _allowAdminRequest;
        set
        {
            if (SetProperty(ref _allowAdminRequest, value) && _service is not null)
            {
                _service.SetAllowAdminRequest(value);
            }
        }
    }

    public void SelectTab()
    {
        if (_service is not null)
        {
            RefreshFromState();
            _ = RefreshDevicesAsync();
        }
    }

    /// <summary>P2-07：离开设置/Agent 页面时自动隐藏 Token 明文。</summary>
    public void HideToken() => IsTokenRevealed = false;

    public async Task InitializeAsync()
    {
        if (_service is null)
        {
            return;
        }
        await _service.InitializeIfEnabledAsync().ConfigureAwait(true);
        await RefreshDevicesAsync().ConfigureAwait(true);
    }

    private void OnServiceStateChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshFromState));
    }

    private void OnServiceEvent(string eventName, string? sessionId, string? jobId, object data)
    {
        if (eventName.StartsWith("harness", StringComparison.OrdinalIgnoreCase))
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshFromState));
        }
    }

    public void RefreshFromState()
    {
        if (_service is null)
        {
            return;
        }
        IsVersionGateActive = _service.IsVersionGateActive;
        VersionGateTitle = _service.VersionGateTitle ?? string.Empty;
        VersionGateMessage = _service.VersionGateMessage ?? string.Empty;
        bool running = _service.IsApiRunning;
        var token = _service.CurrentToken;
        TokenMetaText = string.IsNullOrEmpty(token)
            ? "启用时自动生成 64 位 hex Token · DPAPI 本机存储"
            : "64 位 hex · DPAPI 本机存储";
        if (IsVersionGateActive)
        {
            StatusText = "426 版本门控：不可用";
            BannerTone = "Danger";
            BannerText = VersionGateTitle;
        }
        else if (!string.IsNullOrEmpty(_service.LastError))
        {
            StatusText = "启动失败";
            BannerTone = "Danger";
            BannerText = _service.LastError!;
        }
        else if (running)
        {
            StatusText = "已启用 · 监听 127.0.0.1:47821";
            BannerTone = "Ok";
            BannerText = $"已启用 · 监听 127.0.0.1:47821 · {HarnessItems.Count} 个 Harness 已授权";
        }
        else
        {
            StatusText = "未启用";
            BannerTone = "Info";
            BannerText = "Agent 接入默认关闭；启用后仅监听本机回环 127.0.0.1:47821，不内置模型，所有命令仍需被控端逐条确认。";
        }
        OnPropertyChanged(nameof(IsApiEnabled));
        OnPropertyChanged(nameof(ApiSwitchChecked));
        OnPropertyChanged(nameof(IsTokenAvailable));
        OnPropertyChanged(nameof(TokenDisplayText));
        OnPropertyChanged(nameof(TokenButtonText));
        OnPropertyChanged(nameof(HarnessCountText));
        OnPropertyChanged(nameof(ShowEmptyDeviceWarning));
        ToggleApiCommand.RaiseCanExecuteChanged();
        RotateTokenCommand.RaiseCanExecuteChanged();
        RefreshHarnessList();
        RefreshRecentEvents();
    }

    private void RefreshHarnessList()
    {
        HarnessItems.Clear();
        if (_service is null)
        {
            return;
        }
        foreach (HarnessAuthorization auth in _service.HarnessStore.List().OrderByDescending(a => a.GrantedAt, StringComparer.Ordinal))
        {
            HarnessItems.Add(new AgentHarnessItem { Authorization = auth });
        }
        OnPropertyChanged(nameof(HasHarnessItems));
        OnPropertyChanged(nameof(HarnessCountText));
        OnPropertyChanged(nameof(ShowEmptyDeviceWarning));
    }

    private void RefreshRecentEvents()
    {
        if (_service is null)
        {
            return;
        }
        string directory = _service.AuditDirectory;
        _ = Task.Run(() =>
        {
            IReadOnlyList<AuditLogRow> rows;
            try
            {
                rows = AuditLogReader.ReadDirectory(directory, "agent-controller-*.jsonl", 200);
            }
            catch
            {
                return;
            }
            IReadOnlyList<AuditLogRow> latest = rows.Take(3).ToList();
            void Apply()
            {
                RecentEvents.Clear();
                foreach (AuditLogRow row in latest)
                {
                    RecentEvents.Add(row);
                }
            }
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                Apply();
            }
            else
            {
                dispatcher.BeginInvoke(new Action(Apply));
            }
        });
    }

    public async Task RefreshDevicesAsync()
    {
        if (_service is null)
        {
            return;
        }
        IsBusy = true;
        try
        {
            IReadOnlyList<DeviceInfo> devices = await _service.RefreshDevicesAsync().ConfigureAwait(true);
            _loadingDevices = true;
            try
            {
                var previous = Devices.Where(d => d.IsSelected).Select(d => d.DeviceId).ToHashSet(StringComparer.Ordinal);
                Devices.Clear();
                foreach (DeviceInfo d in devices)
                {
                    bool isCurrent = string.Equals(d.DeviceId, _service.LocalDeviceId, StringComparison.Ordinal);
                    var item = new AgentDeviceItem(OnDeviceSelectionChanged)
                    {
                        DeviceId = d.DeviceId,
                        DisplayName = isCurrent ? $"本机设备 {d.DeviceId[^4..]}" : $"同账号设备 {d.DeviceId[^4..]}",
                        IsCurrent = isCurrent,
                    };
                    item.IsSelected = !isCurrent && _service.Settings.IsDeviceAllowed(d.DeviceId);
                    Devices.Add(item);
                }
                _totalDeviceCount = Devices.Count;
                _selectedDeviceCount = Devices.Count(d => d.IsSelected);
                if (_service.Settings.AllowedDeviceIds.Count == 0 && previous.Count == 0)
                {
                    // 保守默认：不自动勾选任何设备
                }
            }
            finally
            {
                _loadingDevices = false;
            }
            UpdateDeviceCounts();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void OnDeviceSelectionChanged(AgentDeviceItem item)
    {
        if (_loadingDevices || _service is null)
        {
            return;
        }
        UpdateDeviceCounts();
        List<string> selected = Devices.Where(d => d.IsSelected).Select(d => d.DeviceId).ToList();
        await _service.UpdateAllowedDevicesAsync(selected).ConfigureAwait(true);
    }

    private void UpdateDeviceCounts()
    {
        _totalDeviceCount = Devices.Count;
        _selectedDeviceCount = Devices.Count(d => d.IsSelected);
        OnPropertyChanged(nameof(DeviceCountText));
        OnPropertyChanged(nameof(ShowEmptyDeviceWarning));
    }

    private async Task ToggleApiAsync()
    {
        if (_service is null)
        {
            return;
        }
        Window? owner = Application.Current?.MainWindow;
        if (!IsApiEnabled)
        {
            bool ok = ConfirmDialogWindow.Show(owner,
                "启用 Agent 接入？",
                "启用后本机将开放 Agent 接入接口，供你自行运行的外部 Harness 使用。",
                "启用并生成 Token",
                "• 仅监听 127.0.0.1:47821，拒绝非回环来源并校验 Host 头\n• 自动生成 64 位 hex Token（DPAPI 本机存储）\n• 允许设备默认为空（空选 = 全部拒绝）\n• 每条命令仍需被控端本机逐条确认\n• 新 Harness 首次接入需本机授权（403 HARNESS_APPROVAL_REQUIRED）");
            if (!ok)
            {
                return;
            }
            IsBusy = true;
            try
            {
                bool started = await _service.StartApiAsync().ConfigureAwait(true);
                if (started)
                {
                    _toast.Show("Agent 接入已启用 · 监听 127.0.0.1:47821", ToastKind.Success, 2800);
                }
                else if (_service.IsVersionGateActive)
                {
                    _toast.Show("客户端版本过低（426），Agent 操作不可用", ToastKind.Warning, 3200);
                }
                else
                {
                    _toast.Show($"Agent 接入启动失败：{_service.LastError}", ToastKind.Warning, 3200);
                }
            }
            finally
            {
                IsBusy = false;
            }
        }
        else
        {
            bool ok = ConfirmDialogWindow.Show(owner,
                "停用 Agent 接入？",
                "停用后将立即断开已连接的 Harness 并取消运行中作业；Token 保留，重新启用后继续使用。",
                "停用接入");
            if (!ok)
            {
                return;
            }
            IsBusy = true;
            try
            {
                await _service.StopApiAsync().ConfigureAwait(true);
                _toast.Show("Agent 接入已停用", ToastKind.Info);
            }
            finally
            {
                IsBusy = false;
            }
        }
        RefreshFromState();
    }

    private void CopyToken()
    {
        string? token = _service?.CurrentToken;
        if (string.IsNullOrEmpty(token))
        {
            _toast.Show("尚未生成 Token，请先启用 Agent 接入", ToastKind.Info);
            return;
        }
        try
        {
            Clipboard.SetText(token);
            _toast.Show("已复制 Token（仅通过 Authorization: Bearer 传递，不要发到聊天或截图）", ToastKind.Success, 2800);
        }
        catch (Exception ex)
        {
            _toast.Show($"复制失败：{ex.Message}", ToastKind.Warning);
        }
    }

    private async Task RotateTokenAsync()
    {
        if (_service is null)
        {
            return;
        }
        bool ok = ConfirmDialogWindow.Show(Application.Current?.MainWindow,
            "轮换 Token？",
            "轮换后旧 Token 立即失效（401 TOKEN_INVALID），已连接 Harness 会被断开并需重新授权。",
            "轮换 Token",
            "• 旧 Token 立即失效无法恢复\n• 已授权 Harness 全部清空，需重新确认\n• 允许设备范围保持不变\n• 审计只记轮换与 401 事件，不记 Token 内容",
            danger: true);
        if (!ok)
        {
            return;
        }
        IsBusy = true;
        try
        {
            _service.RotateToken();
            IsTokenRevealed = false;
            RefreshFromState();
            _toast.Show("Token 已轮换，旧 Token 立即失效；已授权 Harness 需重新确认", ToastKind.Warning, 3400);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RevokeHarness(AgentHarnessItem item)
    {
        if (_service is null)
        {
            return;
        }
        bool ok = ConfirmDialogWindow.Show(Application.Current?.MainWindow,
            "撤销 Harness 授权？",
            $"撤销 {item.ProcessName} 的接入授权后，下次连接需重新确认；Token 仍然有效。",
            "撤销授权", danger: true);
        if (ok)
        {
            _service.RevokeHarness(item.Authorization.Id);
            RefreshFromState();
        }
    }
}
