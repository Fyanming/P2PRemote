using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.Views;

namespace P2PRemote.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly HostViewModel _host;
    private readonly Action? _onExit;
    private readonly UpdateCoordinator? _updateCoordinator;
    private readonly UpdateResumeStore? _updateResumeStore;
    private object? _currentView;
    private bool _openAssistAfterLogin;

    public MainViewModel(
        AuthService auth,
        SettingsService settings,
        ToastService toast,
        HostViewModel host,
        Action? onExit = null,
        UpdateCoordinator? updateCoordinator = null,
        UpdateResumeStore? updateResumeStore = null)
    {
        _auth = auth;
        _settings = settings;
        _toast = toast;
        _host = host;
        _onExit = onExit;
        _updateCoordinator = updateCoordinator;
        _updateResumeStore = updateResumeStore;
    }

    public object? CurrentView
    {
        get => _currentView;
        private set
        {
            if (SetProperty(ref _currentView, value))
            {
                if (ReferenceEquals(_currentView, value) && _previousShell is not null && !ReferenceEquals(_previousShell, _currentView))
                {
                    _previousShell.Dispose();
                    _previousShell = null;
                }
                if (value is ShellViewModel shell)
                {
                    _previousShell = shell;
                }
                OnPropertyChanged(nameof(IsShell));
                OnPropertyChanged(nameof(IsLogin));
            }
        }
    }

    private ShellViewModel? _previousShell;
    private bool _windowVisible;

    public void NotifyWindowActivated()
    {
        if (CurrentView is ShellViewModel shell)
        {
            shell.NotifyWindowActivated();
        }
    }

    public void NotifyWindowVisibility(bool visible)
    {
        _windowVisible = visible;
        if (CurrentView is ShellViewModel shell)
        {
            shell.NotifyWindowVisibility(visible);
        }
    }

    public void Dispose()
    {
        if (_previousShell is not null)
        {
            _previousShell.Dispose();
            _previousShell = null;
        }
        else if (CurrentView is ShellViewModel shell)
        {
            shell.Dispose();
        }
    }

    public bool IsShell => CurrentView is ShellViewModel;
    public bool IsLogin => CurrentView is LoginViewModel;

    public async Task InitializeAsync()
    {
        // host.json 已绑定设备身份时，App 启动即开始 Punch 注册/心跳并可接受远控（与是否恢复控制端登录无关）。
        await _host.EnsureStartedAsync().ConfigureAwait(true);
        var restored = await _auth.TryRestoreAsync().ConfigureAwait(true);
        if (restored is not null)
        {
            await _host.SyncFromSessionAsync(restored.Session).ConfigureAwait(true);
            OpenShell(restored.Session, restored.Devices);
        }
        else
        {
            ShowLogin();
        }
    }

    public void ShowLogin()
    {
        CurrentView = new LoginViewModel(
            _auth,
            _toast,
            onLoggedIn: HandleLoggedIn,
            onOpenAssistRequested: () =>
            {
                _openAssistAfterLogin = true;
                _toast.Show("请先登录账号，登录后将自动打开设备码连接", ToastKind.Info);
            });
    }

    private async void HandleLoggedIn(AccountSession session)
    {
        await _host.SyncFromSessionAsync(session).ConfigureAwait(true);
        IReadOnlyList<P2PRemote.Session.Auth.DeviceInfo>? devices = null;
        try
        {
            devices = await _auth.RefreshDevicesAsync().ConfigureAwait(true);
            if (_auth.Session is not null)
            {
                session = _auth.Session;
                await _host.SyncFromSessionAsync(session).ConfigureAwait(true);
            }
        }
        catch
        {
            // 拉取列表失败时仍进入设备页，页面会提示本机设备与刷新入口。
        }
        OpenShell(session, devices);
    }

    private void OpenShell(AccountSession session, IReadOnlyList<P2PRemote.Session.Auth.DeviceInfo>? devices)
    {
        var shell = new ShellViewModel(
            _auth,
            _settings,
            _toast,
            session,
            devices,
            onLogout: () =>
            {
                _auth.Logout();
                ShowLogin();
            },
            onOpenRemote: OpenRemoteWindow,
            onOpenSettingsTab: null,
            host: _host,
            onExit: _onExit,
            updateCoordinator: _updateCoordinator);
        shell.NotifyWindowVisibility(_windowVisible);
        CurrentView = shell;
        if (TryResumeAfterUpdate())
        {
            _openAssistAfterLogin = false;
        }
        else if (_openAssistAfterLogin)
        {
            _openAssistAfterLogin = false;
            shell.OpenConnectDialog();
        }
    }

    /// <summary>本地更新重启后，按会话交接文件自动重连原远控目标（支持多会话，不伪造状态：无文件则无操作）。</summary>
    private bool TryResumeAfterUpdate()
    {
        if (_updateResumeStore is null || _auth.Session is null)
        {
            return false;
        }
        IReadOnlyList<UpdateResumeInfo> infos = _updateResumeStore.TryTakeAll();
        bool opened = false;
        foreach (UpdateResumeInfo info in infos)
        {
            if (string.IsNullOrEmpty(info.DeviceId) || info.DeviceId == _auth.Session.DeviceId)
            {
                continue;
            }
            var target = new DeviceModel
            {
                DeviceId = info.DeviceId,
                IsLocal = false,
                DisplayName = string.IsNullOrWhiteSpace(info.DeviceName)
                    ? $"设备 {info.DeviceId[^Math.Min(4, info.DeviceId.Length)..]}"
                    : info.DeviceName,
                SpecText = $"设备码 {DeviceModel.FormatDeviceCode(info.DeviceId)}",
                SecondaryText = "更新后自动重连",
                Presence = DevicePresence.Unknown,
                WallpaperKey = string.IsNullOrWhiteSpace(info.WallpaperKey) ? "home" : info.WallpaperKey,
            };
            target.ApplyWallpaper(true);
            OpenRemoteWindow(new RemoteRequest
            {
                Device = target,
                ConnectionPassword = info.ConnectionPassword,
                IsViewOnly = info.IsViewOnly,
                IsAssist = info.IsAssist,
                ResumeAfterUpdate = true,
                ResumeDeadlineUnixMs = info.CreatedUnixMs + (long)UpdateResumeStore.DefaultTtl.TotalMilliseconds,
            });
            opened = true;
        }
        return opened;
    }

    private void OpenRemoteWindow(RemoteRequest request)
    {
        if (_updateCoordinator?.IsForcedUpdatePending == true)
        {
            _toast.Show("强制更新未完成，暂不能发起新的远控", ToastKind.Warning, 3600);
            return;
        }
        var vm = new RemoteViewModel(request, _auth, _settings, _toast, _updateCoordinator);
        var window = new RemoteWindow { DataContext = vm };
        vm.RequestClose = () =>
        {
            if (window.IsVisible)
            {
                window.Close();
            }
        };
        window.Closed += async (_, _) =>
        {
            await vm.DisposeAsync().ConfigureAwait(true);
        };
        window.Show();
    }
}
