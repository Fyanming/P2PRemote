using System.Collections.ObjectModel;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.Session.Auth;

namespace P2PRemote.App.ViewModels;

public sealed class ShellViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AuthService _auth;
    private readonly Action _onLogout;
    private readonly AgentControlService _agentService;
    private readonly bool _ownsAgentService;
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
        AgentControlService? agentService = null)
    {
        _auth = auth;
        _onLogout = onLogout;
        Session = session;
        Toast = toast;
        _ownsAgentService = agentService is null;
        _agentService = agentService ?? new AgentControlService(auth, toast, session);

        DevicesPage = new DevicesViewModel(auth, settings, toast, session, initialDevices, onOpenRemote);
        SettingsPage = new SettingsViewModel(auth, settings, toast, _agentService);
        AgentSettingsPage = SettingsPage.AgentSettings;
        AgentSessionsPage = new AgentSessionsViewModel(_agentService, toast);
        AgentAuditPage = new AgentAuditViewModel(_agentService, toast);
        AgentSettingsPage.OpenAuditRequested += ShowAgentAudit;
        AgentSessionsPage.OpenAuditRequested += ShowAgentAudit;
        AgentSessionsPage.OpenSettingsRequested += () => ShowSettings(2);
        _currentPage = DevicesPage;
        _syncText = $"设备列表已同步 · {DateTime.Now:HH:mm}";
        DevicesPage.SyncCompleted += (_, _) => SyncText = $"设备列表已同步 · {DateTime.Now:HH:mm}";

        ShowDevicesCommand = new RelayCommand(ShowDevices);
        ShowSettingsCommand = new RelayCommand(() => ShowSettings(0));
        ShowAgentSessionsCommand = new RelayCommand(ShowAgentSessions);
        ShowAgentAuditCommand = new RelayCommand(ShowAgentAudit);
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
    public AgentSettingsViewModel AgentSettingsPage { get; }
    public AgentSessionsViewModel AgentSessionsPage { get; }
    public AgentAuditViewModel AgentAuditPage { get; }
    public ObservableCollection<string> EmptyAgentList { get; } = new();

    public ObservableCollection<DeviceModel> SidebarDevices => DevicesPage.AllDevices;

    public RelayCommand ShowDevicesCommand { get; }
    public RelayCommand ShowSettingsCommand { get; }
    public RelayCommand ShowAgentSessionsCommand { get; }
    public RelayCommand ShowAgentAuditCommand { get; }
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
                OnPropertyChanged(nameof(IsAgentSessionsPage));
                OnPropertyChanged(nameof(IsAgentAuditPage));
                OnPropertyChanged(nameof(BreadcrumbRoot));
                OnPropertyChanged(nameof(BreadcrumbLeaf));
            }
        }
    }

    public bool IsSettingsPage => CurrentPage is SettingsViewModel;
    public bool IsDevicesPage => CurrentPage is DevicesViewModel;
    public bool IsAgentSessionsPage => CurrentPage is AgentSessionsViewModel;
    public bool IsAgentAuditPage => CurrentPage is AgentAuditViewModel;
    public string BreadcrumbRoot => IsAgentSessionsPage || IsAgentAuditPage ? "Agent 操作" : (IsSettingsPage ? "偏好" : "设备");
    public string BreadcrumbLeaf => IsAgentSessionsPage ? "Agent 会话" : (IsAgentAuditPage ? "审计记录" : (IsSettingsPage ? "设置" : "我的设备"));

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

    public void ShowAgentSessions()
    {
        IsAccountMenuOpen = false;
        AgentSessionsPage.RefreshNow();
        CurrentPage = AgentSessionsPage;
    }

    public void ShowAgentAudit()
    {
        IsAccountMenuOpen = false;
        CurrentPage = AgentAuditPage;
        AgentAuditPage.Refresh();
    }

    public async Task InitializeAgentAsync()
    {
        await _agentService.InitializeIfEnabledAsync().ConfigureAwait(true);
        AgentSettingsPage.RefreshFromState();
        AgentSessionsPage.RefreshNow();
    }

    public async ValueTask DisposeAsync()
    {
        AgentSettingsPage.OpenAuditRequested -= ShowAgentAudit;
        AgentSessionsPage.OpenAuditRequested -= ShowAgentAudit;
        AgentSessionsPage.Dispose();
        AgentAuditPage.Dispose();
        if (_ownsAgentService)
        {
            await _agentService.DisposeAsync().ConfigureAwait(false);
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
