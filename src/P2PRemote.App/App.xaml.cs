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
    private MainViewModel? _main;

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
        _main = mainViewModel;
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

            foreach (int tab in new[] { 0, 1, 3, 4 })
            {
                shellVm.ShowSettings(tab);
                shellView.UpdateLayout();
                Step($"SettingsView tab {tab} OK");
            }
            shellVm.ShowSettings(1);
            var agentSettingsView = new AgentSettingsView { DataContext = shellVm.AgentSettingsPage };
            Measure(agentSettingsView, 1000, 720);
            Step("AgentSettingsView OK");
            shellVm.ShowAgentSessions();
            var agentSessionsView = new AgentSessionsView { DataContext = shellVm.AgentSessionsPage };
            Measure(agentSessionsView, 1000, 720);
            Step("AgentSessionsView OK");
            shellVm.ShowAgentAudit();
            var agentAuditView = new AgentAuditView { DataContext = shellVm.AgentAuditPage };
            Measure(agentAuditView, 1000, 720);
            Step("AgentAuditView OK");
            var gateReq = new P2PRemote.Agent.HarnessApprovalRequest("fp", "0123456789abcdef",
                new P2PRemote.Agent.HarnessProcessInfo("claude-code.exe", @"C:\Users\lin\claude.exe", 18244, DateTimeOffset.UtcNow, true), DateTimeOffset.UtcNow);
            var approvalWindow = new HarnessApprovalWindow(gateReq, infos, "123456789", new[] { "987654321" });
            if (approvalWindow.Content is FrameworkElement approvalContent)
            {
                Measure(approvalContent, 590, 620);
            }
            Step("HarnessApprovalWindow OK");
            var confirmWindow = new ConfirmDialogWindow("测试确认", "确认执行该操作？", "确认", "• 项目一\n• 项目二");
            if (confirmWindow.Content is FrameworkElement confirmContent)
            {
                Measure(confirmContent, 440, 260);
            }
            Step("ConfirmDialogWindow OK");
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

            await shellVm.DisposeAsync().ConfigureAwait(true);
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
        if (_main is not null)
        {
            try
            {
                _main.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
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
