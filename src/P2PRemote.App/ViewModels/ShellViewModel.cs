using System.Collections.ObjectModel;
using System.ComponentModel;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Session.Auth;

namespace P2PRemote.App.ViewModels;

public sealed class ShellViewModel : ObservableObject, IDisposable
{
    private readonly AuthService _auth;
    private readonly Action _onLogout;
    private readonly Action? _onExit;
    private object _currentPage;
    private bool _isAccountMenuOpen;
    private string _syncText;
    private bool _isDeviceGroupExpanded = true;

    public ShellViewModel(
        AuthService auth,
        SettingsService settings,
        ToastService toast,
        AccountSession session,
        IReadOnlyList<DeviceInfo>? initialDevices,
        Action onLogout,
        Action<RemoteRequest> onOpenRemote,
        Action<int>? onOpenSettingsTab,
        HostViewModel? host = null,
        Action? onExit = null,
        UpdateCoordinator? updateCoordinator = null)
    {
        _auth = auth;
        _onLogout = onLogout;
        _onExit = onExit;
        Session = session;
        Toast = toast;
        HostPage = host;

        DevicesPage = new DevicesViewModel(auth, settings, toast, session, initialDevices, onOpenRemote, host);
        SettingsPage = new SettingsViewModel(auth, settings, toast, autostart: host?.AutostartService, updateCoordinator: updateCoordinator, host: host);
        _currentPage = DevicesPage;
        DevicesPage.SetPageActive(true);
        _syncText = $"设备列表已同步 · {DateTime.Now:HH:mm}";
        DevicesPage.SyncCompleted += (_, _) => SyncText = $"设备列表已同步 · {DateTime.Now:HH:mm}";
        if (host is not null)
        {
            host.PropertyChanged += OnHostPropertyChanged;
        }

        ShowDevicesCommand = new RelayCommand(ShowDevices);
        ShowHostCommand = new RelayCommand(ShowHost);
        ShowSettingsCommand = new RelayCommand(() => ShowSettings(0));
        ExitAppCommand = new RelayCommand(() => _onExit?.Invoke());
        StartAssistCommand = new RelayCommand(() =>
        {
            ShowDevices();
            DevicesPage.OpenConnectDialog();
        });
        FavoritesCommand = new RelayCommand(() => toast.Show("收藏设备需服务端支持（TODO）", ToastKind.Info));
        HistoryCommand = new RelayCommand(() => toast.Show("连接记录需服务端/本地日志支持（TODO）", ToastKind.Info));
        RefreshCommand = new AsyncRelayCommand(async () =>
        {
            ShowDevices();
            await DevicesPage.RefreshAsync().ConfigureAwait(true);
        });
        ToggleAccountMenuCommand = new RelayCommand(() => IsAccountMenuOpen = !IsAccountMenuOpen);
        CloseAccountMenuCommand = new RelayCommand(() => IsAccountMenuOpen = false);
        NotificationsCommand = new RelayCommand(() => toast.Show("通知中心尚未接入（TODO）", ToastKind.Info));
        LogoutCommand = new RelayCommand(() =>
        {
            IsAccountMenuOpen = false;
            _onLogout();
        });
        OpenAccountSecurityCommand = new RelayCommand(() =>
        {
            IsAccountMenuOpen = false;
            ShowSettings(1);
        });
        OpenAccountDevicesCommand = new RelayCommand(() =>
        {
            IsAccountMenuOpen = false;
            ShowDevices();
        });
        OpenAccountSettingsCommand = new RelayCommand(() =>
        {
            IsAccountMenuOpen = false;
            ShowSettings(0);
        });
        SelectSidebarDeviceCommand = new RelayCommand(p =>
        {
            if (p is DeviceModel device)
            {
                ShowDevices();
                DevicesPage.SelectDevice(device);
            }
        });
        AllDevicesCommand = new RelayCommand(() =>
        {
            ShowDevices();
            DevicesPage.OpenAllDevicesCommand.Execute(null);
        });
        ToggleDeviceGroupCommand = new RelayCommand(() => IsDeviceGroupExpanded = !IsDeviceGroupExpanded);
    }

    public AccountSession Session { get; }
    public ToastService Toast { get; }
    public DevicesViewModel DevicesPage { get; }
    public SettingsViewModel SettingsPage { get; }
    public HostViewModel? HostPage { get; }

    public ObservableCollection<DeviceModel> SidebarDevices => DevicesPage.AllDevices;

    public RelayCommand ShowDevicesCommand { get; }
    public RelayCommand ShowHostCommand { get; }
    public RelayCommand ShowSettingsCommand { get; }
    public RelayCommand ExitAppCommand { get; }
    public RelayCommand StartAssistCommand { get; }
    public RelayCommand FavoritesCommand { get; }
    public RelayCommand HistoryCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand ToggleAccountMenuCommand { get; }
    public RelayCommand CloseAccountMenuCommand { get; }
    public RelayCommand NotificationsCommand { get; }
    public RelayCommand LogoutCommand { get; }
    public RelayCommand OpenAccountSecurityCommand { get; }
    public RelayCommand OpenAccountDevicesCommand { get; }
    public RelayCommand OpenAccountSettingsCommand { get; }
    public RelayCommand SelectSidebarDeviceCommand { get; }
    public RelayCommand AllDevicesCommand { get; }
    public RelayCommand ToggleDeviceGroupCommand { get; }

    public bool IsDeviceGroupExpanded
    {
        get => _isDeviceGroupExpanded;
        private set
        {
            if (SetProperty(ref _isDeviceGroupExpanded, value))
            {
                OnPropertyChanged(nameof(DeviceGroupChevronAngle));
            }
        }
    }

    public double DeviceGroupChevronAngle => IsDeviceGroupExpanded ? 0 : -90;

    public object CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (SetProperty(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(IsSettingsPage));
                OnPropertyChanged(nameof(IsDevicesPage));
                OnPropertyChanged(nameof(IsHostPage));
                OnPropertyChanged(nameof(BreadcrumbRoot));
                OnPropertyChanged(nameof(BreadcrumbLeaf));
                DevicesPage.SetPageActive(ReferenceEquals(_currentPage, DevicesPage));
            }
        }
    }

    /// <summary>主窗口激活时触发设备在线状态立即刷新。</summary>
    public void NotifyWindowActivated()
    {
        if (ReferenceEquals(CurrentPage, DevicesPage))
        {
            DevicesPage.NotifyWindowActivated();
        }
        else if (ReferenceEquals(CurrentPage, SettingsPage))
        {
            SettingsPage.NotifyActivated();
        }
    }

    /// <summary>主窗口可见性变化（最小化到托盘时暂停轮询，恢复时立即刷新）。</summary>
    public void NotifyWindowVisibility(bool visible)
    {
        DevicesPage.SetWindowVisible(visible);
    }

    public void Dispose()
    {
        if (HostPage is not null)
        {
            HostPage.PropertyChanged -= OnHostPropertyChanged;
        }
        DevicesPage.Dispose();
        SettingsPage.Dispose();
    }

    public bool IsSettingsPage => CurrentPage is SettingsViewModel;
    public bool IsDevicesPage => CurrentPage is DevicesViewModel;
    public bool IsHostPage => HostPage is not null && ReferenceEquals(CurrentPage, HostPage);
    public string BreadcrumbRoot => IsSettingsPage ? "偏好" : IsHostPage ? "本机" : "设备";
    public string BreadcrumbLeaf => IsSettingsPage ? "设置" : IsHostPage ? "被控端" : "我的设备";
    public string HostStatusText => HostPage?.StatusText ?? "未启用";
    public bool HostSessionActive => HostPage?.IsSessionActive == true;

    public bool IsAccountMenuOpen
    {
        get => _isAccountMenuOpen;
        set => SetProperty(ref _isAccountMenuOpen, value);
    }

    public string SyncText
    {
        get => _syncText;
        private set => SetProperty(ref _syncText, value);
    }

    public string AccountName => Session.Username;
    public string AccountInitial
    {
        get
        {
            string name = Session.Username;
            return string.IsNullOrEmpty(name) ? "P" : name[..1].ToUpperInvariant();
        }
    }

    public string AccountMask => MaskAccount(Session.Username);
    public string AccountDevicesText => $"{AllDevicesCount} 台设备";
    public string AccountMaskLine => $"{AccountMask} · {AccountDevicesText}";
    public int AllDevicesCount => DevicesPage.AllDevices.Count;
    public string DeviceCountText => DevicesPage.AllDevices.Count.ToString();
    public string LocalDeviceCodeText => DevicesPage.LocalDeviceCodeText;

    public void OpenConnectDialog()
    {
        ShowDevices();
        DevicesPage.OpenConnectDialog();
    }

    public void ShowDevices()
    {
        if (CurrentPage is not DevicesViewModel)
        {
            CurrentPage = DevicesPage;
            IsAccountMenuOpen = false;
            OnPropertyChanged(nameof(AllDevicesCount));
            OnPropertyChanged(nameof(AccountDevicesText));
            OnPropertyChanged(nameof(DeviceCountText));
            DevicesPage.OnPageActivated();
        }
        else
        {
            // 切回设备页时主动刷新在线状态（即使页签未变化）。
            DevicesPage.OnPageActivated();
        }
    }

    public void ShowHost()
    {
        if (HostPage is null)
        {
            return;
        }
        if (!ReferenceEquals(CurrentPage, HostPage))
        {
            CurrentPage = HostPage;
            IsAccountMenuOpen = false;
        }
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HostViewModel.StatusText) or nameof(HostViewModel.IsSessionActive) or nameof(HostViewModel.StatusBrush))
        {
            OnPropertyChanged(nameof(HostStatusText));
            OnPropertyChanged(nameof(HostSessionActive));
        }
    }

    public void ShowSettings(int tabIndex)
    {
        SettingsPage.SelectTab(tabIndex);
        if (CurrentPage is not SettingsViewModel)
        {
            CurrentPage = SettingsPage;
            IsAccountMenuOpen = false;
        }
    }

    private static string MaskAccount(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "-";
        }
        if (name.Length <= 4)
        {
            return name.Length <= 2 ? name + "**" : name[..1] + "***" + name[^1..];
        }
        return name[..2] + "****" + name[^2..];
    }
}
