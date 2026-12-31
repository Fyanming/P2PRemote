using System.Collections.ObjectModel;
using System.ComponentModel;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.Views;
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
        FavoritesCommand = new RelayCommand(() =>
        {
            ShowDevices();
            int next = DevicesPage.FilterMode == 3 ? 0 : 3;
            DevicesPage.FilterMode = next;
            toast.Show(next == 3 ? "已筛选收藏设备（再次点击恢复全部）" : "已显示全部设备", ToastKind.Info, 2200);
        });
        HistoryCommand = new RelayCommand(ShowHistory);
        RefreshCommand = new AsyncRelayCommand(async () =>
        {
            ShowDevices();
            await DevicesPage.RefreshAsync().ConfigureAwait(true);
        });
        ToggleAccountMenuCommand = new RelayCommand(() => IsAccountMenuOpen = !IsAccountMenuOpen);
        CloseAccountMenuCommand = new RelayCommand(() => IsAccountMenuOpen = false);
        NotificationsCommand = new AsyncRelayCommand(ShowNotificationsAsync);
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
    public AsyncRelayCommand NotificationsCommand { get; }
    public RelayCommand ToggleAccountMenuCommand { get; }
    public RelayCommand CloseAccountMenuCommand { get; }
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

    // ===== 历史 / 通知（服务端优先，离线降级本地） =====

    private static string FormatHistoryTime(long unixMs)
    {
        if (unixMs <= 0)
        {
            return string.Empty;
        }
        var t = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime();
        return t.Date == DateTimeOffset.Now.Date ? t.ToString("HH:mm") : t.ToString("MM-dd HH:mm");
    }

    private static string HistoryActionText(string action) => action switch
    {
        "connect" => "发起远控",
        "assist-connect" => "设备码协助",
        "file-transfer" => "文件传输",
        _ => action,
    };

    private void ShowHistory()
    {
        ShowDevices();
        var localEntries = DevicesPage.GetLocalHistory(100)
            .Select(h => new ListDialogRow
            {
                Title = DevicesPage.ResolveDeviceName(h.DeviceId),
                Detail = $"{HistoryActionText(h.Action)} · {DeviceModel.FormatDeviceCode(h.DeviceId)}",
                TimeText = FormatHistoryTime(h.TimestampUnixMs),
            })
            .ToList();
        var vm = new ListDialogViewModel("连接记录")
        {
            SourceText = localEntries.Count > 0 ? "本机" : string.Empty,
            FooterText = "连接历史保存在本机 %LocalAppData%\\P2PRemote\\devices.json；服务端不可达时以本地记录为准。",
        };
        foreach (var row in localEntries)
        {
            vm.Rows.Add(row);
        }
        if (localEntries.Count == 0)
        {
            vm.FooterText = "暂无连接记录：发起远控或设备码协助后此处会显示最近 100 条记录。";
        }
        var window = new ListDialogWindow(vm);
        window.Show();
        _ = MergeServerHistoryAsync(vm);
    }

    private async Task MergeServerHistoryAsync(ListDialogViewModel vm)
    {
        string token = Session.Token;
        if (string.IsNullOrEmpty(token))
        {
            return;
        }
        try
        {
            var api = new ApiClient();
            var result = await api.GetHistoryAsync(token).ConfigureAwait(true);
            if (!result.Ok || result.Items.Count == 0)
            {
                return;
            }
            var seen = new HashSet<string>(
                vm.Rows.Select(r => r.Title + "|" + r.TimeText),
                StringComparer.Ordinal);
            foreach (var item in result.Items)
            {
                string title = DevicesPage.ResolveDeviceName(item.DeviceId);
                string time = FormatHistoryTime(item.TimestampUnixMs);
                if (seen.Add(title + "|" + time))
                {
                    vm.Rows.Add(new ListDialogRow
                    {
                        Title = title,
                        Detail = $"{HistoryActionText(item.Action)} · {DeviceModel.FormatDeviceCode(item.DeviceId)}",
                        TimeText = time,
                    });
                }
            }
            vm.SourceText = "服务端 + 本机";
        }
        catch
        {
            // 服务端历史合并失败时保留本地记录展示。
        }
    }

    private async Task ShowNotificationsAsync()
    {
        string token = Session.Token;
        var vm = new ListDialogViewModel("通知中心")
        {
            FooterText = "通知来自服务端 GET /api/notifications；点击「全部已读」上报已读状态。",
        };
        var window = new ListDialogWindow(vm);
        window.Show();
        if (string.IsNullOrEmpty(token))
        {
            vm.SourceText = "离线";
            vm.FooterText = "尚未登录或会话失效，无法获取通知。";
            return;
        }
        try
        {
            var api = new ApiClient();
            var result = await api.GetNotificationsAsync(token).ConfigureAwait(true);
            if (result.Offline)
            {
                vm.SourceText = "离线";
                vm.FooterText = "服务端不可达，暂时无法获取通知；恢复联网后请重试。";
                return;
            }
            if (!result.Ok)
            {
                vm.SourceText = "服务端";
                vm.FooterText = $"获取通知失败：{result.Error}";
                return;
            }
            vm.SourceText = "服务端";
            vm.FooterText = result.Items.Count == 0 ? "暂无通知。" : vm.FooterText;
            foreach (var item in result.Items)
            {
                vm.Rows.Add(new ListDialogRow
                {
                    Title = string.IsNullOrEmpty(item.Title) ? "系统通知" : item.Title,
                    Detail = item.Body,
                    TimeText = FormatHistoryTime(item.TimestampUnixMs),
                    Unread = !item.Read,
                });
            }
            if (result.Items.Any(i => !i.Read))
            {
                vm.FooterButtonText = "全部已读";
                vm.FooterAction = () => _ = MarkNotificationsReadAsync(api, token, result.Items.Where(i => !i.Read).Select(i => i.Id).ToList(), vm);
            }
        }
        catch (Exception ex)
        {
            vm.SourceText = "离线";
            vm.FooterText = $"获取通知失败：{ex.Message}";
        }
    }

    private static async Task MarkNotificationsReadAsync(ApiClient api, string token, IReadOnlyList<string> ids, ListDialogViewModel vm)
    {
        try
        {
            var result = await api.MarkNotificationsReadAsync(token, ids).ConfigureAwait(true);
            if (result.Ok)
            {
                vm.SourceText = "服务端 · 已全部标记已读";
            }
            else
            {
                vm.SourceText = result.Offline ? "离线" : "服务端";
            }
        }
        catch
        {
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
