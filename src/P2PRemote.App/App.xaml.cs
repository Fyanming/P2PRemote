using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.ViewModels;
using P2PRemote.App.Views;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Host;
using P2PRemote.Update;

namespace P2PRemote.App;

public partial class App : Application
{
    private readonly AppStartupOptions _options;
    private AuthService? _auth;
    private HostViewModel? _host;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    private TrayService? _tray;
    private NamedMutexLock? _instanceLock;
    private EventWaitHandle? _activateEvent;
    private Thread? _activateThread;
    private string _instanceKey = string.Empty;
    private bool _allowClose;
    private bool _exiting;
    private UpdateCoordinator? _updateCoordinator;
    private ToastService? _toast;
    private UpdateResumeStore? _updateResumeStore;
    private IDisposable? _hostUpdateHook;

    public App() : this(new AppStartupOptions())
    {
    }

    public App(AppStartupOptions options)
    {
        _options = options ?? new AppStartupOptions();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            if (!_options.SmokeTest)
            {
                MessageBox.Show(args.Exception.Message, "P2PRemote", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            args.Handled = true;
        };

        if (_options.SmokeTest)
        {
            await RunSmokeTestAsync(_options.HostArgs.SmokeLogPath).ConfigureAwait(true);
            return;
        }

        var sessionStore = new SessionStore();
        var settingsService = new SettingsService(sessionStore);
        var hostStore = new HostConfigStore(_options.HostArgs.ConfigPath);
        _instanceKey = hostStore.FilePath + "|" + sessionStore.DataDirectory;
        _instanceLock = new NamedMutexLock(HostLockNames.ForAppInstance(_instanceKey));
        if (!_instanceLock.Acquired)
        {
            HostLockNames.SignalActivation(_instanceKey);
            Shutdown(0);
            return;
        }
        StartActivationListener();

        _auth = new AuthService(sessionStore);
        _auth.HostIdentityLookup = username =>
        {
            try
            {
                HostConfig cfg = hostStore.Load();
                if (!string.IsNullOrEmpty(cfg.DeviceId) && !string.IsNullOrEmpty(cfg.DeviceSecret)
                    && string.Equals(cfg.Username, username, StringComparison.Ordinal))
                {
                    return (cfg.DeviceId, cfg.DeviceSecret);
                }
            }
            catch
            {
            }
            return null;
        };
        _host = new HostViewModel(_options.HostArgs, autoStart: false, settings: settingsService);
        _host.ConnectionPasswordChanged += (_, _) => _auth?.MarkLocalPasswordSet();
        var toast = new ToastService();
        _toast = toast;
        _updateResumeStore = new UpdateResumeStore(settingsService.DataDirectory);
        UpdatePreferences updatePreferences = new UpdatePreferencesStore(settingsService.DataDirectory).LoadOrCreate();
        UpdateTrustConfig updateTrust = UpdateTrustConfig.Default.WithManifestBaseUri(
            UpdateConfiguration.ResolveManifestBaseUri(
                _options.HostArgs.UpdateBaseUrl,
                updatePreferences.ManifestBaseUrl));
        _updateCoordinator = new UpdateCoordinator(new UpdateCoordinatorOptions
        {
            DataDirectory = settingsService.DataDirectory,
            CurrentVersion = BuildInfo.Version,
            TrustConfig = updateTrust,
            Channel = UpdateConfiguration.ResolveChannel(
                _options.HostArgs.UpdateChannel,
                updatePreferences.Channel),
            AutoCheck = UpdateConfiguration.ResolveAutoCheck(
                _options.HostArgs.NoUpdateCheck,
                updatePreferences.AutoCheck),
            StartupDelay = UpdateConfiguration.ResolveStartupDelay(),
            CheckInterval = UpdateConfiguration.ResolveCheckInterval(),
            RestartArguments = _options.RawArgs,
            DelegateDownloadToHelper = true,
            ServiceUpdater = async (staged, version, sha, ct) =>
            {
                HostViewModel? host = _host;
                if (host is null)
                {
                    return new P2PRemote.App.Services.UpdateServiceResult(false, true);
                }
                P2PRemote.App.Autostart.ServiceUpdateResult result = await host.UpdateServiceForAppAsync(staged, version, sha, ct).ConfigureAwait(false);
                return new P2PRemote.App.Services.UpdateServiceResult(result.Handled, result.Ok, result.Cancelled, result.Error);
            },
            Log = WriteUpdateLog,
        });
        _updateCoordinator.ExitForInstall = () =>
        {
            if (Dispatcher.CheckAccess())
            {
                RequestExit();
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(RequestExit));
            }
        };
        _hostUpdateHook = _updateCoordinator.RegisterInstallHook(
            prepare: ct => _host?.PauseForUpdateAsync(ct) ?? Task.CompletedTask,
            resume: ct => _host?.ResumeAfterUpdateCanceledAsync(ct) ?? Task.CompletedTask,
            isActive: () => _host?.IsSessionActive == true,
            reportProgress: (ver, pct, ct) => _host?.BroadcastUpdateStateAsync("downloading", pct, ver, ct) ?? Task.CompletedTask,
            applying: ct => _host?.BroadcastUpdateStateAsync("applying", null, null, ct) ?? Task.CompletedTask,
            finalize: ct => _host?.FinalizeForUpdateAsync(ct) ?? Task.CompletedTask);
        _updateCoordinator.StateChanged += (_, _) =>
        {
            _host?.SetForcedUpdatePending(_updateCoordinator?.IsForcedUpdatePending == true);
        };
        _host.SetForcedUpdatePending(_updateCoordinator.IsForcedUpdatePending);
        _mainViewModel = new MainViewModel(_auth, settingsService, toast, _host, RequestExit, _updateCoordinator, _updateResumeStore);
        _mainWindow = new MainWindow(settingsService) { DataContext = _mainViewModel };
        MainWindow = _mainWindow;
        _mainWindow.Closing += OnMainWindowClosing;
        _mainWindow.Closed += OnMainWindowClosed;

        _tray = new TrayService(_mainWindow, _host, RequestExit);
        _tray.EnsureTray();
        _host.NotifyRequested += OnHostNotifyRequested;

        bool startMinimized = _options.HostArgs.Minimized || _host.Config.StartMinimized;
        // 更新安装完成后重启：无论是否带 --minimized（更新会话把它从重启参数剔除，这里双保险），都弹出主页面并提示更新结果。
        bool updatedFromRelease = _options.RawArgs.Contains("--updated", StringComparer.OrdinalIgnoreCase);
        if (updatedFromRelease)
        {
            startMinimized = false;
        }
        if (!startMinimized || !_tray.Available)
        {
            _mainWindow.Show();
        }
        await _mainViewModel.InitializeAsync().ConfigureAwait(true);
        if (startMinimized && _tray.Available && _mainViewModel.IsLogin)
        {
            // 未登录时必须让用户看到登录界面；已恢复会话时保持托盘最小化启动。
            _mainWindow.Show();
        }
        if (updatedFromRelease)
        {
            P2PRemote.Update.UpdateInstallResult? installResult = _updateCoordinator.LastInstallResult;
            string updateMessage = installResult is { Ok: true, RolledBack: false }
                ? $"更新完成：v{installResult.FromVersion} → v{installResult.ToVersion}"
                : $"已更新到 v{BuildInfo.Version}";
            _toast.Show(updateMessage, ToastKind.Success, 4200);
        }
        // 新版本启动成功：等 WPF Dispatcher 进入空闲（窗口已加载、主视图初始化完成）后才写健康确认标记，
        // 不使用固定延时；辅助替换进程据此判定不回滚。
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        UpdateHealth.ReportIfRequested(_options.RawArgs);
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                UpdateRecovery.ConfirmHealthy(exe);
            }
        }
        catch
        {
        }
        _updateCoordinator?.Start();
    }

    private static void WriteUpdateLog(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2PRemote");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "update.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private void OnHostNotifyRequested(string title, string text)
    {
        _tray?.ShowBalloon(title, text);
    }

    private void StartActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, HostLockNames.ForAppActivate(_instanceKey));
            _activateThread = new Thread(() =>
            {
                while (!_exiting)
                {
                    try
                    {
                        if (!_activateEvent.WaitOne())
                        {
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }
                    if (_exiting)
                    {
                        break;
                    }
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_exiting)
                        {
                            return;
                        }
                        if (_tray is not null)
                        {
                            _tray.ShowMainWindow();
                        }
                        else if (_mainWindow is not null)
                        {
                            _mainWindow.Show();
                            _mainWindow.Activate();
                        }
                    }));
                }
            })
            {
                IsBackground = true,
                Name = "P2PRemote.Activate",
            };
            _activateThread.Start();
        }
        catch
        {
        }
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || _tray?.Available != true)
        {
            return;
        }
        e.Cancel = true;
        _mainWindow?.Hide();
        _tray.ShowMinimizedHintOnce();
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (!_exiting)
        {
            RequestExit();
        }
    }

    /// <summary>统一退出：先异步停止被控端并释放锁，再关闭应用。</summary>
    private async void RequestExit()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        _allowClose = true;
        try
        {
            _mainWindow?.SaveWindowPlacement();
        }
        catch
        {
        }
        try
        {
            _mainViewModel?.Dispose();
        }
        catch
        {
        }
        try
        {
            if (_host is not null)
            {
                await _host.DisposeAsync().ConfigureAwait(true);
            }
        }
        catch
        {
        }
        try
        {
            _tray?.Dispose();
        }
        catch
        {
        }
        Shutdown(0);
    }

    /// <summary>
    /// 启动冒烟验证（--smoke-test [logPath]）：在无桌面/自动构建环境里实例化全部视图与远程窗口，
    /// 捕获缺失资源、模板与绑定构造错误，并将结果写入日志文件后退出。
    /// </summary>
    private async Task RunSmokeTestAsync(string? smokeLogPath)
    {
        string logPath = string.IsNullOrWhiteSpace(smokeLogPath)
            ? Path.Combine(AppContext.BaseDirectory, "smoke-test.log")
            : Path.GetFullPath(smokeLogPath);
        var log = new StringBuilder();
        AuthService? auth = null;
        HostViewModel? hostVm = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "p2p-app-smoke-" + Guid.NewGuid().ToString("N"));
        void Step(string message)
        {
            log.AppendLine(message);
            try
            {
                File.AppendAllText(logPath, message + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
            }
        }
        try
        {
            Step("smoke start");
            int sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            Step($"DPI awareness: {DpiAwareness.Describe()} session={sessionId}");
            if (DpiAwareness.ThreadAwareness < 2)
            {
                throw new InvalidOperationException("进程未启用 Per-Monitor DPI 感知: " + DpiAwareness.Describe());
            }
            if (sessionId > 0 && !DpiAwareness.IsPerMonitorV2)
            {
                throw new InvalidOperationException("交互会话未处于 Per-Monitor V2 DPI 感知: " + DpiAwareness.Describe());
            }
            Directory.CreateDirectory(tempDir);
            var store = new SessionStore(tempDir);
            var settings = new SettingsService(store);
            auth = new AuthService(store);
            var toast = new ToastService();
            var session = new AccountSession
            {
                Token = "smoke-token",
                Username = "smoke_user",
                DeviceId = "123456789",
                DeviceSecret = "smoke-secret",
                Remember = false,
            };
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var infos = new List<DeviceInfo>
            {
                new() { DeviceId = "123456789", Created = now - 86400000 },
                new() { DeviceId = "987654321", Created = now },
            };

            string hostConfigPath = Path.Combine(tempDir, "host.json");
            File.WriteAllText(hostConfigPath,
                "{\"device_id\":\"123456789\",\"device_secret\":\"smoke-secret\",\"username\":\"smoke_user\",\"connection_password\":\"Smoke#12345\",\"access_policy\":\"ask\"}",
                Encoding.UTF8);
            hostVm = new HostViewModel(HostArguments.Parse(new[] { "--config", hostConfigPath, "--no-autostart" }), autoStart: false, settings: settings);
            if (hostVm.DeviceCodeText != "123 456 789" || hostVm.PolicyIndex != 1 || !hostVm.IsProvisioned)
            {
                throw new InvalidOperationException("HostViewModel 设备码/准入策略加载错误");
            }
            if (settings.Current.FileTransferEnabled != hostVm.Config.FileTransferEnabled
                || settings.Current.ConfirmBeforeControl != (hostVm.Config.AccessPolicyValue == P2PRemote.Session.Host.HostAccessPolicy.Ask))
            {
                throw new InvalidOperationException("Host 配置与 App 共享设置未同步");
            }
            var hostView = new HostView { DataContext = hostVm };
            Measure(hostView, 1024, 700);
            Measure(hostView, 900, 600);
            Step("HostView OK");
            var approval = new ApprovalWindow("测试确认", "来自测试设备的远程连接请求", TimeSpan.FromSeconds(3), CancellationToken.None);
            Measure(approval.Content as FrameworkElement, 470, 260);
            Step("ApprovalWindow OK");

            var loginVm = new LoginViewModel(auth, toast, _ => { }, () => { });
            var loginView = new LoginView { DataContext = loginVm };
            Measure(loginView, 1024, 700);
            Measure(loginView, 900, 600);
            Step("LoginView OK");

            var shellVm = new ShellViewModel(auth, settings, toast, session, infos, () => { }, _ => { }, null, hostVm);
            var shellView = new ShellView { DataContext = shellVm };
            Measure(shellView, 1024, 700);
            Measure(shellView, 900, 600);
            Step("ShellView/DevicesView OK");

            for (int tab = 0; tab < 5; tab++)
            {
                shellVm.ShowSettings(tab);
                shellView.UpdateLayout();
                Step($"SettingsView tab {tab} OK");
            }
            shellVm.ShowSettings(4);
            shellView.UpdateLayout();
            if (shellVm.SettingsPage.UpdateServiceAvailable)
            {
                throw new InvalidOperationException("冒烟测试环境不应启用真实更新服务");
            }
            Step("UpdatePage OK");
            shellVm.ShowHost();
            shellView.UpdateLayout();
            if (!shellVm.IsHostPage || !ReferenceEquals(shellVm.CurrentPage, hostVm))
            {
                throw new InvalidOperationException("ShellView 切换到本机被控页失败");
            }
            Step("HostView in Shell OK");
            shellVm.ShowDevices();
            shellView.UpdateLayout();
            shellVm.OpenConnectDialog();
            shellView.UpdateLayout();
            Step("ConnectDialog OK");

            var target = new DeviceModel
            {
                DeviceId = "987654321",
                IsLocal = false,
                DisplayName = "设备 4321",
                SpecText = "设备码 987 654 321",
                SecondaryText = "同账号设备",
                Presence = DevicePresence.Unknown,
                WallpaperKey = "home",
            };
            target.ApplyWallpaper(true);
            var remoteVm = new RemoteViewModel(
                new RemoteRequest { Device = target, IsViewOnly = false, IsAssist = false },
                auth, settings, toast)
            {
                SuppressAutoStart = true,
            };
            if (remoteVm.ShowSessionCapsule || remoteVm.ShowNetworkCapsule)
            {
                throw new InvalidOperationException("首帧前不应显示会话/网络胶囊（FFW-04 回归）");
            }
            if (remoteVm.InputStatusText != "未连接" || remoteVm.ModeStatusText != "未连接" || remoteVm.CanPauseControl)
            {
                throw new InvalidOperationException("未连接时输入状态误报（FFW-04 回归）");
            }
            var remote = new RemoteWindow
            {
                DataContext = remoteVm,
            };
            if (remote.Content is FrameworkElement remoteContent)
            {
                Measure(remoteContent, 1280, 800);
            }
            remoteVm.ToggleControlCenterCommand.Execute(null);
            remoteVm.OpenFileTransferCommand.Execute(null);
            remoteVm.ClosePlaceholderCommand.Execute(null);
            remoteVm.TogglePinCommand.Execute(null);
            remoteVm.ToggleFullscreenCommand.Execute(null);
            remoteVm.SetViewModeCommand.Execute(null);
            remoteVm.SetControlModeCommand.Execute(null);
            remoteVm.TogglePauseControlCommand.Execute(null);
            remoteVm.ConfigureShortcutsCommand.Execute(null);
            remoteVm.CloseShortcutsCommand.Execute(null);
            remoteVm.SendShortcuts = false;
            remoteVm.SendShortcuts = true;
            remoteVm.OpenTerminalCommand.Execute(null);
            remoteVm.ClosePlaceholderCommand.Execute(null);
            remoteVm.OpenPortMapCommand.Execute(null);
            remoteVm.ClosePlaceholderCommand.Execute(null);
            await Task.Delay(50).ConfigureAwait(true);
            Step("RemoteWindow OK");

            // 首帧等待覆盖窗口：连接中 / 慢网 / 超时三态布局与绑定资源验证（不显示窗口）
            var waitVm = new FirstFrameWaitViewModel(
                "设备 4321", "987 654 321", "设", target.WallpaperUri,
                () => { }, () => Task.CompletedTask, () => { });
            var waitOverlay = new FirstFrameWaitOverlayWindow { DataContext = waitVm };
            waitVm.Apply(1, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null,
                "正在发现局域网设备…", TimeSpan.FromSeconds(3), false, false, null, null, null));
            if (waitOverlay.Content is FrameworkElement waitContent)
            {
                Measure(waitContent, 1280, 752);
                waitVm.Apply(1, new FirstFrameWaitSnapshot(
                    FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay,
                    "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(9), true, false, null, null, null));
                Measure(waitContent, 1280, 752);
                waitVm.Apply(1, new FirstFrameWaitSnapshot(
                    FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay,
                    "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(16), true, false, null, null, null));
                Measure(waitContent, 1280, 752);
                waitVm.Apply(1, new FirstFrameWaitSnapshot(
                    FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay,
                    "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(17), true, false, null, null, null));
                if (waitVm.CancelCommand.CanExecute(null))
                {
                    throw new InvalidOperationException("Fading 期间取消命令应禁用");
                }
            }
            var reducedVm = new FirstFrameWaitViewModel(
                "协助设备 4321", "987 654 321", "协", null,
                () => { }, () => Task.CompletedTask, () => { }, reducedMotion: true);
            var reducedOverlay = new FirstFrameWaitOverlayWindow { DataContext = reducedVm };
            reducedVm.Apply(2, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.WanDirect, ConnectionPath.WanDirect,
                "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(9), true, false, null, null, null));
            if (reducedOverlay.Content is FrameworkElement reducedContent)
            {
                Measure(reducedContent, 920, 512);
                reducedVm.Apply(2, new FirstFrameWaitSnapshot(
                    FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.WanDirect, ConnectionPath.WanDirect,
                    "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(16), true, false, null, null, null));
                Measure(reducedContent, 920, 512);
            }
            Step("FirstFrameWaitOverlay OK");

            // FFW-01/05/06/09 回归：覆盖层关闭转发判定、Fading 保内容、慢网路径/继续等待文案、候选路径显示。
            if (!FirstFrameWaitOverlayWindow.ShouldForwardOverlayClose(false, false, false, true)
                || FirstFrameWaitOverlayWindow.ShouldForwardOverlayClose(true, false, false, true)
                || FirstFrameWaitOverlayWindow.ShouldForwardOverlayClose(false, true, false, true)
                || FirstFrameWaitOverlayWindow.ShouldForwardOverlayClose(false, false, true, true)
                || FirstFrameWaitOverlayWindow.ShouldForwardOverlayClose(false, false, false, false))
            {
                throw new InvalidOperationException("覆盖层外部关闭转发判定错误（FFW-01 回归）");
            }
            var regVm = new FirstFrameWaitViewModel(
                "设备 4321", "987 654 321", "设", null,
                () => { }, () => Task.CompletedTask, () => { }, () => true, reducedMotion: true);
            regVm.Apply(10, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame,
                ConnectionPath.WanDirect, ConnectionPath.WanDirect,
                "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(9), true, false, null, null, null));
            if (!regVm.ShowSlowHint || !regVm.ShowWaitingPanel || regVm.PathText != "WAN Direct"
                || regVm.SlowHintSubtitle != "大帧编码与传输可能需要更久")
            {
                throw new InvalidOperationException("WAN Direct 慢网文案/路径回归失败（FFW-09/S1）");
            }
            regVm.Apply(10, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame,
                ConnectionPath.WanDirect, ConnectionPath.WanDirect,
                "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(9.2), true, false, null, null, null));
            if (!regVm.ShowSlowHint || !regVm.ShowWaitingPanel || regVm.CancelCommand.CanExecute(null))
            {
                throw new InvalidOperationException("Fading 应保留慢网提示且禁用取消（FFW-05 回归）");
            }
            regVm.Apply(10, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame,
                ConnectionPath.Relay, ConnectionPath.Relay,
                "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(16), true, false, null, null, null));
            regVm.Apply(10, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame,
                ConnectionPath.Relay, ConnectionPath.Relay,
                "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(16.2), true, false, null, null, null));
            if (!regVm.ShowTimeoutPanel || regVm.ShowSlowHint || regVm.ShowWaitingPanel || regVm.CancelCommand.CanExecute(null))
            {
                throw new InvalidOperationException("超时进入 Fading 应保持超时面板且不可取消（FFW-05/M2 回归）");
            }
            regVm.Apply(10, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame,
                ConnectionPath.Relay, ConnectionPath.Relay,
                "已收到被控端信息，等待视频首帧…", TimeSpan.FromSeconds(21), true, true, null, null, null));
            if (regVm.SlowHintTitle != "仍在等待首帧，网络较慢…"
                || regVm.SlowHintSubtitle != "已确认继续等待，本实例不再自动超时")
            {
                throw new InvalidOperationException("继续等待后慢网文案回归失败（S2）");
            }
            regVm.Apply(10, new FirstFrameWaitSnapshot(
                FirstFrameWaitState.Connecting, ConnectionStage.Direct,
                ConnectionPath.LanDirect, null,
                "正在发现局域网设备…", TimeSpan.FromSeconds(1), false, false, null, null, null));
            if (regVm.PathText != "LAN Direct · 连接中" || regVm.ShowSlowHint)
            {
                throw new InvalidOperationException("候选路径显示回归失败（FFW-09）");
            }
            if (RemoteViewModel.ResolveConnectionTypeText(new FirstFrameWaitSnapshot(
                    FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null,
                    "正在发现局域网设备…", TimeSpan.FromSeconds(1), false, false, null, null, null)) != "LAN Direct · 连接中"
                || RemoteViewModel.ResolveConnectionTypeText(new FirstFrameWaitSnapshot(
                    FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay,
                    "连接已建立，等待被控端响应…", TimeSpan.FromSeconds(2), false, false, null, null, null)) != "Relay")
            {
                throw new InvalidOperationException("顶栏连接类型路径映射回归失败（FFW-09）");
            }
            Step("FirstFrameWaitRegression OK");

            await auth.DisposeAsync().ConfigureAwait(true);
            auth = null;
            await hostVm.DisposeAsync().ConfigureAwait(true);
            hostVm = null;
            if (_options.HostMode)
            {
                Step("HOST_SMOKE PASS");
            }
            Step("SMOKE PASS");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Step("SMOKE FAIL: " + ex);
            Shutdown(1);
        }
        finally
        {
            try
            {
                if (auth is not null)
                {
                    await auth.DisposeAsync().ConfigureAwait(true);
                }
            }
            catch
            {
            }
            try
            {
                if (hostVm is not null)
                {
                    await hostVm.DisposeAsync().ConfigureAwait(true);
                }
            }
            catch
            {
            }
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
            }
        }
    }

    private static void Measure(FrameworkElement? element, double width, double height)
    {
        if (element is null)
        {
            return;
        }
        element.ApplyTemplate();
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        try
        {
            _activateEvent?.Set();
        }
        catch
        {
        }
        try
        {
            _tray?.Dispose();
        }
        catch
        {
        }
        try
        {
            _hostUpdateHook?.Dispose();
        }
        catch
        {
        }
        try
        {
            _updateCoordinator?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }
        try
        {
            _host?.DisposeForExit();
        }
        catch
        {
        }
        try
        {
            _auth?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }
        try
        {
            _instanceLock?.Dispose();
        }
        catch
        {
        }
        try
        {
            _activateEvent?.Dispose();
        }
        catch
        {
        }
        _instanceLock = null;
        _activateEvent = null;
        base.OnExit(e);
    }
}
