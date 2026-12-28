using System.IO;
using P2PRemote.App.Autostart;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.ViewModels;
using P2PRemote.Session;

namespace P2PRemote.AppTests;

/// <summary>开机自启 UI 契约离屏测试：等待桌面覆盖层映射、设置页自启开关真实回读/UAC 取消/失败回退、SAS 能力门控。</summary>
internal static class AutostartUiTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static FirstFrameWaitSnapshot WaitSnap(
        FirstFrameWaitState state,
        string? desktopState = null,
        string? desktopReason = null,
        string? desktopKind = null,
        int? retryAfterMs = null,
        double seconds = 0)
        => new(
            state,
            ConnectionStage.WaitingFirstFrame,
            ConnectionPath.Relay,
            ConnectionPath.Relay,
            "等待被控端…",
            TimeSpan.FromSeconds(seconds),
            false,
            false,
            null,
            null,
            null,
            desktopState,
            desktopReason,
            desktopKind,
            retryAfterMs);

    public static void TestFirstFrameWaitDesktopMapping()
    {
        var vm = new FirstFrameWaitViewModel(
            "设备 4321", "987 654 321", "设", null,
            () => { }, () => Task.CompletedTask, () => { }, reducedMotion: true);

        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingForDesktop,
            desktopState: "waiting_for_login", desktopReason: "no_active_console_session",
            desktopKind: "none", retryAfterMs: 1000, seconds: 40));
        Check(vm.IsVisible && vm.IsWaitingForDesktop && vm.ShowDesktopWaitPanel, "WaitingForDesktop 应显示桌面等待面板");
        Check(!vm.ShowWaitingPanel && !vm.ShowTimeoutPanel && !vm.ShowSlowHint, "桌面等待不应显示首帧等待/超时/慢网面板");
        Check(vm.DesktopWaitTitle == "等待用户登录 / 无可用桌面", $"桌面等待标题错误: {vm.DesktopWaitTitle}");
        Check(vm.DesktopWaitSubtitle.Contains("没有活动的控制台会话"), $"桌面等待副标题错误: {vm.DesktopWaitSubtitle}");
        Check(vm.WindowTitle.Contains("等待用户登录"), $"等待桌面窗口标题错误: {vm.WindowTitle}");
        Check(vm.CancelCommand.CanExecute(null) && vm.RetryCommand.CanExecute(null), "桌面等待应提供断开/重试");
        Check(vm.ContinueWaitingCommand.CanExecute(null) == false, "桌面等待不应显示继续等待首帧");

        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingForDesktop,
            desktopState: "switching", desktopReason: "desktop_changed", desktopKind: "none", retryAfterMs: 500, seconds: 41));
        Check(vm.DesktopWaitTitle == "正在切换桌面…", $"切换桌面标题错误: {vm.DesktopWaitTitle}");
        Check(vm.DesktopWaitSubtitle.Contains("切换输入桌面"), $"切换桌面副标题错误: {vm.DesktopWaitSubtitle}");

        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingFirstFrame, desktopState: "active", seconds: 42));
        Check(!vm.IsWaitingForDesktop && !vm.ShowDesktopWaitPanel && vm.ShowWaitingPanel, "桌面恢复后应回到等待首帧面板");
        Check(vm.WindowTitle == "等待首帧 · 设备 4321", $"恢复后标题错误: {vm.WindowTitle}");
    }

    public static async Task TestSettingsAutoStartReadback()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "p2p-autostart-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new SessionStore(tempDir);
            var settings = new SettingsService(store);
            var auth = new AuthService(store);
            var toast = new ToastService();
            var fake = new FakeAutostartService();
            var vm = new SettingsViewModel(auth, settings, toast, fake);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Off && !vm.AutoStartEnabled, "初始应为 Off");
            Check(vm.AutoStartCanToggle, "Off 状态开关应可用");

            // UAC 取消：不乐观更新，回读仍为 Off
            fake.PendingResult = AutostartOperationResult.Cancel();
            fake.ReadStatus = OffStatus();
            vm.ToggleAutoStartCommand.Execute(null);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Off && !vm.AutoStartEnabled, "UAC 取消后开关应保持 Off");
            Check(fake.InstallCalls == 1, $"应调用一次安装: {fake.InstallCalls}");

            // 安装失败/启动失败：回读 NeedsAttention，不显示 On
            fake.PendingResult = AutostartOperationResult.Fail("StartService 失败 Win32=5", 1);
            fake.ReadStatus = Status(AutostartState.NeedsAttention, "服务需要关注", "SCM 状态：STOPPED");
            vm.ToggleAutoStartCommand.Execute(null);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.NeedsAttention && !vm.AutoStartEnabled, "失败后不应假成功");
            Check(vm.AutoStartDetailText.Contains("StartService 失败"), "应显示失败原因");

            // 安装成功：回读 SCM RUNNING + 管道健康 -> On
            fake.PendingResult = AutostartOperationResult.Success();
            fake.ReadStatus = Status(AutostartState.On, "已启用", "SCM 状态：RUNNING");
            vm.ToggleAutoStartCommand.Execute(null);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.On && vm.AutoStartEnabled, "安装成功应回读 On");
            Check(vm.AutoStartActionText == "关闭开机自启", $"已启用的动作文案错误: {vm.AutoStartActionText}");

            // 关闭时取消 UAC：服务仍保持启用
            fake.PendingResult = AutostartOperationResult.Cancel();
            fake.ReadStatus = Status(AutostartState.On, "已启用", "SCM 状态：RUNNING");
            int uninstallBefore = fake.UninstallCalls;
            vm.ToggleAutoStartCommand.Execute(null);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(fake.UninstallCalls == uninstallBefore + 1, "应走卸载路径");
            Check(vm.AutoStartState == AutostartState.On && vm.AutoStartEnabled, "关闭取消后应保持真实 On 状态");

            // 关闭成功：回读 Off
            fake.PendingResult = AutostartOperationResult.Success();
            fake.ReadStatus = OffStatus();
            vm.ToggleAutoStartCommand.Execute(null);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Off && !vm.AutoStartEnabled, "关闭成功后应回读 Off");

            // Unknown：禁用开关并提示原因
            fake.ReadStatus = Status(AutostartState.Unknown, "状态未知（查询服务失败）", "Win32=5");
            await vm.RefreshAutoStartAsync().ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Unknown && !vm.AutoStartCanToggle, "Unknown 应禁用开关");
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
            }
        }
    }

    public static void TestRemoteSasCapabilityGate()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "p2p-sas-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new SessionStore(tempDir);
            var settings = new SettingsService(store);
            var auth = new AuthService(store);
            var toast = new ToastService();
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
            var vm = new RemoteViewModel(new RemoteRequest { Device = target, IsViewOnly = false, IsAssist = false }, auth, settings, toast)
            {
                SuppressAutoStart = true,
            };
            Check(!vm.HasSasCapability, "未握手前不应声明 sas 能力");
            Check(!vm.SendSasCommand.CanExecute(null) && !vm.CanSendSas, "无 sas 能力时 Ctrl+Alt+Del 应禁用");
            Check(vm.SasButtonTooltip.Contains("不支持"), $"无能力提示错误: {vm.SasButtonTooltip}");
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
            }
        }
    }

    private static AutostartStatus OffStatus() => Status(AutostartState.Off, "未启用", "开机自启服务未安装");

    private static AutostartStatus Status(AutostartState state, string text, string detail) => new()
    {
        State = state,
        StatusText = text,
        DetailText = detail,
        ServiceInstalled = state is not (AutostartState.Off or AutostartState.Unknown),
        StartTypeAuto = state is not (AutostartState.Off or AutostartState.Unknown),
        LocalSystemAccount = state is not (AutostartState.Off or AutostartState.Unknown),
        Running = state == AutostartState.On,
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(10);
        }
        throw new Exception("等待条件超时");
    }

    private sealed class FakeAutostartService : IAutostartService
    {
        public AutostartStatus ReadStatus { get; set; } = Status(AutostartState.Off, "未启用", "未安装");
        public AutostartOperationResult PendingResult { get; set; } = AutostartOperationResult.Success();
        public int InstallCalls;
        public int UninstallCalls;

        public Task<AutostartStatus> ReadAsync(CancellationToken ct = default)
        {
            return Task.FromResult(ReadStatus);
        }

        public async Task<AutostartOperationResult> InstallAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref InstallCalls);
            await Task.Delay(15, ct).ConfigureAwait(false);
            return PendingResult;
        }

        public async Task<AutostartOperationResult> UninstallAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref UninstallCalls);
            await Task.Delay(15, ct).ConfigureAwait(false);
            return PendingResult;
        }
    }
}
