using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Presence;

namespace P2PRemote.App.ViewModels;

public sealed class DevicesViewModel : ObservableObject, IDisposable
{
    private const int PresenceProbeIntervalMs = 2000;
    private const int OfflineFailureThreshold = 3;
    private static readonly TimeSpan PresenceProbeTimeout = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan PresenceOnlineTtl = TimeSpan.FromSeconds(15);

    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly HostViewModel? _host;
    private readonly Action<RemoteRequest> _openRemote;
    private readonly Dictionary<string, DevicePresence> _observedPresence = new();
    private readonly PresenceProbeClient _probeClient;
    private readonly DispatcherTimer _presenceTimer;
    private readonly Dictionary<string, PresenceStabilizer> _presenceTracks = new(StringComparer.Ordinal);
    private readonly object _presenceGate = new();
    private bool _pageActive;
    private bool _windowVisible = true;
    private bool _disposed;
    private int _pollInFlight;
    private long _lastImmediateProbeTicks;

    private DeviceModel? _selectedDevice;
    private DeviceModel? _localDevice;
    private DeviceModel? _terminalDevice;
    private int _filterMode;
    private bool _isRefreshing;
    private string _localPasswordInput = string.Empty;
    private string _localPasswordMessage = string.Empty;
    private bool _isLocalPasswordBusy;
    private bool _isConnectDialogOpen;
    private int _connectMode;
    private string _connectDeviceCodeRaw = string.Empty;
    private string _connectDeviceCodeDisplay = string.Empty;
    private string _connectPassword = string.Empty;
    private bool _connectPasswordVisible;
    private string _connectCodeError = string.Empty;
    private string _connectPasswordError = string.Empty;
    private string _connectGeneralError = string.Empty;
    private bool _isTerminalOpen;
    private bool _isFileDrawerOpen;
    private string _overlayDeviceName = string.Empty;
    private bool _isDeviceOpsOpen;
    private DeviceModel? _deviceOpsTarget;
    private string _renameInput = string.Empty;
    private string _deviceOpsMessage = string.Empty;
    private bool _deviceOpsBusy;

    private readonly ApiClient _api = new();
    private readonly DeviceLocalStore _localStore;

    public DevicesViewModel(
        AuthService auth,
        SettingsService settings,
        ToastService toast,
        AccountSession session,
        IReadOnlyList<DeviceInfo>? initialDevices,
        Action<RemoteRequest> openRemote,
        HostViewModel? host = null,
        PresenceProbeClient? probeClient = null)
    {
        _auth = auth;
        _settings = settings;
        _toast = toast;
        _host = host;
        _openRemote = openRemote;
        _session = session;
        _localStore = new DeviceLocalStore(settings.DataDirectory);
        _probeClient = probeClient ?? new PresenceProbeClient(ServerEndpoints.Default);

        AllDevices = new ObservableCollection<DeviceModel>();
        OtherDevices = new ObservableCollection<DeviceModel>();

        SetLocalPasswordCommand = new AsyncRelayCommand(SetLocalPasswordAsync, () => CanSetLocalPassword && !IsLocalPasswordBusy);
        OpenConnectDialogCommand = new RelayCommand(() => OpenConnectDialog());
        CloseConnectDialogCommand = new RelayCommand(CloseConnectDialog);
        SubmitConnectCommand = new RelayCommand(SubmitConnect);
        PasteDeviceCodeCommand = new RelayCommand(PasteDeviceCode);
        ToggleConnectPasswordCommand = new RelayCommand(() => ConnectPasswordVisible = !ConnectPasswordVisible);
        SelectDeviceCommand = new RelayCommand(p => { if (p is DeviceModel d) SelectDevice(d); });
        ConnectDeviceCommand = new RelayCommand(p => ConnectDevice(p as DeviceModel ?? SelectedDevice, viewOnly: false));
        ConnectDeviceViewCommand = new RelayCommand(p => ConnectDevice(p as DeviceModel ?? SelectedDevice, viewOnly: true));
        TerminalCommand = new RelayCommand(p => OpenTerminal(p as DeviceModel ?? SelectedDevice));
        FileTransferCommand = new RelayCommand(p => OpenFileDrawer(p as DeviceModel ?? SelectedDevice));
        FileDrawerConnectCommand = new RelayCommand(() =>
        {
            IsFileDrawerOpen = false;
            ConnectDevice(_deviceOpsTarget ?? SelectedDevice, viewOnly: false, openFileTransfer: true);
        });
        VirtualDisplayCommand = new RelayCommand(() =>
            _toast.Show("虚拟屏：需被控端 IddCx 驱动支持；远控会话内「显示屏」面板可检测被控端虚拟屏（待驱动接入）", ToastKind.Info, 3200));
        MonitorOffCommand = new RelayCommand(() =>
            _toast.Show("关闭被控显示器：在远控会话「显示屏」面板中开关（控制信道真实下发，画面保持；设备列表页无会话，不支持远程执行）", ToastKind.Info, 3400));
        CloseTerminalCommand = new RelayCommand(() => IsTerminalOpen = false);
        TerminalStartSessionCommand = new RelayCommand(() =>
        {
            IsTerminalOpen = false;
            ConnectDevice(_terminalDevice ?? SelectedDevice, viewOnly: false);
        });
        CloseFileDrawerCommand = new RelayCommand(() => IsFileDrawerOpen = false);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsRefreshing);
        FilterCommand = new RelayCommand(p =>
        {
            int value = p switch
            {
                int i => i,
                string s when int.TryParse(s, out int parsed) => parsed,
                _ => -1,
            };
            if (value >= 0)
            {
                FilterMode = value;
            }
        });
        OpenAllDevicesCommand = new RelayCommand(() =>
        {
            FilterMode = 0;
            _toast.Show("已显示全部设备", ToastKind.Info, 1600);
        });
        DeviceMoreCommand = new RelayCommand(p => OpenDeviceOps(p as DeviceModel));
        CloseDeviceOpsCommand = new RelayCommand(() => IsDeviceOpsOpen = false);
        ConfirmRenameCommand = new AsyncRelayCommand(ConfirmRenameAsync, () => CanConfirmRename);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync, () => !DeviceOpsBusy);
        RemoveDeviceCommand = new AsyncRelayCommand(RemoveDeviceAsync, () => !DeviceOpsBusy);
        CopyDeviceCodeCommand = new RelayCommand(CopyLocalDeviceCode);

        _settings.Changed += (_, _) => ApplyWallpaperSetting();
        _presenceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(PresenceProbeIntervalMs),
        };
        _presenceTimer.Tick += (_, _) => _ = PollPresenceAsync();
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        }
        catch
        {
        }
        LoadDevices(initialDevices, session);
    }

    private readonly AccountSession _session;

    public ObservableCollection<DeviceModel> AllDevices { get; }
    public ObservableCollection<DeviceModel> OtherDevices { get; }

    public AsyncRelayCommand SetLocalPasswordCommand { get; }
    public RelayCommand OpenConnectDialogCommand { get; }
    public RelayCommand CloseConnectDialogCommand { get; }
    public RelayCommand SubmitConnectCommand { get; }
    public RelayCommand PasteDeviceCodeCommand { get; }
    public RelayCommand ToggleConnectPasswordCommand { get; }
    public RelayCommand SelectDeviceCommand { get; }
    public RelayCommand ConnectDeviceCommand { get; }
    public RelayCommand ConnectDeviceViewCommand { get; }
    public RelayCommand TerminalCommand { get; }
    public RelayCommand FileTransferCommand { get; }
    public RelayCommand FileDrawerConnectCommand { get; }
    public RelayCommand VirtualDisplayCommand { get; }
    public RelayCommand MonitorOffCommand { get; }
    public RelayCommand CloseTerminalCommand { get; }
    public RelayCommand TerminalStartSessionCommand { get; }
    public RelayCommand CloseFileDrawerCommand { get; }
    public RelayCommand CloseDeviceOpsCommand { get; }
    public AsyncRelayCommand ConfirmRenameCommand { get; }
    public AsyncRelayCommand ToggleFavoriteCommand { get; }
    public AsyncRelayCommand RemoveDeviceCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand FilterCommand { get; }
    public RelayCommand OpenAllDevicesCommand { get; }
    public RelayCommand DeviceMoreCommand { get; }
    public RelayCommand CopyDeviceCodeCommand { get; }

    public event EventHandler? SyncCompleted;

    public DeviceModel? LocalDevice
    {
        get => _localDevice;
        private set
        {
            if (SetProperty(ref _localDevice, value))
            {
                OnPropertyChanged(nameof(HasLocalDevice));
                OnPropertyChanged(nameof(LocalDeviceCodeText));
                OnPropertyChanged(nameof(CanSetLocalPassword));
                OnPropertyChanged(nameof(LocalPasswordStatusText));
                SetLocalPasswordCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasLocalDevice => LocalDevice is not null;
    public string LocalDeviceCodeText => LocalDevice is null ? "未注册" : LocalDevice.FormattedCode;
    public bool CanSetLocalPassword => LocalDevice is not null;
    public string LocalPasswordStatusText => _auth.Session?.LocalPasswordSet == true ? "已设置连接密码" : "未设置连接密码";
    public bool LocalPasswordIsSet => _auth.Session?.LocalPasswordSet == true;

    public DeviceModel? SelectedDevice
    {
        get => _selectedDevice;
        private set
        {
            if (ReferenceEquals(_selectedDevice, value))
            {
                return;
            }
            if (_selectedDevice is not null)
            {
                _selectedDevice.IsSelected = false;
            }
            _selectedDevice = value;
            if (_selectedDevice is not null)
            {
                _selectedDevice.IsSelected = true;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedRemote));
            OnPropertyChanged(nameof(IsLocalSelected));
            OnPropertyChanged(nameof(SelectedCanConnect));
            OnPropertyChanged(nameof(SelectedDisplayName));
            RebuildOtherDevices();
        }
    }

    public bool HasSelectedRemote => SelectedDevice is { IsLocal: false };
    public bool IsLocalSelected => SelectedDevice is { IsLocal: true };

    /// <summary>远端设备始终允许发起连接（离线仅作状态提示，不锁死连接按钮）。</summary>
    public bool SelectedCanConnect => SelectedDevice is { IsLocal: false };
    public string SelectedDisplayName => SelectedDevice?.DisplayName ?? "我的设备";

    public int FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                RebuildOtherDevices();
            }
        }
    }

    public int OtherCount => OtherDevices.Count;
    public bool HasOtherDevices => OtherDevices.Count > 0;
    public bool HasAnyRemoteAccountDevice => AllDevices.Any(d => !d.IsLocal);

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // ===== 本机密码 =====
    public string LocalPasswordInput
    {
        get => _localPasswordInput;
        set
        {
            if (SetProperty(ref _localPasswordInput, value))
            {
                LocalPasswordMessage = string.Empty;
                OnPropertyChanged(nameof(IsLocalPasswordEmpty));
            }
        }
    }

    public bool IsLocalPasswordEmpty => string.IsNullOrEmpty(LocalPasswordInput);

    public string LocalPasswordMessage
    {
        get => _localPasswordMessage;
        private set
        {
            if (SetProperty(ref _localPasswordMessage, value))
            {
                OnPropertyChanged(nameof(HasLocalPasswordMessage));
            }
        }
    }

    public bool HasLocalPasswordMessage => !string.IsNullOrEmpty(LocalPasswordMessage);

    public bool IsLocalPasswordBusy
    {
        get => _isLocalPasswordBusy;
        private set
        {
            if (SetProperty(ref _isLocalPasswordBusy, value))
            {
                SetLocalPasswordCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // ===== 跨账号连接弹窗 =====
    public bool IsConnectDialogOpen
    {
        get => _isConnectDialogOpen;
        set => SetProperty(ref _isConnectDialogOpen, value);
    }

    public int ConnectMode
    {
        get => _connectMode;
        set => SetProperty(ref _connectMode, value);
    }

    public string ConnectDeviceCodeDisplay
    {
        get => _connectDeviceCodeDisplay;
        set
        {
            string digits = new((value ?? string.Empty).Where(char.IsDigit).Take(9).ToArray());
            if (digits == _connectDeviceCodeRaw && value == _connectDeviceCodeDisplay)
            {
                return;
            }
            _connectDeviceCodeRaw = digits;
            string formatted = digits.Length <= 3 ? digits : digits.Length <= 6 ? $"{digits[..3]} {digits[3..]}" : $"{digits[..3]} {digits[3..6]} {digits[6..]}";
            SetProperty(ref _connectDeviceCodeDisplay, formatted);
            ConnectCodeError = string.Empty;
            ConnectGeneralError = string.Empty;
        }
    }

    public string ConnectPassword
    {
        get => _connectPassword;
        set
        {
            if (SetProperty(ref _connectPassword, value))
            {
                ConnectPasswordError = string.Empty;
                ConnectGeneralError = string.Empty;
                OnPropertyChanged(nameof(IsConnectPasswordEmpty));
            }
        }
    }

    public bool IsConnectPasswordEmpty => string.IsNullOrEmpty(ConnectPassword);

    public bool ConnectPasswordVisible
    {
        get => _connectPasswordVisible;
        set
        {
            if (SetProperty(ref _connectPasswordVisible, value))
            {
                OnPropertyChanged(nameof(ConnectPasswordHidden));
            }
        }
    }

    public bool ConnectPasswordHidden => !ConnectPasswordVisible;

    public string ConnectCodeError
    {
        get => _connectCodeError;
        private set { if (SetProperty(ref _connectCodeError, value)) { OnPropertyChanged(nameof(HasConnectCodeError)); } }
    }

    public string ConnectPasswordError
    {
        get => _connectPasswordError;
        private set { if (SetProperty(ref _connectPasswordError, value)) { OnPropertyChanged(nameof(HasConnectPasswordError)); } }
    }

    public string ConnectGeneralError
    {
        get => _connectGeneralError;
        private set { if (SetProperty(ref _connectGeneralError, value)) { OnPropertyChanged(nameof(HasConnectGeneralError)); } }
    }

    public bool HasConnectCodeError => !string.IsNullOrEmpty(ConnectCodeError);
    public bool HasConnectPasswordError => !string.IsNullOrEmpty(ConnectPasswordError);
    public bool HasConnectGeneralError => !string.IsNullOrEmpty(ConnectGeneralError);

    // ===== 工具弹层（远程命令行已接信道 4） =====
    public bool IsTerminalOpen
    {
        get => _isTerminalOpen;
        set => SetProperty(ref _isTerminalOpen, value);
    }

    public bool IsFileDrawerOpen
    {
        get => _isFileDrawerOpen;
        set => SetProperty(ref _isFileDrawerOpen, value);
    }

    public string OverlayDeviceName
    {
        get => _overlayDeviceName;
        private set => SetProperty(ref _overlayDeviceName, value);
    }

    // ===== 设备操作（重命名/收藏/移除：服务端优先，离线降级本地持久化） =====
    public bool IsDeviceOpsOpen
    {
        get => _isDeviceOpsOpen;
        set => SetProperty(ref _isDeviceOpsOpen, value);
    }

    /// <summary>本机持久化的连接历史（设备卡片发起/协助连接时记录）。</summary>
    public IReadOnlyList<LocalHistoryEntry> GetLocalHistory(int max = 100) => _localStore.GetHistory(max);

    /// <summary>设备显示名（优先当前列表中的名称，其次本地持久化名称）。</summary>
    public string ResolveDeviceName(string deviceId)
    {
        string? name = AllDevices.FirstOrDefault(d => d.DeviceId == deviceId)?.DisplayName;
        if (!string.IsNullOrEmpty(name))
        {
            return name;
        }
        string local = _localStore.GetName(deviceId);
        return string.IsNullOrEmpty(local) ? DeviceModel.FormatDeviceCode(deviceId) : local;
    }

    public DeviceModel? DeviceOpsTarget => _deviceOpsTarget;
    public string DeviceOpsName => _deviceOpsTarget?.DisplayName ?? "设备";
    public bool DeviceOpsIsLocalDevice => _deviceOpsTarget is { IsLocal: true };

    public string RenameInput
    {
        get => _renameInput;
        set
        {
            if (SetProperty(ref _renameInput, value))
            {
                _deviceOpsMessage = string.Empty;
                OnPropertyChanged(nameof(DeviceOpsMessage));
                ConfirmRenameCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string DeviceOpsMessage
    {
        get => _deviceOpsMessage;
        private set => SetProperty(ref _deviceOpsMessage, value);
    }

    public bool DeviceOpsBusy
    {
        get => _deviceOpsBusy;
        private set
        {
            if (SetProperty(ref _deviceOpsBusy, value))
            {
                ConfirmRenameCommand.RaiseCanExecuteChanged();
                ToggleFavoriteCommand.RaiseCanExecuteChanged();
                RemoveDeviceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanConfirmRename => !DeviceOpsBusy && !string.IsNullOrWhiteSpace(RenameInput) && RenameInput.Trim().Length <= 32;

    private void OpenDeviceOps(DeviceModel? device)
    {
        if (device is null)
        {
            _toast.Show("请先选择一台设备", ToastKind.Info, 2000);
            return;
        }
        _deviceOpsTarget = device;
        RenameInput = device.DisplayName;
        DeviceOpsMessage = string.Empty;
        OnPropertyChanged(nameof(DeviceOpsTarget));
        OnPropertyChanged(nameof(DeviceOpsName));
        OnPropertyChanged(nameof(DeviceOpsIsLocalDevice));
        ConfirmRenameCommand.RaiseCanExecuteChanged();
        IsDeviceOpsOpen = true;
    }

    private async Task ConfirmRenameAsync()
    {
        var device = _deviceOpsTarget;
        if (device is null || !CanConfirmRename)
        {
            return;
        }
        string name = RenameInput.Trim();
        DeviceOpsBusy = true;
        try
        {
            string token = _auth.Session?.Token ?? string.Empty;
            ApiResult result = await _api.RenameDeviceAsync(token, device.DeviceId, name).ConfigureAwait(true);
            if (result.Ok)
            {
                device.DisplayName = name;
                _localStore.SetName(device.DeviceId, name);
                DeviceOpsMessage = "已重命名";
                _toast.Show($"已重命名为「{name}」", ToastKind.Success, 2400);
                IsDeviceOpsOpen = false;
            }
            else if (result.Offline)
            {
                device.DisplayName = name;
                _localStore.SetName(device.DeviceId, name);
                DeviceOpsMessage = "服务端不可达：已保存本地名称，联网后可再次同步到服务端";
                _toast.Show(DeviceOpsMessage, ToastKind.Warning, 4200);
            }
            else
            {
                DeviceOpsMessage = $"重命名失败：{result.Error}";
                _toast.Show(DeviceOpsMessage, ToastKind.Error, 3600);
            }
        }
        catch (Exception ex)
        {
            DeviceOpsMessage = $"重命名失败：{ex.Message}";
        }
        finally
        {
            DeviceOpsBusy = false;
        }
    }

    private async Task ToggleFavoriteAsync()
    {
        var device = _deviceOpsTarget;
        if (device is null)
        {
            return;
        }
        bool target = !_localStore.IsFavorite(device.DeviceId);
        DeviceOpsBusy = true;
        try
        {
            string token = _auth.Session?.Token ?? string.Empty;
            ApiResult result = await _api.SetFavoriteAsync(token, device.DeviceId, target).ConfigureAwait(true);
            if (result.Ok || result.Offline)
            {
                // 服务端成功或离线均落本地（离线时联网后再次操作会重试同步）。
                _localStore.SetFavorite(device.DeviceId, target);
                string text = target ? "已加入收藏" : "已取消收藏";
                if (result.Offline)
                {
                    DeviceOpsMessage = $"{text}（离线模式，仅保存在本机）";
                    _toast.Show(DeviceOpsMessage, ToastKind.Warning, 3600);
                }
                else
                {
                    DeviceOpsMessage = text;
                    _toast.Show(text, ToastKind.Success, 2200);
                }
                RebuildOtherDevices();
            }
            else
            {
                DeviceOpsMessage = $"收藏操作失败：{result.Error}";
                _toast.Show(DeviceOpsMessage, ToastKind.Error, 3600);
            }
        }
        catch (Exception ex)
        {
            DeviceOpsMessage = $"收藏操作失败：{ex.Message}";
        }
        finally
        {
            DeviceOpsBusy = false;
        }
    }

    private async Task RemoveDeviceAsync()
    {
        var device = _deviceOpsTarget;
        if (device is null)
        {
            return;
        }
        if (device.IsLocal)
        {
            DeviceOpsMessage = "本机设备不能被移除；如需重置本机设备请退出登录后重新注册";
            return;
        }
        MessageBoxResult confirm = MessageBox.Show(
            Application.Current?.MainWindow,
            $"确定移除设备「{device.DisplayName}」（{device.FormattedCode}）吗？\n\n移除后该设备将从账号设备列表中删除，此操作不可撤销。",
            "移除设备",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }
        DeviceOpsBusy = true;
        try
        {
            string token = _auth.Session?.Token ?? string.Empty;
            ApiResult result = await _api.RemoveDeviceAsync(token, device.DeviceId).ConfigureAwait(true);
            if (result.Ok)
            {
                _localStore.SetHidden(device.DeviceId, false);
                _toast.Show($"已移除设备「{device.DisplayName}」", ToastKind.Success, 3000);
                IsDeviceOpsOpen = false;
                await RefreshAsync().ConfigureAwait(true);
            }
            else if (result.Offline)
            {
                // 离线降级：立即从列表移除并记录本地隐藏；下次联网刷新时服务端仍存在则恢复显示。
                _localStore.SetHidden(device.DeviceId, true);
                AllDevices.Remove(device);
                if (ReferenceEquals(SelectedDevice, device))
                {
                    SelectedDevice = AllDevices.FirstOrDefault(d => !d.IsLocal) ?? LocalDevice;
                }
                RebuildOtherDevices();
                OnPropertyChanged(nameof(HasAnyRemoteAccountDevice));
                IsDeviceOpsOpen = false;
                _toast.Show("服务端不可达：已在本机隐藏该设备，联网刷新后如服务端仍存在会恢复显示", ToastKind.Warning, 4600);
            }
            else
            {
                DeviceOpsMessage = $"移除失败：{result.Error}";
                _toast.Show(DeviceOpsMessage, ToastKind.Error, 3600);
            }
        }
        catch (Exception ex)
        {
            DeviceOpsMessage = $"移除失败：{ex.Message}";
        }
        finally
        {
            DeviceOpsBusy = false;
        }
    }

    /// <summary>记录连接历史：本地持久化 + 服务端尽力上报（离线静默降级）。</summary>
    private void RecordHistory(string deviceId, string action)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            _localStore.AppendHistory(deviceId, action, ts);
        }
        catch
        {
        }
        string token = _auth.Session?.Token ?? string.Empty;
        if (!string.IsNullOrEmpty(token))
        {
            // 服务端 action ∈ connect|disconnect|fail；本地细分动作上报时归一化为 connect。
            string serverAction = action switch
            {
                "connect" or "assist-connect" or "file-transfer" => "connect",
                _ => "connect",
            };
            _ = _api.AddHistoryAsync(token, deviceId, serverAction, ts);
        }
    }

    /// <summary>联网时拉取服务端收藏列表合并本地（服务端成功后覆盖本机同 ID 状态）。</summary>
    private async Task SyncFavoritesFromServerAsync()
    {
        string token = _auth.Session?.Token ?? string.Empty;
        if (string.IsNullOrEmpty(token))
        {
            return;
        }
        try
        {
            FavoritesResult favorites = await _api.GetFavoritesAsync(token).ConfigureAwait(true);
            if (favorites.Ok)
            {
                var serverIds = new HashSet<string>(favorites.DeviceIds, StringComparer.Ordinal);
                foreach (var device in AllDevices.Where(d => !d.IsLocal))
                {
                    bool local = _localStore.IsFavorite(device.DeviceId);
                    bool server = serverIds.Contains(device.DeviceId);
                    if (server != local)
                    {
                        _localStore.SetFavorite(device.DeviceId, server);
                    }
                }
                RebuildOtherDevices();
            }
        }
        catch
        {
        }
    }

    public void OpenConnectDialog()
    {
        ConnectMode = 0;
        ConnectDeviceCodeDisplay = string.Empty;
        ConnectPassword = string.Empty;
        ConnectCodeError = string.Empty;
        ConnectPasswordError = string.Empty;
        ConnectGeneralError = string.Empty;
        ConnectPasswordVisible = false;
        IsConnectDialogOpen = true;
    }

    public void MarkDevicePresence(string deviceId, DevicePresence presence)
    {
        var device = AllDevices.FirstOrDefault(d => d.DeviceId == deviceId && !d.IsLocal);
        if (device is null)
        {
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_presenceGate)
        {
            PresenceStabilizer track = GetTrackLocked(deviceId);
            if (presence == DevicePresence.Online)
            {
                track.ConfirmOnline(now);
            }
            else if (presence == DevicePresence.Offline)
            {
                // 仅服务端明确“目标设备不在线”或探测连续失败时调用；保留探测自动恢复能力。
                track.ConfirmOffline(now);
            }
        }
        if (presence is DevicePresence.Online or DevicePresence.Offline)
        {
            device.Presence = presence;
            _observedPresence[deviceId] = presence;
        }
        if (ReferenceEquals(device, SelectedDevice))
        {
            OnPropertyChanged(nameof(SelectedCanConnect));
        }
    }

    public void SelectDevice(DeviceModel device)
    {
        if (ReferenceEquals(device, SelectedDevice))
        {
            return;
        }
        SelectedDevice = device;
        if (!device.IsLocal)
        {
            OverlayDeviceName = device.DisplayName;
        }
    }

    private void ConnectDevice(DeviceModel? device, bool viewOnly, bool openFileTransfer = false)
    {
        if (device is null)
        {
            OpenConnectDialog();
            return;
        }
        if (device.IsLocal)
        {
            _toast.Show("本机设备不能远程连接自己；可把本机设备码与密码告诉对方发起协助", ToastKind.Info);
            return;
        }
        RecordHistory(device.DeviceId, "connect");
        _openRemote(new RemoteRequest
        {
            Device = device,
            IsViewOnly = viewOnly,
            IsAssist = false,
            OpenFileTransferOnConnect = openFileTransfer,
            ReportDevicePresence = (id, presence) => MarkDevicePresence(id, presence),
        });
    }

    private void OpenTerminal(DeviceModel? device)
    {
        if (device is not null && !device.IsLocal)
        {
            OverlayDeviceName = device.DisplayName;
            _terminalDevice = device;
        }
        IsTerminalOpen = true;
    }

    private void OpenFileDrawer(DeviceModel? device)
    {
        if (device is null || device.IsLocal)
        {
            _toast.Show("文件传输面向远端设备：请先在设备卡片上选择要传输的设备", ToastKind.Info, 2800);
            return;
        }
        _deviceOpsTarget = device;
        OverlayDeviceName = device.DisplayName;
        IsFileDrawerOpen = true;
        if (!_settings.Current.FileTransferEnabled)
        {
            _toast.Show("已在设置中关闭文件传输；连接建立后可在设置页重新开启", ToastKind.Warning, 3200);
        }
    }

    private void CloseConnectDialog() => IsConnectDialogOpen = false;

    private void CopyLocalDeviceCode()
    {
        if (LocalDevice is null)
        {
            _toast.Show("本机设备尚未注册，无法复制设备码", ToastKind.Warning);
            return;
        }
        try
        {
            Clipboard.SetText(LocalDevice.DeviceId);
            _toast.Show($"已复制本机设备码 {LocalDevice.FormattedCode}", ToastKind.Success, 1800);
        }
        catch (Exception ex)
        {
            _toast.Show($"复制失败：{ex.Message}", ToastKind.Warning);
        }
    }

    private void PasteDeviceCode()
    {
        try
        {
            string text = Clipboard.GetText();
            ConnectDeviceCodeDisplay = text;
        }
        catch (Exception ex)
        {
            _toast.Show($"读取剪贴板失败：{ex.Message}", ToastKind.Warning);
        }
    }

    private void SubmitConnect()
    {
        ConnectCodeError = string.Empty;
        ConnectPasswordError = string.Empty;
        ConnectGeneralError = string.Empty;

        bool valid = true;
        if (_connectDeviceCodeRaw.Length != 9)
        {
            ConnectCodeError = "请输入完整的 9 位设备码";
            valid = false;
        }
        if (string.IsNullOrEmpty(ConnectPassword))
        {
            ConnectPasswordError = "请输入连接密码";
            valid = false;
        }
        else if (ConnectPassword.Length < 6 || ConnectPassword.Length > 128)
        {
            ConnectPasswordError = "连接密码需为 6-128 位";
            valid = false;
        }
        if (!valid)
        {
            return;
        }

        string targetId = _connectDeviceCodeRaw;
        var target = new DeviceModel
        {
            DeviceId = targetId,
            IsLocal = false,
            DisplayName = $"协助设备 {targetId[^4..]}",
            SpecText = "跨账号协助 · 确认前不展示设备信息",
            SecondaryText = $"设备码 {DeviceModel.FormatDeviceCode(targetId)}",
            Presence = DevicePresence.Unknown,
            WallpaperKey = "company",
        };
        target.ApplyWallpaper(false);

        bool viewOnly = ConnectMode == 1;
        string password = ConnectPassword;
        IsConnectDialogOpen = false;
        RecordHistory(targetId, "assist-connect");
        _openRemote(new RemoteRequest
        {
            Device = target,
            ConnectionPassword = password,
            IsViewOnly = viewOnly,
            IsAssist = true,
        });
    }

    private async Task SetLocalPasswordAsync()
    {
        LocalPasswordMessage = string.Empty;
        if (LocalPasswordInput.Length < 6 || LocalPasswordInput.Length > 128)
        {
            LocalPasswordMessage = "连接密码需为 6-128 位";
            _toast.Show(LocalPasswordMessage, ToastKind.Warning);
            return;
        }
        IsLocalPasswordBusy = true;
        try
        {
            DevicePasswordResult result = _host is { IsProvisioned: true }
                ? await _host.SetConnectionPasswordAsync(LocalPasswordInput).ConfigureAwait(true)
                : await _auth.SetLocalDevicePasswordAsync(LocalPasswordInput).ConfigureAwait(true);
            if (result.Ok)
            {
                string verb = result.Updated ? "已更新" : "已设置";
                LocalPasswordMessage = $"{verb}本机连接密码，可用于跨账号协助";
                LocalPasswordInput = string.Empty;
                _toast.Show($"{verb}本机连接密码，旧票据已失效", ToastKind.Success);
                OnPropertyChanged(nameof(LocalPasswordIsSet));
                OnPropertyChanged(nameof(LocalPasswordStatusText));
                if (_host is not null)
                {
                    OnPropertyChanged(nameof(LocalDeviceCodeText));
                }
            }
            else
            {
                string suffix = result.HttpStatus == 429 && result.RetryAfterSeconds is int sec ? $"（请 {sec} 秒后重试）" : string.Empty;
                LocalPasswordMessage = $"设置失败：{result.Error}{suffix}";
                _toast.Show(LocalPasswordMessage, ToastKind.Error);
            }
        }
        catch (Exception ex)
        {
            LocalPasswordMessage = $"设置失败：{ex.Message}";
            _toast.Show(LocalPasswordMessage, ToastKind.Error);
        }
        finally
        {
            IsLocalPasswordBusy = false;
        }
    }

    public async Task RefreshAsync()
    {
        if (IsRefreshing)
        {
            return;
        }
        IsRefreshing = true;
        try
        {
            var devices = await _auth.RefreshDevicesAsync().ConfigureAwait(true);
            LoadDevices(devices, _auth.Session ?? _session);
            SyncCompleted?.Invoke(this, EventArgs.Empty);
            RequestImmediateProbe(force: true);
            _toast.Show("设备列表已刷新", ToastKind.Success, 1800);
            _ = SyncFavoritesFromServerAsync();
        }
        catch (Exception ex)
        {
            _toast.Show($"刷新设备列表失败：{ex.Message}", ToastKind.Error);
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    private void LoadDevices(IReadOnlyList<DeviceInfo>? infos, AccountSession session)
    {
        string? previousSelectedId = SelectedDevice?.DeviceId;
        var previousPresence = new Dictionary<string, DevicePresence>(StringComparer.Ordinal);
        foreach (var d in AllDevices)
        {
            if (!d.IsLocal)
            {
                previousPresence[d.DeviceId] = d.Presence;
            }
        }
        foreach (var d in AllDevices)
        {
            d.PropertyChanged -= OnDevicePropertyChanged;
        }
        AllDevices.Clear();

        // 本机设备
        if (!string.IsNullOrEmpty(session.DeviceId))
        {
            LocalDevice = CreateLocalDevice(session.DeviceId);
            AllDevices.Add(LocalDevice);
        }
        else
        {
            LocalDevice = null;
        }

        // 同账号其他设备
        if (infos is not null)
        {
            foreach (var info in infos
                         .Where(i => i.DeviceId != session.DeviceId)
                         .OrderBy(i => i.Created))
            {
                var device = CreateRemoteDevice(info);
                if (previousPresence.TryGetValue(device.DeviceId, out DevicePresence presence))
                {
                    device.Presence = presence;
                }
                // 服务端存储的设备名（POST /api/device/{id}/rename 后 GET /api/device 返回 name 字段）；
                // 服务端未返回时回退本地保存的名称（离线降级写入）。
                string serverName = info.Name;
                string localName = _localStore.GetName(device.DeviceId);
                if (!string.IsNullOrWhiteSpace(serverName))
                {
                    device.DisplayName = serverName;
                    _localStore.SetName(device.DeviceId, serverName);
                }
                else if (!string.IsNullOrWhiteSpace(localName))
                {
                    device.DisplayName = localName;
                }
                // 服务端列表已确认存在的设备清除本地隐藏标记（离线移除降级在联网后自动恢复）。
                _localStore.SetHidden(device.DeviceId, false);
                AllDevices.Add(device);
            }
        }
        // 清理已移除设备的探测状态，避免长期累积。
        lock (_presenceGate)
        {
            var keep = new HashSet<string>(AllDevices.Where(d => !d.IsLocal).Select(d => d.DeviceId), StringComparer.Ordinal);
            foreach (string id in _presenceTracks.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                _presenceTracks.Remove(id);
            }
        }
        MarkStaleOnlineAsUnknown();
        RestartPresenceTimerIfActive();

        foreach (var d in AllDevices)
        {
            d.PropertyChanged += OnDevicePropertyChanged;
            d.ApplyWallpaper(_settings.Current.ShowDesktopWallpaperOnCards);
        }

        // 恢复或选择默认项
        DeviceModel? target = null;
        if (previousSelectedId is not null)
        {
            target = AllDevices.FirstOrDefault(d => d.DeviceId == previousSelectedId);
        }
        target ??= AllDevices.FirstOrDefault(d => !d.IsLocal) ?? LocalDevice ?? AllDevices.FirstOrDefault();
        SelectedDevice = null;
        SelectedDevice = target;
        if (SelectedDevice is not null)
        {
            SelectedDevice.IsSelected = true;
        }

        OnPropertyChanged(nameof(HasAnyRemoteAccountDevice));
        OnPropertyChanged(nameof(OtherCount));
        OnPropertyChanged(nameof(HasOtherDevices));
        OnPropertyChanged(nameof(LocalPasswordStatusText));
        OnPropertyChanged(nameof(LocalPasswordIsSet));
        OnPropertyChanged(nameof(HasLocalDevice));
        OnPropertyChanged(nameof(LocalDeviceCodeText));
        OnPropertyChanged(nameof(CanSetLocalPassword));
        OnPropertyChanged(nameof(SelectedDisplayName));
        RebuildOtherDevices();
        SetLocalPasswordCommand.RaiseCanExecuteChanged();
    }

    private DeviceModel CreateLocalDevice(string deviceId)
    {
        string os = Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10";
        var screen = NativeScreen.PrimaryScreenSize;
        string spec = screen is { } s ? $"{os} · {s.Width} × {s.Height}" : os;
        var device = new DeviceModel
        {
            DeviceId = deviceId,
            IsLocal = true,
            DisplayName = "本机设备",
            SpecText = spec,
            SecondaryText = $"设备码 {DeviceModel.FormatDeviceCode(deviceId)}",
            WallpaperKey = "home",
            Presence = DevicePresence.Online,
        };
        return device;
    }

    private DeviceModel CreateRemoteDevice(DeviceInfo info)
    {
        string id = info.DeviceId;
        string suffix = id.Length >= 4 ? id[^4..] : id;
        var created = info.Created > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(info.Created).ToLocalTime() : (DateTimeOffset?)null;
        var device = new DeviceModel
        {
            DeviceId = id,
            IsLocal = false,
            DisplayName = $"设备 {suffix}",
            SpecText = $"设备码 {DeviceModel.FormatDeviceCode(id)}",
            SecondaryText = created is { } c ? $"添加于 {c:yyyy-MM-dd}" : "同账号设备",
            CreatedAt = created ?? DateTimeOffset.MinValue,
            Presence = DevicePresence.Unknown,
        };
        return device;
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceModel.Presence) && sender is DeviceModel)
        {
            RebuildOtherDevices();
        }
    }

    private void RebuildOtherDevices()
    {
        OtherDevices.Clear();
        foreach (var d in AllDevices)
        {
            if (d.IsLocal || ReferenceEquals(d, SelectedDevice))
            {
                continue;
            }
            bool match = FilterMode switch
            {
                1 => d.IsOnline,
                2 => d.IsOffline,
                3 => _localStore.IsFavorite(d.DeviceId),
                _ => true,
            };
            if (match)
            {
                OtherDevices.Add(d);
            }
        }
        OnPropertyChanged(nameof(OtherCount));
        OnPropertyChanged(nameof(HasOtherDevices));
        OnPropertyChanged(nameof(HasAnyRemoteAccountDevice));
    }

    private void ApplyWallpaperSetting()
    {
        bool enabled = _settings.Current.ShowDesktopWallpaperOnCards;
        foreach (var d in AllDevices)
        {
            d.ApplyWallpaper(enabled);
        }
    }

    // ===== 在线状态探测与自动刷新 =====

    /// <summary>设备页是否在前台（由 ShellViewModel 切换页面时维护）。</summary>
    public void SetPageActive(bool active)
    {
        if (_pageActive == active)
        {
            return;
        }
        _pageActive = active;
        if (active)
        {
            OnPageBecameActive();
        }
        else
        {
            _presenceTimer.Stop();
        }
    }

    /// <summary>主窗口是否可见（最小化到托盘时暂停轮询，恢复可见时立即探测）。</summary>
    public void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible)
        {
            return;
        }
        _windowVisible = visible;
        if (IsPresencePollingActive)
        {
            OnPageBecameActive();
        }
        else
        {
            _presenceTimer.Stop();
        }
    }

    public void OnPageActivated()
    {
        if (!_pageActive)
        {
            _pageActive = true;
        }
        OnPageBecameActive();
    }

    public void NotifyWindowActivated()
    {
        if (IsPresencePollingActive)
        {
            RequestImmediateProbe();
        }
    }

    private bool IsPresencePollingActive => _pageActive && _windowVisible && !_disposed;

    private void OnPageBecameActive()
    {
        MarkStaleOnlineAsUnknown();
        RestartPresenceTimerIfActive();
        RequestImmediateProbe();
    }

    private void RestartPresenceTimerIfActive()
    {
        if (_disposed)
        {
            return;
        }
        if (IsPresencePollingActive && AllDevices.Any(d => !d.IsLocal))
        {
            if (!_presenceTimer.IsEnabled)
            {
                _presenceTimer.Start();
            }
        }
        else
        {
            _presenceTimer.Stop();
        }
    }

    private void MarkStaleOnlineAsUnknown()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_presenceGate)
        {
            foreach (var device in AllDevices)
            {
                if (device.IsLocal || device.Presence != DevicePresence.Online)
                {
                    continue;
                }
                if (_presenceTracks.TryGetValue(device.DeviceId, out PresenceStabilizer? track) &&
                    track.IsStale(now))
                {
                    // 超过 TTL 未再确认：不继续展示陈旧的“在线”，回到未知等待下一轮探测。
                    device.Presence = DevicePresence.Unknown;
                }
            }
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (_disposed || !IsPresencePollingActive)
        {
            return;
        }
        void Trigger()
        {
            if (IsPresencePollingActive)
            {
                RequestImmediateProbe();
            }
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Trigger();
        }
        else
        {
            dispatcher.BeginInvoke(new Action(Trigger));
        }
    }

    private void RequestImmediateProbe(bool force = false)
    {
        if (_disposed || !IsPresencePollingActive)
        {
            return;
        }
        long now = Environment.TickCount64;
        if (!force && now - _lastImmediateProbeTicks < 500)
        {
            return;
        }
        _lastImmediateProbeTicks = now;
        _ = PollPresenceAsync();
    }

    private async Task PollPresenceAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _pollInFlight, 1) != 0)
        {
            return;
        }
        try
        {
            DeviceModel[] targets = AllDevices.Where(d => !d.IsLocal).ToArray();
            if (targets.Length == 0)
            {
                return;
            }
            Task[] tasks = targets.Select(d => ProbeDeviceAsync(d.DeviceId)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(true);
            MarkStaleOnlineAsUnknown();
            RestartPresenceTimerIfActive();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // 探测失败按单设备连续失败计数处理，不影响界面。
        }
        finally
        {
            Interlocked.Exchange(ref _pollInFlight, 0);
        }
    }

    private async Task ProbeDeviceAsync(string deviceId)
    {
        PresenceProbeOutcome outcome = PresenceProbeOutcome.Unknown;
        try
        {
            outcome = await _probeClient.ProbeWithOutcomeAsync(deviceId, PresenceProbeTimeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            outcome = PresenceProbeOutcome.Unknown;
        }
        ApplyProbeResult(deviceId, outcome);
    }

    private void ApplyProbeResult(string deviceId, PresenceProbeOutcome outcome)
    {
        void Apply()
        {
            if (_disposed)
            {
                return;
            }
            DeviceModel? device = AllDevices.FirstOrDefault(d => d.DeviceId == deviceId && !d.IsLocal);
            if (device is null)
            {
                return;
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            lock (_presenceGate)
            {
                PresenceStabilizer track = GetTrackLocked(deviceId);
                PresenceChange change;
                if (outcome == PresenceProbeOutcome.Online)
                {
                    change = track.OnProbe(true, now, device.Presence == DevicePresence.Online);
                }
                else if (outcome == PresenceProbeOutcome.Offline)
                {
                    change = track.OnProbe(false, now, device.Presence == DevicePresence.Online);
                }
                else
                {
                    // 中继/本机网络不可达：无法判定目标离线，绝不累计失败/转离线；
                    // 连续无法判定或超过 TTL 时降级为 Unknown（检测中）。
                    change = track.OnProbeUnknown(
                        now,
                        currentlyOnline: device.Presence == DevicePresence.Online,
                        currentlyKnown: device.Presence != DevicePresence.Unknown);
                }
                switch (change)
                {
                    case PresenceChange.Online:
                        MarkDevicePresenceCore(device, DevicePresence.Online, deviceId);
                        break;
                    case PresenceChange.Offline:
                        MarkDevicePresenceCore(device, DevicePresence.Offline, deviceId);
                        break;
                    case PresenceChange.Unknown:
                        MarkDevicePresenceCore(device, DevicePresence.Unknown, deviceId);
                        break;
                }
            }
            if (ReferenceEquals(device, SelectedDevice))
            {
                OnPropertyChanged(nameof(SelectedCanConnect));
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
    }

    private void MarkDevicePresenceCore(DeviceModel device, DevicePresence presence, string deviceId)
    {
        if (device.Presence != presence)
        {
            device.Presence = presence;
        }
        _observedPresence[deviceId] = presence;
    }

    private PresenceStabilizer GetTrackLocked(string deviceId)
    {
        if (!_presenceTracks.TryGetValue(deviceId, out PresenceStabilizer? track))
        {
            track = new PresenceStabilizer(OfflineFailureThreshold, PresenceOnlineTtl);
            _presenceTracks[deviceId] = track;
        }
        return track;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _presenceTimer.Stop();
        }
        catch
        {
        }
        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        }
        catch
        {
        }
        try
        {
            _probeClient.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }
    }
}
