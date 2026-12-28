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

        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingForDesktop,
            desktopState: "no_desktop", desktopReason: "open_input_desktop_failed: Win32=5", desktopKind: "none", seconds: 42));
        Check(vm.DesktopWaitKind == "no_desktop" && vm.DesktopWaitTitle == "无可用桌面", $"no_desktop 标题错误: {vm.DesktopWaitTitle}");
        Check(vm.DesktopWaitSubtitle.Contains("无法打开输入桌面"), $"no_desktop 副标题错误: {vm.DesktopWaitSubtitle}");
        Check(vm.DesktopWaitDetail.Contains("已等待"), $"桌面明细应含等待时长: {vm.DesktopWaitDetail}");

        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingForDesktop,
            desktopState: "helper_unavailable", desktopReason: "helper_exited", desktopKind: "none", seconds: 43));
        Check(vm.DesktopWaitKind == "helper_unavailable" && vm.DesktopWaitTitle == "正在恢复被控端桌面…",
            $"helper_unavailable 标题错误: {vm.DesktopWaitTitle}");
        Check(vm.DesktopWaitSubtitle.Contains("桌面助手正在自动重启"), $"helper_unavailable 副标题错误: {vm.DesktopWaitSubtitle}");
        Check(!vm.IsRecoveryOverlay, "首次连接尚无画面时不应走轻量恢复层");

        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingFirstFrame, desktopState: "active", seconds: 44));
        Check(!vm.IsWaitingForDesktop && !vm.ShowDesktopWaitPanel && vm.ShowWaitingPanel, "桌面恢复后应回到等待首帧面板");
        Check(vm.WindowTitle == "等待首帧 · 设备 4321", $"恢复后标题错误: {vm.WindowTitle}");

        // 已出画面后的 switching/helper_unavailable 走轻量恢复层；首帧淡出完成进入 Streaming 才结束恢复。
        vm.Apply(1, WaitSnap(FirstFrameWaitState.Streaming, desktopState: "active", seconds: 50));
        Check(vm.HasStreamedOnce && !vm.IsRecoveryOverlay, "Streaming 后应记录已出画面且不在恢复态");
        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingForDesktop,
            desktopState: "switching", desktopReason: "desktop_changed", desktopKind: "none", seconds: 51));
        Check(vm.IsRecoveryOverlay && vm.RecoveryTitleText == "正在切换桌面…" && vm.RecoverySubtitleText.Contains("切换桌面/会话"),
            $"恢复层 switching 文案错误: {vm.RecoveryTitleText} / {vm.RecoverySubtitleText}");
        Check(vm.ShowDesktopWaitPanel && !vm.ShowWaitingPanel, "轻量恢复层不应显示全量等待卡内容");
        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingForDesktop,
            desktopState: "helper_unavailable", desktopReason: "heartbeat_timeout", desktopKind: "none", retryAfterMs: 5000, seconds: 52));
        Check(vm.IsRecoveryOverlay && vm.RecoveryTitleText == "正在恢复被控端桌面…", $"恢复层 helper 标题错误: {vm.RecoveryTitleText}");
        Check(vm.IsRecoveryDelayed, "retryAfterMs>=5000 应显示延迟提示");
        vm.Apply(1, WaitSnap(FirstFrameWaitState.WaitingFirstFrame, desktopState: "active", seconds: 55));
        Check(vm.IsRecoveryOverlay && vm.RecoveryTitleText == "桌面已就绪，正在恢复画面…", "恢复过渡不应切回全量白卡");
        vm.Apply(1, WaitSnap(FirstFrameWaitState.Fading, desktopState: "active", seconds: 56));
        Check(vm.IsRecoveryOverlay, "240ms 淡出期间应保持恢复层");
        vm.Apply(1, WaitSnap(FirstFrameWaitState.Streaming, desktopState: "active", seconds: 57));
        Check(!vm.IsRecoveryOverlay && vm.ConsumeRecoveryCompleted(), "首帧淡出完成应结束恢复并给出恢复完成信号");
        Check(!vm.ConsumeRecoveryCompleted(), "恢复完成信号只应消费一次");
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
            Check(vm.AutoStartHasError && vm.AutoStartResultKind == "Warning" && vm.AutoStartErrorText.Contains("已取消 UAC"),
                $"UAC 取消应显示警告结果条: {vm.AutoStartErrorText}");
            Check(vm.AutoStartLastCheckedText.Contains("最近校验") && vm.AutoStartLastCheckedText.Contains("SCM"),
                $"应显示状态来源与最近校验时间: {vm.AutoStartLastCheckedText}");

            // 安装失败/启动失败：回读 NeedsAttention，不显示 On
            fake.PendingResult = AutostartOperationResult.Fail("StartService 失败 Win32=5", 1);
            fake.ReadStatus = Status(AutostartState.NeedsAttention, "服务需要关注", "SCM 状态：STOPPED");
            vm.ToggleAutoStartCommand.Execute(null);
            Check(vm.AutoStartBusy && vm.IsAutoStartInstalling && !vm.IsAutoStartUninstalling && !vm.AutoStartCanToggle
                && vm.AutoStartBusyText == "等待管理员授权…", "安装中开关应保持关/禁用并显示等待管理员授权");
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.NeedsAttention && !vm.AutoStartEnabled, "失败后不应假成功");
            Check(vm.AutoStartDetailText.Contains("SCM 状态"), $"明细应展示回读状态: {vm.AutoStartDetailText}");
            Check(vm.AutoStartHasError && vm.AutoStartResultKind == "Error" && vm.AutoStartErrorText.Contains("StartService 失败"),
                $"失败原因应进入独立结果条: {vm.AutoStartErrorText}");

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
            Check(vm.AutoStartHasError && vm.AutoStartResultKind == "Warning" && vm.AutoStartErrorText.Contains("服务仍处于启用状态"),
                $"关闭取消应显示警告结果条: {vm.AutoStartErrorText}");

            // 关闭成功：回读 Off
            fake.PendingResult = AutostartOperationResult.Success();
            fake.ReadStatus = OffStatus();
            vm.ToggleAutoStartCommand.Execute(null);
            await WaitUntilAsync(() => !vm.AutoStartBusy).ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Off && !vm.AutoStartEnabled, "关闭成功后应回读 Off");

            // Unknown：禁用开关并提示原因
            fake.ReadStatus = Status(AutostartState.Starting, "服务启动中…", "SCM 状态：START_PENDING · 启动类型：自动 · 账户：LocalSystem");
            await vm.RefreshAutoStartAsync().ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Starting && !vm.AutoStartCanToggle && !vm.AutoStartEnabled, "Starting 开关应关且禁用");
            Check(vm.AutoStartCommandCanExecute && vm.AutoStartActionText == "关闭开机自启", "Starting 应提供显式关闭按钮");
            Check(vm.AutoStartStatusTitle == "服务已安装，正在启动" && !vm.AutoStartHasError, $"Starting 标题/结果条错误: {vm.AutoStartStatusTitle}");

            fake.ReadStatus = Status(AutostartState.NeedsAttention, "服务需要关注",
                "SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem · 运行状态：STANDBY（被本机用户会话占用跨会话锁）；请退出本地监听或重启应用后自动接管");
            await vm.RefreshAutoStartAsync().ConfigureAwait(true);
            Check(vm.AutoStartStatusTitle == "服务待命 · 需要关注", $"STANDBY 标题错误: {vm.AutoStartStatusTitle}");
            Check(!vm.AutoStartCanToggle && vm.AutoStartCommandCanExecute && vm.AutoStartActionText == "关闭开机自启",
                "STANDBY 开关应禁用且提供显式关闭按钮");

            fake.ReadStatus = Status(AutostartState.Unknown, "状态未知（查询服务失败）", "Win32=5");
            await vm.RefreshAutoStartAsync().ConfigureAwait(true);
            Check(vm.AutoStartState == AutostartState.Unknown && !vm.AutoStartCanToggle, "Unknown 应禁用开关");
            Check(!vm.AutoStartCommandCanExecute, "Unknown 不应允许执行开启/关闭");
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
            Check(vm.SasDisabledReason == "未连接", $"未连接禁用原因错误: {vm.SasDisabledReason}");
            Check(vm.SasButtonTooltip.Contains("连接建立后"), $"未连接提示错误: {vm.SasButtonTooltip}");
            Check(!vm.IsDesktopActive && !vm.IsSecureDesktop && vm.InputAvailable && vm.LoginInputText == "可输入",
                "未收到桌面状态时应采用安全默认派生值");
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
