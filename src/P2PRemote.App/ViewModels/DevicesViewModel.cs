using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Session.Auth;

namespace P2PRemote.App.ViewModels;

public sealed class DevicesViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly HostViewModel? _host;
    private readonly Action<RemoteRequest> _openRemote;
    private readonly Dictionary<string, DevicePresence> _observedPresence = new();

    private DeviceModel? _selectedDevice;
    private DeviceModel? _localDevice;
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

    public DevicesViewModel(
        AuthService auth,
        SettingsService settings,
        ToastService toast,
        AccountSession session,
        IReadOnlyList<DeviceInfo>? initialDevices,
        Action<RemoteRequest> openRemote,
        HostViewModel? host = null)
    {
        _auth = auth;
        _settings = settings;
        _toast = toast;
        _host = host;
        _openRemote = openRemote;
        _session = session;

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
        VirtualDisplayCommand = new RelayCommand(() =>
            _toast.Show("虚拟屏：需要被控端虚拟显示驱动（IDD）与控制信道支持，后端尚未接入（TODO）", ToastKind.Info, 3200));
        MonitorOffCommand = new RelayCommand(() =>
            _toast.Show("关闭被控显示器：需被控端保持采集链路，后端尚未接入（TODO），不会中断当前画面", ToastKind.Info, 3400));
        CloseTerminalCommand = new RelayCommand(() => IsTerminalOpen = false);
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
        DeviceMoreCommand = new RelayCommand(p =>
        {
            string name = (p as DeviceModel)?.DisplayName ?? "设备";
            _toast.Show($"{name}：重命名 / 移除设备需服务端接口支持（TODO）", ToastKind.Info, 2600);
        });
        CopyDeviceCodeCommand = new RelayCommand(CopyLocalDeviceCode);

        _settings.Changed += (_, _) => ApplyWallpaperSetting();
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
    public RelayCommand VirtualDisplayCommand { get; }
    public RelayCommand MonitorOffCommand { get; }
    public RelayCommand CloseTerminalCommand { get; }
    public RelayCommand CloseFileDrawerCommand { get; }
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
    public bool SelectedCanConnect => SelectedDevice is { IsLocal: false, IsOffline: false };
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

    // ===== 占位弹层（TODO） =====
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

    public void MarkDevicePresence(string deviceId, bool online)
    {
        var device = AllDevices.FirstOrDefault(d => d.DeviceId == deviceId && !d.IsLocal);
        if (device is null)
        {
            return;
        }
        device.Presence = online ? DevicePresence.Online : DevicePresence.Offline;
        _observedPresence[deviceId] = device.Presence;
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

    private void ConnectDevice(DeviceModel? device, bool viewOnly)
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
        if (device.IsOffline)
        {
            _toast.Show("该设备当前离线，暂时无法发起远控", ToastKind.Warning);
            return;
        }
        _openRemote(new RemoteRequest
        {
            Device = device,
            IsViewOnly = viewOnly,
            IsAssist = false,
            ReportDevicePresence = (id, online) => MarkDevicePresence(id, online),
        });
    }

    private void OpenTerminal(DeviceModel? device)
    {
        if (device is not null && !device.IsLocal)
        {
            OverlayDeviceName = device.DisplayName;
        }
        IsTerminalOpen = true;
    }

    private void OpenFileDrawer(DeviceModel? device)
    {
        if (device is not null && !device.IsLocal)
        {
            OverlayDeviceName = device.DisplayName;
        }
        IsFileDrawerOpen = true;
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
            _toast.Show("设备列表已刷新", ToastKind.Success, 1800);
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
        _observedPresence.Clear();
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
                AllDevices.Add(device);
            }
        }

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
}
