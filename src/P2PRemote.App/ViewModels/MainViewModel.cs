using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.Views;

namespace P2PRemote.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private object? _currentView;
    private bool _openAssistAfterLogin;
    private ShellViewModel? _shell;

    public MainViewModel(AuthService auth, SettingsService settings, ToastService toast)
    {
        _auth = auth;
        _settings = settings;
        _toast = toast;
    }

    public object? CurrentView
    {
        get => _currentView;
        private set
        {
            if (SetProperty(ref _currentView, value))
            {
                OnPropertyChanged(nameof(IsShell));
                OnPropertyChanged(nameof(IsLogin));
            }
        }
    }

    public bool IsShell => CurrentView is ShellViewModel;
    public bool IsLogin => CurrentView is LoginViewModel;

    public async Task InitializeAsync()
    {
        var restored = await _auth.TryRestoreAsync().ConfigureAwait(true);
        if (restored is not null)
        {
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
        IReadOnlyList<P2PRemote.Session.Auth.DeviceInfo>? devices = null;
        try
        {
            devices = await _auth.RefreshDevicesAsync().ConfigureAwait(true);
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
                _ = DisposeShellAsync();
                ShowLogin();
            },
            onOpenRemote: OpenRemoteWindow,
            onOpenSettingsTab: null);
        _shell = shell;
        CurrentView = shell;
        _ = shell.InitializeAgentAsync();
        if (_openAssistAfterLogin)
        {
            _openAssistAfterLogin = false;
            shell.OpenConnectDialog();
        }
    }

    private async Task DisposeShellAsync()
    {
        ShellViewModel? old = _shell;
        _shell = null;
        if (old is not null)
        {
            try
            {
                await old.DisposeAsync().ConfigureAwait(true);
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeShellAsync().ConfigureAwait(false);
    }

    private void OpenRemoteWindow(RemoteRequest request)
    {
        var vm = new RemoteViewModel(request, _auth, _settings, _toast);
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
