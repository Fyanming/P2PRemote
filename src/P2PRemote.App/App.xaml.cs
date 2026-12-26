using System.IO;
using System.Text;
using System.Windows;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.ViewModels;
using P2PRemote.App.Views;
using P2PRemote.Session;
using P2PRemote.Session.Auth;

namespace P2PRemote.App;

public partial class App : Application
{
    private AuthService? _auth;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            if (!e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
            {
                MessageBox.Show(args.Exception.Message, "P2PRemote", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            args.Handled = true;
        };

        if (e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
        {
            await RunSmokeTestAsync(e.Args).ConfigureAwait(true);
            return;
        }

        var sessionStore = new SessionStore();
        var settingsService = new SettingsService(sessionStore);
        _auth = new AuthService(sessionStore);
        var toast = new ToastService();

        var mainViewModel = new MainViewModel(_auth, settingsService, toast);
        var window = new MainWindow { DataContext = mainViewModel };
        MainWindow = window;
        window.Show();
        await mainViewModel.InitializeAsync();
    }

    /// <summary>
    /// 启动冒烟验证（--smoke-test [logPath]）：在无桌面/自动构建环境里实例化全部视图与远程窗口，
    /// 捕获缺失资源、模板与绑定构造错误，并将结果写入日志文件后退出。
    /// </summary>
    private async Task RunSmokeTestAsync(string[] args)
    {
        int index = Array.FindIndex(args, a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        string logPath = index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--")
            ? args[index + 1]
            : Path.Combine(AppContext.BaseDirectory, "smoke-test.log");
        var log = new StringBuilder();
        AuthService? auth = null;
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
            var store = new SessionStore();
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

            var loginVm = new LoginViewModel(auth, toast, _ => { }, () => { });
            var loginView = new LoginView { DataContext = loginVm };
            Measure(loginView, 1240, 790);
            Step("LoginView OK");

            var shellVm = new ShellViewModel(auth, settings, toast, session, infos, () => { }, _ => { }, null);
            var shellView = new ShellView { DataContext = shellVm };
            Measure(shellView, 1280, 860);
            Step("ShellView/DevicesView OK");

            for (int tab = 0; tab < 4; tab++)
            {
                shellVm.ShowSettings(tab);
                shellView.UpdateLayout();
                Step($"SettingsView tab {tab} OK");
            }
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
            Step("SMOKE PASS");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Step("SMOKE FAIL: " + ex);
            Shutdown(1);
        }
    }

    private static void Measure(FrameworkElement element, double width, double height)
    {
        element.ApplyTemplate();
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_auth is not null)
        {
            try
            {
                _auth.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
        base.OnExit(e);
    }
}
