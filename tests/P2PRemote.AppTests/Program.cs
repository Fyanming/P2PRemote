using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.ViewModels;
using P2PRemote.App.Views;
using P2PRemote.Session;
using P2PRemote.Session.Auth;

namespace P2PRemote.AppTests;

/// <summary>
/// Windows 端（无交互桌面可运行）首帧等待 UI 适配层与覆盖窗口契约测试：
/// 状态→文案/命令映射、慢网/超时/淡出保内容、无伪造百分比、Token 颜色、无障碍属性、精简动效与布局尺寸。
/// 只实例化并离屏测量，不显示窗口、不建立网络连接。
/// </summary>
internal static class Program
{
    private static int _failed;
    private static readonly List<string> Failures = new();

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        LoadResources(app);

        Run("状态映射与命令门控", TestStateMappingAndCommands);
        Run("慢网文案/路径/继续等待/标题", TestSlowHintAndTexts);
        Run("耗时格式化与按秒通知", TestElapsedFormattingAndNotification);
        Run("无伪造进度/百分比/ETA", TestNoFakeProgress);
        Run("覆盖层资源/Token/无障碍/混合布局", TestOverlayContract);
        Run("覆盖层外部关闭转发判定（FFW-01）", TestOverlayCloseStatic);
        Run("壁纸异步加载与跨账号隐私", TestWallpaperPrivacy);
        Run("静态顶栏路径映射（FFW-09）", TestStaticResolveConnectionType);
        Run("流程线程亲和性（清理门竞争时后台线程停止计时器/标量通知）", TestBackgroundThreadAffinity);
        Run("覆盖层真实 Closing 转发（FFW-01/M2，离屏窗口）", TestOverlayCloseLifecycle);
        Run("RemoteWindow 覆盖层跟随/最小化/Fading/重建（FFW-01/02，离屏）", TestRemoteWindowOverlayLifecycle);
        Run("远控顶栏命中/热区/视频布局稳定/原生子窗口命中回归（v0.2.2）", TestRemoteWindowFixRegression);
        Run("登录/注册密码框双向绑定、占位、显隐与一致性校验", TestLoginPasswordBoxes);
        Run("设备页本机密码与跨账号临时密码框绑定、占位、显隐", TestDevicePasswordBoxes);
        Run("输入框模板单次 Padding 与设备码连接按钮布局", TestInputPaddingAndAssistButtonLayout);
        Run("主窗口紧凑尺寸/DPI 位置记忆换算与持久化", TestMainWindowPlacement);
        Run("主窗口紧凑尺寸下登录/设备/设置/被控页布局", TestCompactWindowLayouts);
        RunSync("开机自启：首帧等待桌面等待态映射（等待登录/切换/恢复）", AutostartUiTests.TestFirstFrameWaitDesktopMapping);
        RunAsync("开机自启：设置开关真实回读/UAC 取消/失败回退", AutostartUiTests.TestSettingsAutoStartReadback);
        RunSync("开机自启：控制端 Ctrl+Alt+Del 能力门控", AutostartUiTests.TestRemoteSasCapabilityGate);

        Console.WriteLine();
        if (_failed == 0)
        {
            Console.WriteLine("APP_TESTS PASS");
            return 0;
        }
        Console.WriteLine($"APP_TESTS FAIL ({_failed}):");
        foreach (string f in Failures)
        {
            Console.WriteLine("  - " + f);
        }
        return 1;
    }

    private static void LoadResources(Application app)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/P2PRemote.App;component/Resources/Tokens.xaml"),
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/P2PRemote.App;component/Resources/Icons.xaml"),
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/P2PRemote.App;component/Resources/Controls.xaml"),
        });
        app.Resources["BoolToVis"] = new BoolToVisibilityConverter();
        app.Resources["InvBoolToVis"] = new BoolToVisibilityConverter { Invert = true };
        app.Resources["InverseBool"] = new InverseBoolConverter();
        app.Resources["NullOrEmptyToVis"] = new NullOrEmptyToVisibilityConverter();
        app.Resources["NotNullToVis"] = new NullOrEmptyToVisibilityConverter { Invert = true };
        app.Resources["StringEquals"] = new StringEqualsToBoolConverter();
        app.Resources["StringEqualsToVis"] = new StringEqualsToVisibilityConverter();
        app.Resources["IntEquals"] = new IntEqualsToBoolConverter();
        app.Resources["NumberEquals"] = new NumberEqualsToBoolConverter();
        app.Resources["EnumEquals"] = new EnumEqualsToBoolConverter();
    }

    private static void RunSync(string name, Action test) => Run(name, test);

    private static void RunAsync(string name, Func<Task> test)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            test().GetAwaiter().GetResult();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add($"{name}: {ex.Message}");
            Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex}");
        }
    }

    private static void Run(string name, Action test)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            test();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add($"{name}: {ex.Message}");
            Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static FirstFrameWaitSnapshot Snap(
        FirstFrameWaitState state,
        ConnectionStage stage = ConnectionStage.Preparing,
        ConnectionPath candidate = ConnectionPath.Unknown,
        ConnectionPath? confirmed = null,
        double seconds = 0,
        bool slow = false,
        bool ack = false,
        string detail = "正在准备连接…")
        => new(state, stage, candidate, confirmed, detail, TimeSpan.FromSeconds(seconds), slow, ack, null, null, null);

    private static FirstFrameWaitViewModel NewVm(
        string? wallpaper = null,
        Action? continueWaiting = null,
        Func<Task>? retry = null,
        Action? cancel = null,
        bool reducedMotion = true,
        Func<bool>? canRetry = null)
        => new(
            "设备 4321",
            "987 654 321",
            "设",
            wallpaper,
            continueWaiting ?? (() => { }),
            retry ?? (() => Task.CompletedTask),
            cancel ?? (() => { }),
            canRetry,
            reducedMotion: reducedMotion);

    private static void TestStateMappingAndCommands()
    {
        int cancelCount = 0;
        var vm = NewVm(cancel: () => cancelCount++);
        Check(!vm.IsVisible && !vm.IsTimedOut && !vm.IsFading && !vm.IsStreaming, "Idle 不应可见");
        Check(vm.CancelCommand.CanExecute(null) == false, "Idle 取消应不可用");
        Check(vm.ContinueWaitingCommand.CanExecute(null) == false && vm.RetryCommand.CanExecute(null) == false, "Idle 继续/重试应不可用");
        Check(vm.WindowTitle == "连接中 · P2PRemote", $"Idle 标题错误: {vm.WindowTitle}");

        vm.Apply(1, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null, 1.2, false, false, "正在发现局域网设备…"));
        Check(vm.IsVisible && vm.ShowWaitingPanel && !vm.ShowTimeoutPanel, "Connecting 应显示等待面板");
        Check(vm.StageText == "当前阶段：直连" && vm.PathText == "LAN Direct · 连接中", $"Connecting 阶段/路径错误: {vm.StageText} / {vm.PathText}");
        Check(vm.DetailText == "正在发现局域网设备…", "Connecting 详情错误");
        Check(vm.CancelCommand.CanExecute(null) && !vm.ContinueWaitingCommand.CanExecute(null) && !vm.RetryCommand.CanExecute(null), "Connecting 命令门控错误");
        Check(vm.WindowTitle == "连接中 · P2PRemote", $"Connecting 标题错误: {vm.WindowTitle}");
        vm.CancelCommand.Execute(null);
        Check(cancelCount == 1, "Connecting 取消应触发回调");

        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 3, false, false, "连接已建立，等待被控端响应…"));
        Check(vm.PathText == "Relay" && vm.StageText == "当前阶段：等待首帧", "WaitingFirstFrame 路径/阶段错误");
        Check(vm.WindowTitle == "等待首帧 · 设备 4321", $"WaitingFirstFrame 标题错误: {vm.WindowTitle}");
        Check(vm.CancelCommand.CanExecute(null), "WaitingFirstFrame 取消应可用");

        vm.Apply(1, Snap(FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16, true, false, "已收到被控端信息，等待视频首帧…"));
        Check(vm.ShowTimeoutPanel && !vm.ShowWaitingPanel && vm.IsTimedOut, "TimedOut 应显示超时面板");
        Check(vm.ContinueWaitingCommand.CanExecute(null) && vm.RetryCommand.CanExecute(null) && vm.CancelCommand.CanExecute(null), "TimedOut 命令应可用");
        Check(vm.WindowTitle == "等待首帧超时 · 设备 4321", $"TimedOut 标题错误: {vm.WindowTitle}");
        Check(vm.TimeoutSummaryText.Contains("当前阶段：等待首帧") && vm.TimeoutSummaryText.Contains("Relay") && vm.TimeoutSummaryText.Contains("已等待 00:16"),
            $"超时摘要错误: {vm.TimeoutSummaryText}");

        vm.SetRetrying(true);
        Check(vm.IsRetrying && !vm.ContinueWaitingCommand.CanExecute(null) && !vm.RetryCommand.CanExecute(null), "重试中应禁用继续等待/断开重试");
        Check(vm.CancelCommand.CanExecute(null), "重试清理期间取消仍应可用");
        vm.SetRetrying(false);
        Check(vm.RetryCommand.CanExecute(null), "重试结束后重试命令应恢复");

        // Retry canRetry 注入 false 时应禁用
        var noRetry = NewVm(canRetry: () => false);
        noRetry.Apply(2, Snap(FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16, true, false));
        Check(!noRetry.RetryCommand.CanExecute(null), "canRetry=false 时应禁用断开重试");

        // Fading 不可取消（M2）
        vm.Apply(1, Snap(FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16, true, false));
        vm.Apply(1, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16.2, true, false));
        Check(vm.IsFading && vm.IsVisible && !vm.CancelCommand.CanExecute(null) && !vm.ContinueWaitingCommand.CanExecute(null) && !vm.RetryCommand.CanExecute(null),
            "Fading 应不可取消/继续/重试（M2）");
        Check(vm.WindowTitle == "等待首帧超时 · 设备 4321", $"超时进入 Fading 标题应保持超时态: {vm.WindowTitle}");

        vm.Apply(1, Snap(FirstFrameWaitState.Streaming, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16.5, true, false));
        Check(!vm.IsVisible && vm.IsStreaming && !vm.CancelCommand.CanExecute(null), "Streaming 应隐藏并禁用取消");

        vm.Apply(1, Snap(FirstFrameWaitState.Failed, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 17, true, false));
        Check(!vm.IsVisible && !vm.CancelCommand.CanExecute(null), "Failed 应隐藏等待层并禁用取消（由错误卡片提供操作）");
        Check(vm.WindowTitle == "连接失败 · 设备 4321", $"Failed 标题错误: {vm.WindowTitle}");

        vm.Apply(1, Snap(FirstFrameWaitState.Cancelled));
        Check(!vm.IsVisible && vm.WindowTitle == "已取消 · 设备 4321", "Cancelled 标题/可见性错误");
    }

    private static void TestSlowHintAndTexts()
    {
        var vm = NewVm();
        // <8s 无慢网
        vm.Apply(1, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null, 7.9, false, false));
        Check(!vm.ShowSlowHint, "7.9s 不应显示慢网提示");

        // 8s 连接阶段慢网（直连）
        vm.Apply(1, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null, 8, true, false));
        Check(vm.ShowSlowHint && vm.SlowHintTitle == "网络较慢，仍在建立连接…" && vm.SlowHintSubtitle == "可继续等待，或取消后重试",
            $"连接阶段慢网文案错误: {vm.SlowHintTitle} / {vm.SlowHintSubtitle}");

        // 等待首帧：Relay / WAN Direct / LAN Direct / Unknown 副文分支（S1）
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 8.1, true, false));
        Check(vm.SlowHintTitle == "网络较慢，仍在等待首帧…" && vm.SlowHintSubtitle == "中继转发大帧传输可能需要更久",
            $"Relay 慢网文案错误: {vm.SlowHintTitle} / {vm.SlowHintSubtitle}");
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.WanDirect, ConnectionPath.WanDirect, 8.2, true, false));
        Check(vm.SlowHintSubtitle == "大帧编码与传输可能需要更久", $"WAN Direct 慢网副文错误: {vm.SlowHintSubtitle}");
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.LanDirect, ConnectionPath.LanDirect, 8.3, true, false));
        Check(vm.SlowHintSubtitle == "大帧编码与传输可能需要更久", $"LAN Direct 慢网副文错误: {vm.SlowHintSubtitle}");

        // 继续等待（S2）：ack 后文案切换，慢网保留
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 20, true, true));
        Check(vm.ShowSlowHint && vm.SlowHintTitle == "仍在等待首帧，网络较慢…" && vm.SlowHintSubtitle == "已确认继续等待，本实例不再自动超时",
            $"继续等待慢网文案错误: {vm.SlowHintTitle} / {vm.SlowHintSubtitle}");

        // 继续等待但未连接：标题应为建立连接
        vm.Apply(1, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Punching, ConnectionPath.Unknown, null, 20, true, true));
        Check(vm.SlowHintTitle == "仍在建立连接，网络较慢…" && vm.SlowHintSubtitle == "可继续等待，或取消后重试",
            $"未连接继续等待慢网文案错误: {vm.SlowHintTitle} / {vm.SlowHintSubtitle}");
        Check(vm.PathText == "链路选择中", $"未知候选路径应显示链路选择中: {vm.PathText}");

        // Fading 保慢网（FFW-05）：等待面板保留最后一帧内容
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 9, true, false));
        Check(vm.ShowSlowHint, "Fading 前应显示慢网提示");
        vm.Apply(1, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 9.2, true, false));
        Check(vm.ShowSlowHint && vm.ShowWaitingPanel && !vm.ShowTimeoutPanel, "Fading 应保留慢网提示与等待面板（FFW-05）");

        // Fading 保超时面板
        vm.Apply(1, Snap(FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16, true, false));
        vm.Apply(1, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16.2, true, false));
        Check(vm.ShowTimeoutPanel && !vm.ShowSlowHint && !vm.ShowWaitingPanel, "超时进入 Fading 应保留超时面板且隐藏慢网/等待面板");

        // 新尝试状态变化后 Fading 保内容标记复位
        vm.Apply(2, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Preparing, ConnectionPath.Unknown, null, 0, false, false));
        Check(!vm.ShowSlowHint && vm.ShowWaitingPanel && vm.AttemptId == 2, "新尝试应复位慢网/超时保留标记");
        // 新尝试直接 Fading（非慢网）不应带出旧慢网提示
        vm.Apply(3, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 1, false, false));
        Check(!vm.ShowSlowHint && !vm.ShowTimeoutPanel, "非慢网进入 Fading 不应显示慢网提示");

        // 路径展示三态
        vm.Apply(4, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null, 1, false, false));
        Check(vm.PathText == "LAN Direct · 连接中", "候选 LAN 路径错误");
        vm.Apply(4, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.WanDirect, null, 1, false, false));
        Check(vm.PathText == "WAN Direct · 连接中", "候选 WAN 路径错误");
        vm.Apply(4, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Relay, ConnectionPath.Relay, null, 1, false, false));
        Check(vm.PathText == "Relay · 连接中", "候选 Relay 路径错误");
        vm.Apply(4, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Punching, ConnectionPath.Unknown, null, 1, false, false));
        Check(vm.PathText == "链路选择中", "未知路径错误");
        vm.Apply(4, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.WanDirect, ConnectionPath.WanDirect, 1, false, false));
        Check(vm.PathText == "WAN Direct", "确认路径错误");

        // 阶段文案（四主阶段 + 连接中占位）
        foreach ((ConnectionStage stage, string expected) in new[]
        {
            (ConnectionStage.Preparing, "当前阶段：连接中"),
            (ConnectionStage.Punching, "当前阶段：打洞"),
            (ConnectionStage.Direct, "当前阶段：直连"),
            (ConnectionStage.Relay, "当前阶段：中继"),
            (ConnectionStage.WaitingFirstFrame, "当前阶段：等待首帧"),
        })
        {
            vm.Apply(5, Snap(FirstFrameWaitState.WaitingFirstFrame, stage, ConnectionPath.Relay, ConnectionPath.Relay, 1, false, false));
            Check(vm.StageText == expected, $"阶段文案错误: {stage} -> {vm.StageText}");
        }
    }

    private static void TestElapsedFormattingAndNotification()
    {
        Check(FirstFrameWaitViewModel.FormatElapsed(TimeSpan.Zero) == "00:00", "00:00 格式错误");
        Check(FirstFrameWaitViewModel.FormatElapsed(TimeSpan.FromSeconds(59.9)) == "00:59", "00:59 格式错误");
        Check(FirstFrameWaitViewModel.FormatElapsed(TimeSpan.FromSeconds(61)) == "01:01", "01:01 格式错误");
        Check(FirstFrameWaitViewModel.FormatElapsed(TimeSpan.FromSeconds(3661)) == "01:01:01", "hh:mm:ss 格式错误");
        Check(FirstFrameWaitViewModel.FormatElapsed(TimeSpan.FromSeconds(-5)) == "00:00", "负耗时钳制错误");

        var vm = NewVm();
        var elapsedNotifications = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FirstFrameWaitViewModel.ElapsedText))
            {
                elapsedNotifications.Add(vm.ElapsedText);
            }
        };
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 9.0, true, false));
        elapsedNotifications.Clear();
        foreach (double t in new[] { 9.2, 9.4, 9.6, 9.8 })
        {
            vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, t, true, false));
        }
        Check(elapsedNotifications.Count == 0, $"同一秒内 200ms tick 不应触发 ElapsedText 通知（S6），实际 {elapsedNotifications.Count} 次");
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 10.0, true, false));
        Check(elapsedNotifications.Count == 1 && vm.ElapsedText == "已等待 00:10", "跨秒应恰好通知一次 ElapsedText");
    }

    private static void TestNoFakeProgress()
    {
        var vm = NewVm();
        // 遍历所有状态检查对外可见文案
        var snapshots = new[]
        {
            Snap(FirstFrameWaitState.Connecting, ConnectionStage.Punching, ConnectionPath.Unknown, null, 12, true, false, "正在打洞探测…"),
            Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 12, true, false, "已收到被控端信息，等待视频首帧…"),
            Snap(FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 18, true, false, "已收到被控端信息，等待视频首帧…"),
            Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 18.2, true, false, "已收到被控端信息，等待视频首帧…"),
        };
        foreach (var snap in snapshots)
        {
            vm.Apply(1, snap);
            foreach (string text in new[]
            {
                vm.StageText, vm.DetailText, vm.PathText, vm.ElapsedText, vm.TimeoutSummaryText,
                vm.SlowHintTitle, vm.SlowHintSubtitle, vm.WindowTitle, vm.HostInfoText,
            })
            {
                Check(!text.Contains('%') && !text.Contains("ETA", StringComparison.OrdinalIgnoreCase)
                    && !text.Contains("预计") && !text.Contains("剩余"),
                    $"等待文案出现伪造进度/百分比/ETA: {text}");
            }
        }
        vm.SetHostInfo("编码器：AMDh264Encoder · 硬件 · 2560×1600");
        Check(vm.HostInfoText.Contains("AMDh264Encoder") && !vm.HostInfoText.Contains('%'), "hello 编码器信息错误");
    }

    private static void TestOverlayContract()
    {
        var vm = NewVm(reducedMotion: true);
        var overlay = new FirstFrameWaitOverlayWindow { DataContext = vm };
        Check(overlay.ShowActivated == false && overlay.ShowInTaskbar == false, "覆盖窗口不应抢初始焦点/出现在任务栏");
        Check(overlay.AllowsTransparency, "覆盖窗口应允许透明以承载淡出");
        var cancelBtn = (Button?)overlay.FindName("CancelButton");
        var continueBtn = (Button?)overlay.FindName("ContinueButton");
        var retryBtn = (Button?)overlay.FindName("RetryButton");
        var stageText = (TextBlock?)overlay.FindName("StageTextBlock");
        var slowText = (TextBlock?)overlay.FindName("SlowHintTitleText");
        var timeoutText = (TextBlock?)overlay.FindName("TimeoutTitleText");
        Check(cancelBtn is not null && continueBtn is not null && retryBtn is not null && stageText is not null && slowText is not null && timeoutText is not null,
            "覆盖层关键控件缺失");

        // 无障碍：按钮名称 + LiveRegion Polite（M5）
        Check(AutomationProperties.GetName(cancelBtn!) == "取消连接并返回设备列表", "取消按钮无障碍名称错误");
        Check(AutomationProperties.GetName(continueBtn!) == "继续等待首帧", "继续按钮无障碍名称错误");
        Check(AutomationProperties.GetName(retryBtn!) == "断开并重试连接", "断开重试按钮无障碍名称错误");
        Check(AutomationProperties.GetLiveSetting(stageText!) == AutomationLiveSetting.Polite, "阶段文字缺少 LiveSetting=Polite");
        Check(AutomationProperties.GetLiveSetting(slowText!) == AutomationLiveSetting.Polite, "慢网标题缺少 LiveSetting=Polite");
        Check(AutomationProperties.GetLiveSetting(timeoutText!) == AutomationLiveSetting.Polite, "超时标题缺少 LiveSetting=Polite");

        // 颜色/对比度 Token（M4/S3）
        Check(IsColor(stageText!.Foreground, 0x0B55CC), $"阶段文字应为 Brand700 #0B55CC，实际 {stageText.Foreground}");
        Check(IsColor(TryFindResource(overlay, "Brush.Brand500"), 0x3A7BFC), "Brand500 应为 #3A7BFC");
        Check(IsColor(TryFindResource(overlay, "Brush.WarnInk"), 0xB27B00), "WarnInk 应为 #B27B00");
        Check(IsColor(TryFindResource(overlay, "Brush.Online"), 0x2ED63B), "Online 应为 #2ED63B");
        Check(IsColor(TryFindResource(overlay, "Brush.Ink800"), 0x242424), "Ink800 应为 #242424");

        // 等待态：布局、卡片规格、按钮样式/高度、旋转色、无进度条/百分比
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 9, true, false, "已收到被控端信息，等待视频首帧…"));
        Measure(overlay, 1280, 752);
        var texts = Collect<TextBlock>(overlay);
        Check(overlay.Title == "等待首帧 · 设备 4321", $"覆盖层标题应随状态更新: '{overlay.Title}'");
        Check(texts.All(t => !t.Text.Contains('%') && !t.Text.Contains("ETA", StringComparison.OrdinalIgnoreCase)), "覆盖层文案出现百分比/ETA");
        Check(Collect<ProgressBar>(overlay).Count == 0, "覆盖层不得包含进度条");
        var card = Collect<Border>(overlay).FirstOrDefault(b => Math.Abs(b.Width - 456) < 0.1 && b.CornerRadius.TopLeft == 20);
        Check(card is not null, "卡片应为 456 宽 / 圆角 20");
        Check(cancelBtn!.Height == 38 && continueBtn!.Height == 40 && retryBtn!.Height == 40, "按钮高度错误");
        var cancelBg = cancelBtn!.Background as SolidColorBrush;
        var continueBg = continueBtn!.Background as SolidColorBrush;
        Check(cancelBg is not null && cancelBg.Color == Colors.White, "取消按钮应为 BtnSecondary 白底");
        Check(continueBg is not null && IsColor(continueBtn!.Background, 0x242424), $"继续等待应为 BtnInk #242424，实际 {continueBtn.Background}");
        Check(IsColor(retryBtn!.Background, 0xFFFFFF) || retryBtn.Background is null, "断开重试应为 BtnSecondary");
        bool spinnerBrand = Collect<Ellipse>(overlay).Any(e => IsColor(e.Stroke, 0x3A7BFC) && Math.Abs(e.StrokeThickness - 2.5) < 0.01);
        Check(spinnerBrand, "旋转指示弧应为 2.5 厚 Brand500 #3A7BFC");
        // 慢网提示在 ReducedMotion 下直接可见且完全不透明（M3）
        var slowBorder = Collect<Border>(overlay).FirstOrDefault(b => IsColor(b.Background, 0xFFF6DE));
        Check(slowBorder is not null && slowBorder.Visibility == Visibility.Visible && Math.Abs(slowBorder.Opacity - 1) < 0.01,
            $"减少动效下慢网提示应直接可见/不透明: {slowBorder?.Visibility}/{slowBorder?.Opacity}");
        Check(Collect<Path>(overlay).Any(p => IsColor(p.Stroke, 0xB27B00)), "慢网警告图标应使用 WarnInk #B27B00");
        Check(cancelBtn.Command is not null && cancelBtn.Command.CanExecute(null), "等待态取消按钮应可执行");
        Check(!IsEffectivelyVisible(continueBtn!) && !IsEffectivelyVisible(retryBtn!), "等待态不应显示超时按钮");
        Check(IsEffectivelyVisible(cancelBtn!), "等待态取消按钮应可见: " + DescribeVisibilityChain(cancelBtn!));

        // 超时态：超时面板显示、等待面板折叠、按钮可见、摘要与耗时
        vm.Apply(1, Snap(FirstFrameWaitState.TimedOut, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 16, true, false, "已收到被控端信息，等待视频首帧…"));
        Measure(overlay, 920, 512);
        var timeoutTexts = Collect<TextBlock>(overlay);
        Check(timeoutTexts.Any(t => t.Text == "等待首帧超时" && IsEffectivelyVisible(t)), "超时标题应可见");
        Check(timeoutTexts.Any(t => t.Text.Contains("已等待 15 秒仍未收到视频画面")), "超时正文缺失");
        Check(timeoutTexts.Any(t => t.Text.Contains("当前阶段：等待首帧") && t.Text.Contains("Relay") && t.Text.Contains("已等待 00:16")), "超时摘要未显示真实阶段/路径/耗时");
        Check(IsEffectivelyVisible(continueBtn) && IsEffectivelyVisible(retryBtn) && !IsEffectivelyVisible(cancelBtn), "超时态按钮显隐错误");
        Check(continueBtn.Command?.CanExecute(null) == true && retryBtn.Command?.CanExecute(null) == true, "超时态继续等待/断开重试应可执行");
        Check(Collect<ProgressBar>(overlay).Count == 0 && Collect<TextBlock>(overlay).All(t => !t.Text.Contains('%')), "超时态不得出现进度条/百分比");
        // 920x512 最小窗口下卡片不溢出
        var timeoutCard = Collect<Border>(overlay).FirstOrDefault(b => Math.Abs(b.Width - 456) < 0.1 && b.CornerRadius.TopLeft == 20);
        Check(timeoutCard is not null && timeoutCard.ActualHeight > 0 && timeoutCard.ActualHeight <= 512,
            $"920×512 下卡片不应溢出: {timeoutCard?.ActualHeight}");

        // Fading 保慢网：应用 Fading 后慢网与取消行保持不跳动（结构不变）
        vm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.WanDirect, ConnectionPath.WanDirect, 9, true, false, "已收到被控端信息，等待视频首帧…"));
        Measure(overlay, 1280, 752);
        double slowHeightBefore = slowBorder!.ActualHeight;
        vm.Apply(1, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.WanDirect, ConnectionPath.WanDirect, 9.2, true, false, "已收到被控端信息，等待视频首帧…"));
        Measure(overlay, 1280, 752);
        Check(slowBorder.Visibility == Visibility.Visible && Math.Abs(slowBorder.ActualHeight - slowHeightBefore) < 0.1,
            "Fading 期间慢网提示应保持可见且高度不跳变（FFW-05）");
        Check(!cancelBtn.Command!.CanExecute(null), "Fading 取消按钮应禁用（M2）");
    }

    private static void TestOverlayCloseStatic()
    {
        var method = typeof(FirstFrameWaitOverlayWindow).GetMethod(
            "ShouldForwardOverlayClose",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            ?? throw new Exception("未找到 ShouldForwardOverlayClose");
        bool Forward(bool allowClose, bool closed, bool shuttingDown, bool ownerLoaded)
            => (bool)(method.Invoke(null, new object[] { allowClose, closed, shuttingDown, ownerLoaded }) ?? false);
        Check(Forward(false, false, false, true), "正常外部关闭应转发给 owner");
        Check(!Forward(true, false, false, true), "owner 主动关闭（AllowClose）不应转发");
        Check(!Forward(false, true, false, true), "已关闭覆盖层不应再转发");
        Check(!Forward(false, false, true, true), "应用关闭中不应转发");
        Check(!Forward(false, false, false, false), "owner 未加载不应转发");
    }

    private static void TestWallpaperPrivacy()
    {
        // 跨账号/无壁纸：不加载、不显示
        var assist = NewVm(wallpaper: null);
        Check(!assist.HasWallpaper && assist.WallpaperSource is null, "无壁纸（含跨账号）不得展示壁纸");
        // 同账号壁纸：后台异步解码后可用
        const string uri = "pack://application:,,,/P2PRemote.App;component/Assets/Wallpapers/wallpaper-home.jpg";
        var normal = NewVm(wallpaper: uri);
        bool loaded = WaitFor(() => normal.HasWallpaper && normal.WallpaperSource is not null, 5000);
        Check(loaded, "同账号壁纸未能后台解码加载（或加载失败回退渐变）");
        Check(assist.WallpaperSource is null, "跨账号 VM 不应被同账号壁纸缓存污染");
    }

    private static void TestStaticResolveConnectionType()
    {
        var method = typeof(RemoteViewModel).GetMethod(
            "ResolveConnectionTypeText",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            ?? throw new Exception("未找到 ResolveConnectionTypeText");
        string Resolve(FirstFrameWaitSnapshot snap) => (string)(method.Invoke(null, new object[] { snap }) ?? string.Empty);
        Check(Resolve(Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null, 1))
            == "LAN Direct · 连接中", "候选 LAN 顶栏文案错误");
        Check(Resolve(Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.WanDirect, null, 1))
            == "WAN Direct · 连接中", "候选 WAN 顶栏文案错误");
        Check(Resolve(Snap(FirstFrameWaitState.Connecting, ConnectionStage.Relay, ConnectionPath.Relay, null, 1))
            == "Relay · 连接中", "候选 Relay 顶栏文案错误");
        Check(Resolve(Snap(FirstFrameWaitState.Connecting, ConnectionStage.Punching, ConnectionPath.Unknown, null, 1))
            == "链路选择中", "未知候选顶栏文案错误");
        Check(Resolve(Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 1))
            == "Relay", "确认路径顶栏文案错误");
    }

    private static void TestBackgroundThreadAffinity()
    {
        // 覆盖 FFW-03 清理串行门竞争时 CleanupSessionCoreAsync 可能在后台线程调用 DispatcherTimer.Stop 与 NotifyInputState 的场景。
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Start();
        Exception? timerError = null;
        Task.Run(() =>
        {
            try
            {
                timer.Stop();
                timer.Start();
                timer.Stop();
            }
            catch (Exception ex)
            {
                timerError = ex;
            }
        }).Wait();
        Check(timerError is null, $"后台线程启停 DispatcherTimer 抛异常: {timerError?.GetType().Name}: {timerError?.Message}");

        var source = new NotifySource();
        var block = new TextBlock();
        block.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(NotifySource.Value)) { Source = source });
        Exception? dispatcherError = null;
        Application.Current!.DispatcherUnhandledException += (_, e) =>
        {
            dispatcherError ??= e.Exception;
            e.Handled = true;
        };
        Exception? notifyError = null;
        Task.Run(() =>
        {
            try
            {
                source.Value = "后台值";
            }
            catch (Exception ex)
            {
                notifyError = ex;
            }
        }).Wait();
        Pump();
        Check(notifyError is null, $"后台线程 PropertyChanged 抛异常: {notifyError?.GetType().Name}: {notifyError?.Message}");
        Check(dispatcherError is null, $"后台 PropertyChanged 导致 Dispatcher 异常: {dispatcherError?.GetType().Name}: {dispatcherError?.Message}");
        Check(block.Text == "后台值", $"后台线程 PropertyChanged 未更新绑定: '{block.Text}'");
    }

    private static void TestOverlayCloseLifecycle()
    {
        // 等待态：覆盖层被外部关闭（Alt+F4 最终走 Close→Closing）应转发主窗口取消语义，而不是只关掉覆盖层。
        int cancelCalls = 0;
        Window? owner = null;
        FirstFrameWaitOverlayWindow? overlay = null;
        owner = new Window
        {
            Width = 320,
            Height = 240,
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        owner.Closing += (_, _) =>
        {
            if (overlay is not null)
            {
                overlay.AllowClose = true; // 模拟 RemoteWindow.OnWindowClosing
            }
        };
        owner.Show();
        Pump();
        var waitVm = NewVm(cancel: () =>
        {
            cancelCalls++;
            owner.Close();
        }, reducedMotion: true);
        waitVm.Apply(1, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 3, false, false));
        overlay = new FirstFrameWaitOverlayWindow
        {
            Owner = owner,
            DataContext = waitVm,
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -4000,
            Top = -4000,
            Width = 320,
            Height = 240,
        };
        overlay.Show();
        Pump();
        Check(overlay.IsLoaded && !overlay.IsClosed, "覆盖层应已显示");
        overlay.Close();
        Pump();
        Check(cancelCalls == 1, $"等待态外部关闭应转发取消命令一次，实际 {cancelCalls}");
        Check(!owner.IsVisible && owner.IsLoaded == false, "取消回调后主窗口应关闭");
        Check(overlay.IsClosed, "覆盖层应随主窗口关闭");

        // Fading：取消命令禁用；外部关闭不得走取消回调，但必须关闭主窗口且覆盖层不残留（FFW-01/M2）。
        int cancelCalls2 = 0;
        Window? owner2 = null;
        FirstFrameWaitOverlayWindow? overlay2 = null;
        owner2 = new Window
        {
            Width = 320,
            Height = 240,
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        owner2.Closing += (_, _) =>
        {
            if (overlay2 is not null)
            {
                overlay2.AllowClose = true;
            }
        };
        owner2.Show();
        Pump();
        var fadeVm = NewVm(cancel: () => cancelCalls2++, reducedMotion: true);
        fadeVm.Apply(2, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 4, false, false));
        overlay2 = new FirstFrameWaitOverlayWindow
        {
            Owner = owner2,
            DataContext = fadeVm,
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -4000,
            Top = -4000,
            Width = 320,
            Height = 240,
        };
        overlay2.Show();
        Pump();
        overlay2.Close();
        Pump();
        Check(cancelCalls2 == 0, "Fading 外部关闭不应执行取消命令");
        Check(!owner2.IsVisible && owner2.IsLoaded == false, "Fading 外部关闭应关闭主窗口（窗口关闭按钮语义）");
        Check(overlay2.IsClosed, "Fading 覆盖层应关闭");

        // owner 主动关闭（AllowClose=true）：覆盖层直接关闭，不再转发。
        int cancelCalls3 = 0;
        var owner3 = new Window
        {
            Width = 320,
            Height = 240,
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        owner3.Show();
        Pump();
        var vm3 = NewVm(cancel: () => cancelCalls3++, reducedMotion: true);
        vm3.Apply(3, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 3, false, false));
        var overlay3 = new FirstFrameWaitOverlayWindow
        {
            Owner = owner3,
            DataContext = vm3,
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -4000,
            Top = -4000,
            Width = 320,
            Height = 240,
        };
        overlay3.Show();
        Pump();
        overlay3.AllowClose = true;
        overlay3.Close();
        Pump();
        Check(cancelCalls3 == 0 && overlay3.IsClosed && owner3.IsVisible, "AllowClose=true 时覆盖层应独立关闭且不转发");
        owner3.Close();
        Pump();
    }

    private static void TestRemoteWindowOverlayLifecycle()
    {
        var store = new P2PRemote.App.Services.SessionStore();
        var settings = new P2PRemote.App.Services.SettingsService(store);
        var auth = new P2PRemote.App.Services.AuthService(store);
        var toast = new P2PRemote.App.Services.ToastService();
        var target = new P2PRemote.App.Models.DeviceModel
        {
            DeviceId = "987654321",
            IsLocal = false,
            DisplayName = "设备 4321",
            SpecText = "设备码 987 654 321",
            SecondaryText = "同账号设备",
            Presence = P2PRemote.App.Models.DevicePresence.Unknown,
            WallpaperKey = "home",
        };
        target.ApplyWallpaper(true);
        var vm = new RemoteViewModel(
            new RemoteRequest { Device = target, IsViewOnly = false, IsAssist = false },
            auth,
            settings,
            toast)
        {
            SuppressAutoStart = true,
        };
        var window = new RemoteWindow
        {
            DataContext = vm,
            Left = -4000,
            Top = -4000,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            window.Show();
            Pump();
            var root = (FrameworkElement?)window.FindName("Root");
            var videoArea = (FrameworkElement?)window.FindName("VideoArea");
            Check(root is not null && videoArea is not null && videoArea.ActualWidth > 100 && videoArea.ActualHeight > 100,
                $"视频区布局异常: {videoArea?.ActualWidth}x{videoArea?.ActualHeight}");
            Check(OwnedOverlays(window).Count == 0, "Idle 时不应创建等待覆盖层");

            // 进入等待：立即创建覆盖层并覆盖顶栏以下可见区域，不抢焦点。
            vm.Wait.Apply(1, Snap(FirstFrameWaitState.Connecting, ConnectionStage.Direct, ConnectionPath.LanDirect, null, 1, false, false, "正在发现局域网设备…"));
            Pump();
            var overlays = OwnedOverlays(window);
            Check(overlays.Count == 1 && overlays[0].IsVisible && !overlays[0].IsClosed, "等待态应显示唯一覆盖层");
            FirstFrameWaitOverlayWindow overlay = overlays[0];
            Check(overlay.ShowActivated == false && overlay.Owner == window, "覆盖层应为 owned 且不抢初始激活");
            Check(Math.Abs(overlay.Width - root!.ActualWidth) < 1 && Math.Abs(overlay.Height - (root.ActualHeight - 48)) < 1,
                $"覆盖层尺寸应匹配顶栏以下区域: overlay={overlay.Width}x{overlay.Height} root={root.ActualWidth}x{root.ActualHeight}");

            // 尺寸变化跟随（不重触发新等待层）
            window.Width = 1000;
            window.Height = 640;
            Pump();
            Check(Math.Abs(overlay.Width - root.ActualWidth) < 1 && Math.Abs(overlay.Height - (root.ActualHeight - 48)) < 1,
                $"窗口缩放后覆盖层应跟随: overlay={overlay.Width}x{overlay.Height} root={root.ActualWidth}x{root.ActualHeight}");
            Check(OwnedOverlays(window).Count == 1 && ReferenceEquals(OwnedOverlays(window)[0], overlay), "窗口缩放不应重建/新增等待层");

            // 最小化隐藏，恢复重显（等待态）
            window.WindowState = WindowState.Minimized;
            Pump();
            Check(!overlay.IsVisible, "最小化时应隐藏覆盖层");
            window.WindowState = WindowState.Normal;
            Pump();
            Check(overlay.IsVisible && !overlay.IsClosed, "恢复后等待态应重显覆盖层");

            // FFW-02：最小化期间首帧到达进入 Fading；恢复后不得重现可交互等待层
            window.WindowState = WindowState.Minimized;
            Pump();
            vm.Wait.Apply(1, Snap(FirstFrameWaitState.Fading, ConnectionStage.WaitingFirstFrame, ConnectionPath.LanDirect, ConnectionPath.LanDirect, 2, false, false, "连接已建立，等待被控端响应…"));
            Pump();
            Check(!overlay.IsVisible, "最小化期间进入 Fading 不应显示覆盖层");
            window.WindowState = WindowState.Normal;
            Pump();
            Thread.Sleep(60);
            Pump();
            Check(!overlay.IsVisible || overlay.IsHitTestVisible == false, "从最小化恢复时 Fading 覆盖层不得以可交互形态重现（FFW-02）");
            Check(!overlay.IsHitTestVisible || !overlay.IsVisible, "Fading 覆盖层不得可交互");

            // 进入 Streaming 关闭覆盖层
            vm.Wait.Apply(1, Snap(FirstFrameWaitState.Streaming, ConnectionStage.WaitingFirstFrame, ConnectionPath.LanDirect, ConnectionPath.LanDirect, 2.5, false, false, "连接已建立，等待被控端响应…"));
            Pump();
            Check(OwnedOverlays(window).Count(o => !o.IsClosed) == 0, "Streaming 后应关闭覆盖层");

            // FFW-01：等待态覆盖层被外部关闭时重建，不暴露无等待层的远控窗口
            vm.Wait.Apply(2, Snap(FirstFrameWaitState.WaitingFirstFrame, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 3, false, false, "连接已建立，等待被控端响应…"));
            Pump();
            var current = OwnedOverlays(window).FirstOrDefault(o => !o.IsClosed);
            Check(current is not null && current.IsVisible, "新尝试应显示等待覆盖层");
            current!.AllowClose = true; // 绕过转发以模拟覆盖层被外部销毁
            current.Close();
            Pump();
            var rebuilt = OwnedOverlays(window).FirstOrDefault(o => !o.IsClosed && o.IsVisible);
            Check(rebuilt is not null && !ReferenceEquals(rebuilt, current),
                "覆盖层被外部关闭后应重建等待层（FFW-01）");

            // 失败态关闭覆盖层（不残留）
            vm.Wait.Apply(2, Snap(FirstFrameWaitState.Failed, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, ConnectionPath.Relay, 4, false, false));
            Pump();
            Check(OwnedOverlays(window).Count(o => !o.IsClosed) == 0, "Failed 后不应残留覆盖层");
        }
        finally
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
            try
            {
                Pump();
                vm.DisposeAsync().AsTask().Wait(5000);
            }
            catch
            {
            }
            try
            {
                auth.DisposeAsync().AsTask().Wait(2000);
            }
            catch
            {
            }
        }
    }

    private const uint WmNcHitTest = 0x0084;
    private const uint WmEraseBkgnd = 0x0014;
    private const int GwlStyle = -16;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);

    private static void TestRemoteWindowFixRegression()
    {
        var store = new SessionStore();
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
        target.ApplyWallpaper(true);
        var vm = new RemoteViewModel(
            new RemoteRequest { Device = target, IsViewOnly = false, IsAssist = false },
            auth,
            settings,
            toast)
        {
            SuppressAutoStart = true,
        };
        var window = new RemoteWindow
        {
            DataContext = vm,
            Left = -4000,
            Top = -4000,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            window.Show();
            Pump();
            var root = (FrameworkElement?)window.FindName("Root");
            var videoArea = (FrameworkElement?)window.FindName("VideoArea");
            var topBar = (FrameworkElement?)window.FindName("TopBar");
            var topHotspot = (Border?)window.FindName("TopHotspot");
            Check(root is not null && videoArea is not null && topBar is not null && topHotspot is not null,
                "RemoteWindow 关键元素缺失");

            // 缺陷 1：顶栏可见时热区不得拦截命中；控制中心按钮视觉中心（y≈24）必须命中按钮本身。
            var controlCenter = Collect<Button>(window).FirstOrDefault(b => ReferenceEquals(b.Command, vm.ToggleControlCenterCommand));
            Check(controlCenter is not null, "未找到控制中心按钮");
            Point buttonCenter = new(controlCenter!.ActualWidth / 2, controlCenter.ActualHeight / 2);
            Point centerInRoot = controlCenter.TransformToAncestor(root!).Transform(buttonCenter);
            Check(centerInRoot.Y < 28, $"控制中心按钮中心应落在原 28px 热区内: y={centerInRoot.Y:F1}");
            Check(!topHotspot!.IsHitTestVisible, "顶栏可见时 TopHotspot 不应可命中");
            IInputElement? hit = root!.InputHitTest(centerInRoot);
            Check(hit is DependencyObject hitObj && IsDescendantOf(hitObj, controlCenter),
                $"控制中心按钮中心命中了 {hit?.GetType().Name ?? "null"} 而非按钮");
            // 其它顶栏按钮上半部分同样可命中
            Point topBarCenter = new(centerInRoot.X, 12);
            IInputElement? hitTop = root.InputHitTest(topBarCenter);
            Check(hitTop is DependencyObject topHitObj && !ReferenceEquals(topHitObj, topHotspot) && IsDescendantOf(topHitObj, topBar!),
                $"顶栏 y=12 命中了 {hitTop?.GetType().Name ?? "null"} 而非顶栏控件");

            // 缺陷 2：顶栏显隐不得改变 VideoArea 尺寸/位置（覆盖层布局，无重排）。
            Rect videoBefore = videoArea!.TransformToAncestor(root).TransformBounds(new Rect(0, 0, videoArea.ActualWidth, videoArea.ActualHeight));
            vm.IsChromeVisible = false;
            Pump();
            Check(topHotspot.IsHitTestVisible, "顶栏隐藏时 TopHotspot 应可命中以唤出顶栏");
            Rect videoHidden = videoArea.TransformToAncestor(root).TransformBounds(new Rect(0, 0, videoArea.ActualWidth, videoArea.ActualHeight));
            Check(Math.Abs(videoBefore.X - videoHidden.X) < 0.1 && Math.Abs(videoBefore.Y - videoHidden.Y) < 0.1
                && Math.Abs(videoBefore.Width - videoHidden.Width) < 0.1 && Math.Abs(videoBefore.Height - videoHidden.Height) < 0.1,
                $"顶栏显隐引起画面区重排: before={videoBefore} after={videoHidden}");
            vm.IsChromeVisible = true;
            Pump();
            Check(!topHotspot.IsHitTestVisible, "顶栏恢复可见后 TopHotspot 应再次禁用命中");

            // 缺陷 3：原生视频子窗口必须能命中（HTCLIENT）、无 GDI 黑底擦除，键盘焦点可被 SetFocus。
            var hwndField = typeof(RemoteWindow).GetField("_videoHwnd", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(hwndField is not null, "未找到 _videoHwnd 字段");
            IntPtr videoHwnd = (IntPtr)(hwndField!.GetValue(window) ?? IntPtr.Zero);
            Check(videoHwnd != IntPtr.Zero, "原生视频子窗口未创建");
            long style = GetWindowLongPtrW(videoHwnd, GwlStyle).ToInt64();
            Check((style & 0x4) == 0, $"原生视频子窗口不应带 SS_BLACKRECT 黑底样式: style=0x{style:X}");
            IntPtr hitResult = SendMessageW(videoHwnd, WmNcHitTest, IntPtr.Zero, new IntPtr((20 << 16) | 20));
            Check(hitResult.ToInt64() == 1, $"原生视频子窗口 WM_NCHITTEST 应为 HTCLIENT(1)，实际 {hitResult}");
            IntPtr eraseResult = SendMessageW(videoHwnd, WmEraseBkgnd, IntPtr.Zero, IntPtr.Zero);
            Check(eraseResult.ToInt64() == 1, $"原生视频子窗口 WM_ERASEBKGND 应返回 1，实际 {eraseResult}");
        }
        finally
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
            try
            {
                Pump();
                vm.DisposeAsync().AsTask().Wait(5000);
            }
            catch
            {
            }
            try
            {
                auth.DisposeAsync().AsTask().Wait(2000);
            }
            catch
            {
            }
        }
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
            DependencyObject? parent = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : null;
            parent ??= LogicalTreeHelper.GetParent(current);
            current = parent;
        }
        return false;
    }

    private static void TestLoginPasswordBoxes()
    {
        var store = new SessionStore();
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
        var toast = new ToastService();
        var vm = new LoginViewModel(auth, toast, _ => { }, () => { });
        var view = new LoginView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 1024,
            Height = 700,
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            window.Show();
            Pump();
            Measure(window, 1024, 700);

            PasswordBox passwordBox = FindBoundPassword(view, "Password");
            PasswordBox confirmBox = FindBoundPassword(view, "ConfirmPassword");
            TextBox passwordText = FindBoundTextBox(view, "Password");
            TextBlock passwordPlaceholder = FindOverlayText(view, "请输入密码");
            TextBlock confirmPlaceholder = FindOverlayText(view, "请再次输入密码");

            Check(vm.Password == string.Empty && vm.ConfirmPassword == string.Empty, "初始密码应保持为空");
            Check(passwordBox.Password == string.Empty && confirmBox.Password == string.Empty, "密码控件初始应为空");
            Check(passwordPlaceholder.Visibility == Visibility.Visible, "密码为空时占位应可见");
            Check(passwordBox.Padding == new Thickness(40, 0, 44, 0), $"登录密码框 Padding 应为 40,0,44,0，实际 {passwordBox.Padding}");
            Check(passwordPlaceholder.Margin == new Thickness(40, 0, 44, 0), $"登录密码占位 Margin 应与 Padding 对齐，实际 {passwordPlaceholder.Margin}");

            // 初始值同为 "" 时绑定也必须建立订阅：控件输入实时写回 VM，占位隐藏
            passwordBox.Password = "abc123";
            Pump();
            Check(vm.Password == "abc123", $"PasswordBox 输入未写回 VM: '{vm.Password}'");
            Check(!vm.IsPasswordEmpty, "IsPasswordEmpty 应实时更新");
            Check(passwordPlaceholder.Visibility == Visibility.Collapsed, "有输入后占位应隐藏");

            // VM 驱动控件（含初始空值回调建立订阅后的首次赋值）
            vm.Password = "vm-driven";
            Pump();
            Check(passwordBox.Password == "vm-driven", $"VM 密码未回写 PasswordBox: '{passwordBox.Password}'");
            Check(passwordText.Text == "vm-driven", $"VM 密码未同步到明文 TextBox: '{passwordText.Text}'");

            // 显隐切换不丢内容、双向同步，显示真实输入而非占位
            vm.TogglePasswordVisibilityCommand.Execute(null);
            Pump();
            Check(IsEffectivelyVisible(passwordText) && !IsEffectivelyVisible(passwordBox), "切到明文应显示 TextBox 并隐藏 PasswordBox");
            Check(passwordText.Text == "vm-driven", $"显隐切换后明文内容丢失: '{passwordText.Text}'");
            Check(passwordText.Padding == new Thickness(40, 0, 44, 0), $"明文密码框 Padding 应为 40,0,44,0，实际 {passwordText.Padding}");
            passwordText.Text = "typed-visible";
            Pump();
            Check(vm.Password == "typed-visible", $"明文输入未实时写回 VM: '{vm.Password}'");
            Check(passwordBox.Password == "typed-visible", $"明文输入未同步回 PasswordBox: '{passwordBox.Password}'");
            vm.TogglePasswordVisibilityCommand.Execute(null);
            Pump();
            Check(IsEffectivelyVisible(passwordBox) && !IsEffectivelyVisible(passwordText), "切回密文应显示 PasswordBox 并隐藏 TextBox");
            Check(passwordBox.Password == "typed-visible", $"切回密文后内容丢失: '{passwordBox.Password}'");

            // 清空恢复占位
            passwordBox.Password = string.Empty;
            Pump();
            Check(vm.Password == string.Empty && vm.IsPasswordEmpty, "清空后 VM 密码应为空");
            Check(passwordText.Text == string.Empty, "清空后明文框应同步为空");
            Check(passwordPlaceholder.Visibility == Visibility.Visible, "清空后密码占位应恢复");

            // 注册模式：确认密码框占位与实时写回
            vm.ToggleModeCommand.Execute(null);
            Pump();
            Measure(window, 1024, 700);
            Check(confirmBox.Padding == new Thickness(40, 0, 14, 0), $"确认密码框 Padding 应为 40,0,14,0，实际 {confirmBox.Padding}");
            Check(confirmPlaceholder.Margin == new Thickness(40, 0, 14, 0), $"确认密码占位 Margin 应对齐，实际 {confirmPlaceholder.Margin}");
            Check(confirmPlaceholder.Visibility == Visibility.Visible, "确认密码为空时占位应可见");
            confirmBox.Password = "confirm1";
            Pump();
            Check(vm.ConfirmPassword == "confirm1" && !vm.IsConfirmPasswordEmpty, $"确认密码输入未实时写回 VM: '{vm.ConfirmPassword}'");
            Check(confirmPlaceholder.Visibility == Visibility.Collapsed, "确认密码有输入后占位应隐藏");
            confirmBox.Password = string.Empty;
            Pump();
            Check(vm.ConfirmPassword == string.Empty && vm.IsConfirmPasswordEmpty, "清空后确认密码应为空");
            Check(confirmPlaceholder.Visibility == Visibility.Visible, "清空后确认密码占位应恢复");

            // 一致性校验：仅当两值都非空且不同才提示不一致；密码不做 Trim
            vm.Username = string.Empty;
            vm.Password = "  Pass 1  ";
            vm.ConfirmPassword = string.Empty;
            vm.SubmitCommand.Execute(null);
            Pump();
            Check(!vm.HasConfirmPasswordError, "确认密码为空时不应提示不一致");
            Check(vm.Password == "  Pass 1  ", $"密码不应被 Trim: '{vm.Password}'");
            vm.Username = "tester";
            vm.Password = "abc123";
            vm.ConfirmPassword = "abc124";
            vm.SubmitCommand.Execute(null);
            Pump();
            Check(vm.HasConfirmPasswordError && vm.ConfirmPasswordError == "两次输入的密码不一致", $"两值非空不同应提示不一致: '{vm.ConfirmPasswordError}'");
            Check(vm.Password == "abc123" && vm.ConfirmPassword == "abc124", "密码比较不应改写原始值");
        }
        finally
        {
            window.Close();
            Pump();
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
        }
    }

    private static void TestDevicePasswordBoxes()
    {
        var store = new SessionStore();
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
        var toast = new ToastService();
        var session = new AccountSession
        {
            Token = "smoke-token",
            Username = "smoke_user",
            DeviceId = "123456789",
            DeviceSecret = "smoke-secret",
            Remember = false,
        };
        var devicesVm = new DevicesViewModel(auth, settings, toast, session, null, _ => { });
        var view = new DevicesView { DataContext = devicesVm };
        var window = new Window
        {
            Content = view,
            Width = 1024,
            Height = 700,
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            window.Show();
            Pump();
            Measure(window, 1024, 700);

            PasswordBox localBox = FindBoundPassword(view, "LocalPasswordInput");
            PasswordBox connectBox = FindBoundPassword(view, "ConnectPassword");
            TextBox connectText = FindBoundTextBox(view, "ConnectPassword");
            TextBlock localPlaceholder = FindOverlayText(view, "设置连接密码（6-128 位）");
            TextBlock connectPlaceholder = FindOverlayText(view, "请输入对方提供的临时密码");

            Check(localBox.Padding == new Thickness(10, 0, 10, 0), $"本机密码框 Padding 应为 10,0,10,0，实际 {localBox.Padding}");
            Check(localPlaceholder.Margin == new Thickness(10, 0, 10, 0), $"本机密码占位 Margin 应与 Padding 对齐，实际 {localPlaceholder.Margin}");
            Check(localPlaceholder.Visibility == Visibility.Visible, "本机密码为空时占位应可见");
            localBox.Password = "local-pw";
            Pump();
            Check(devicesVm.LocalPasswordInput == "local-pw" && !devicesVm.IsLocalPasswordEmpty, $"本机密码输入未实时写回 VM: '{devicesVm.LocalPasswordInput}'");
            Check(localPlaceholder.Visibility == Visibility.Collapsed, "本机密码有输入后占位应隐藏");
            devicesVm.LocalPasswordInput = string.Empty;
            Pump();
            Check(localBox.Password == string.Empty, "本机密码 VM 清空未回写控件");
            Check(localPlaceholder.Visibility == Visibility.Visible, "本机密码清空后占位应恢复");

            Check(connectBox.Padding == new Thickness(14, 0, 44, 0), $"临时密码框 Padding 应为 14,0,44,0，实际 {connectBox.Padding}");
            Check(connectPlaceholder.Margin == new Thickness(14, 0, 44, 0), $"临时密码占位 Margin 应与 Padding 对齐，实际 {connectPlaceholder.Margin}");
            Check(connectPlaceholder.Visibility == Visibility.Visible, "临时密码为空且隐藏时应显示占位");
            connectBox.Password = "temp-pw";
            Pump();
            Check(devicesVm.ConnectPassword == "temp-pw" && !devicesVm.IsConnectPasswordEmpty, $"临时密码输入未实时写回 VM: '{devicesVm.ConnectPassword}'");
            Check(connectPlaceholder.Visibility == Visibility.Collapsed, "临时密码有输入后占位应隐藏");
            Check(connectText.Text == "temp-pw", $"临时密码未同步到明文 TextBox: '{connectText.Text}'");

            devicesVm.ToggleConnectPasswordCommand.Execute(null);
            Pump();
            Check(connectText.Visibility == Visibility.Visible && connectBox.Visibility == Visibility.Collapsed,
                $"临时密码显隐切换状态错误: text={connectText.Visibility}, box={connectBox.Visibility}");
            Check(connectText.Text == "temp-pw", $"临时密码显隐切换后内容丢失: '{connectText.Text}'");
            connectText.Text = "temp-pw-2";
            Pump();
            Check(devicesVm.ConnectPassword == "temp-pw-2", $"临时密码明文输入未写回 VM: '{devicesVm.ConnectPassword}'");
            Check(connectBox.Password == "temp-pw-2", $"临时密码明文输入未同步回 PasswordBox: '{connectBox.Password}'");
            devicesVm.ToggleConnectPasswordCommand.Execute(null);
            Pump();
            Check(connectText.Visibility == Visibility.Collapsed && connectBox.Visibility == Visibility.Visible,
                $"临时密码切回密文状态错误: text={connectText.Visibility}, box={connectBox.Visibility}");
            Check(connectBox.Password == "temp-pw-2", $"临时密码切回密文后内容丢失: '{connectBox.Password}'");

            connectBox.Password = string.Empty;
            Pump();
            Check(devicesVm.ConnectPassword == string.Empty && connectPlaceholder.Visibility == Visibility.Visible, "临时密码清空后占位应恢复");
        }
        finally
        {
            window.Close();
            Pump();
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
        }
    }

    private static void TestInputPaddingAndAssistButtonLayout()
    {
        var store = new SessionStore();
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
        var toast = new ToastService();
        var vm = new LoginViewModel(auth, toast, _ => { }, () => { });
        var view = new LoginView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 1024,
            Height = 700,
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            window.Show();
            Pump();
            Measure(window, 1024, 700);

            // 模板不得把 Padding 再叠到 PART_ContentHost.Margin 上（否则文字/占位双倍偏移）
            PasswordBox passwordBox = FindBoundPassword(view, "Password");
            passwordBox.ApplyTemplate();
            var pwdHost = passwordBox.Template.FindName("PART_ContentHost", passwordBox) as ScrollViewer;
            Check(pwdHost is not null, "PasswordBox 模板缺少 PART_ContentHost");
            Check(pwdHost!.Margin == new Thickness(0), $"PasswordBox PART_ContentHost 不应再设 Margin，实际 {pwdHost.Margin}");

            TextBox passwordText = FindBoundTextBox(view, "Password");
            passwordText.ApplyTemplate();
            var textHost = passwordText.Template.FindName("PART_ContentHost", passwordText) as ScrollViewer;
            Check(textHost is not null, "TextBox 模板缺少 PART_ContentHost");
            Check(textHost!.Margin == new Thickness(0), $"TextBox PART_ContentHost 不应再设 Margin，实际 {textHost.Margin}");
            var textPlaceholder = passwordText.Template.FindName("Placeholder", passwordText) as TextBlock;
            Check(textPlaceholder is not null && textPlaceholder.Margin == passwordText.Padding,
                $"TextBox 占位 Margin 应等于 Padding: {textPlaceholder?.Margin} vs {passwordText.Padding}");

            // 设备码连接按钮：内容横向拉伸，居中文字与右侧「跨账号」徽标不重叠、不被裁切
            Button? assistButton = CollectLogical<Button>(view).FirstOrDefault(b =>
                b.Content is DependencyObject c && CollectLogical<TextBlock>(c).Any(t => t.Text == "使用设备码连接"));
            Check(assistButton is not null, "未找到「使用设备码连接」按钮");
            Check(assistButton!.HorizontalContentAlignment == HorizontalAlignment.Stretch,
                $"按钮 HorizontalContentAlignment 应为 Stretch，实际 {assistButton.HorizontalContentAlignment}");
            var contentGrid = (FrameworkElement)assistButton.Content;
            TextBlock label = CollectLogical<TextBlock>(contentGrid).First(t => t.Text == "使用设备码连接");
            Border badge = CollectLogical<Border>(contentGrid).First(b => CollectLogical<TextBlock>(b).Any(t => t.Text == "跨账号"));
            Rect labelRect = label.TransformToAncestor(assistButton).TransformBounds(new Rect(0, 0, label.ActualWidth, label.ActualHeight));
            Rect badgeRect = badge.TransformToAncestor(assistButton).TransformBounds(new Rect(0, 0, badge.ActualWidth, badge.ActualHeight));
            Check(label.ActualWidth > 0 && badge.ActualWidth > 0, "按钮文字/徽标未完成布局");
            Check(labelRect.Right <= badgeRect.Left + 0.5,
                $"按钮文字与徽标重叠: label.Right={labelRect.Right:F1}, badge.Left={badgeRect.Left:F1}");
            Check(badgeRect.Right <= assistButton.ActualWidth + 0.5 && labelRect.Left >= -0.5,
                $"按钮内容被裁切: label.Left={labelRect.Left:F1}, badge.Right={badgeRect.Right:F1}, width={assistButton.ActualWidth:F1}");
        }
        finally
        {
            window.Close();
            Pump();
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
        }
    }

    private static void TestMainWindowPlacement()
    {
        var monitor100 = new MonitorWorkArea(@"\\.\DISPLAY1", 0, 0, 2560, 1600, 96);
        PixelBounds b = WindowPlacementMath.Resolve(
            null, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, monitor100);
        Check(b.Width == 1024 && b.Height == 700, $"100% 默认尺寸应为 1024×700，实际 {b.Width}×{b.Height}");
        Check(b.Left == 768 && b.Top == 450, $"100% 应居中，实际 ({b.Left},{b.Top})");

        // 系统缩放 150%：同一 DIP 逻辑尺寸等比放大为 1.5 倍物理像素，不裁切且居中
        var monitor150 = new MonitorWorkArea(@"\\.\DISPLAY1", 0, 0, 2560, 1600, 144);
        b = WindowPlacementMath.Resolve(
            null, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, monitor150);
        Check(b.Width == 1536 && b.Height == 1050, $"150% 默认尺寸应等比放大到 1536×1050，实际 {b.Width}×{b.Height}");
        Check(b.Left == 512 && b.Top == 275, $"150% 应居中，实际 ({b.Left},{b.Top})");
        Check(b.Left >= 0 && b.Top >= 0 && b.Left + b.Width <= 2560 && b.Top + b.Height <= 1600, "150% 窗口超出工作区");

        // 200%：2560×1600 逻辑工作区 1280×800，1024×700 仍完整可见
        var monitor200 = new MonitorWorkArea(@"\\.\DISPLAY1", 0, 0, 2560, 1600, 192);
        b = WindowPlacementMath.Resolve(
            null, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, monitor200);
        Check(b.Width == 2048 && b.Height == 1400, $"200% 默认尺寸应为 2048×1400，实际 {b.Width}×{b.Height}");
        Check(b.Left == 256 && b.Top == 100, $"200% 应居中，实际 ({b.Left},{b.Top})");

        // 小屏 + 高缩放（1024×768@150%，逻辑工作区约 683×512）：夹紧到工作区，不超出屏幕
        var small = new MonitorWorkArea(@"\\.\DISPLAY1", 0, 0, 1024, 768, 144);
        b = WindowPlacementMath.Resolve(
            null, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, small);
        Check(b.Width <= 1024 && b.Height <= 768 && b.Left >= 0 && b.Top >= 0, $"小屏高缩放未夹紧: {b}");
        Check(b.Width == 1024 && b.Height == 768, $"小屏高缩放应铺满可用工作区，实际 {b}");

        // 已保存位置在 DPI 变化后保持相同 DIP 逻辑尺寸并等比缩放物理像素
        var saved = new WindowPlacement
        {
            Saved = true, MonitorDevice = @"\\.\DISPLAY1", Left = 100, Top = 50, Width = 1000, Height = 680,
        };
        b = WindowPlacementMath.Resolve(saved, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, monitor150);
        Check(b.Left == 150 && b.Top == 75 && b.Width == 1500 && b.Height == 1020,
            $"150% 恢复已保存位置应等比缩放: {b}");
        saved.Left = 5000;
        saved.Top = -200;
        b = WindowPlacementMath.Resolve(saved, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, monitor100);
        Check(b.Left == 2560 - 1000 && b.Top == 0 && b.Width == 1000 && b.Height == 680,
            $"离屏位置应夹回工作区: {b}");

        // Capture → Resolve 往返
        WindowPlacement captured = WindowPlacementMath.Capture(monitor150, new PixelBounds(150, 75, 1500, 1020), true);
        Check(captured.Saved && captured.Maximized && Math.Abs(captured.Left - 100) < 0.01
            && Math.Abs(captured.Top - 50) < 0.01 && Math.Abs(captured.Width - 1000) < 0.01
            && Math.Abs(captured.Height - 680) < 0.01, $"Capture 换算错误: {captured.Left},{captured.Top},{captured.Width},{captured.Height}");
        b = WindowPlacementMath.Resolve(captured, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight, monitor150);
        Check(b.Left == 150 && b.Top == 75 && b.Width == 1500 && b.Height == 1020, $"Capture/Resolve 往返不一致: {b}");

        // FitToWorkArea 缩放夹紧
        var (fw, fh) = WindowPlacementMath.FitToWorkArea(1024, 700, 900, 600, 682.67, 512);
        Check(Math.Abs(fw - 682.67) < 0.1 && fh == 512, $"FitToWorkArea 错误: {fw}×{fh}");

        // 持久化：SettingsService 往返 + 旧配置缺少 Window 字段兼容
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "p2p-placement-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new SettingsService(new SessionStore(tempDir));
            Check(settings.Current.Window is not null && !settings.Current.Window.Saved, "默认 Window 记忆应为空");
            settings.Current.Window.Saved = true;
            settings.Current.Window.Maximized = true;
            settings.Current.Window.MonitorDevice = @"\\.\DISPLAY1";
            settings.Current.Window.Left = 120.5;
            settings.Current.Window.Top = 64;
            settings.Current.Window.Width = 1000;
            settings.Current.Window.Height = 680;
            settings.Save();
            var reloaded = new SettingsService(new SessionStore(tempDir));
            Check(reloaded.Current.Window is { Saved: true, Maximized: true, Width: 1000, Height: 680 }
                && Math.Abs(reloaded.Current.Window.Left - 120.5) < 0.01
                && reloaded.Current.Window.MonitorDevice == @"\\.\DISPLAY1",
                "窗口位置记忆持久化失败");

            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "settings.json"), "{}");
            var legacy = new SettingsService(new SessionStore(tempDir));
            Check(legacy.Current.Window is not null && !legacy.Current.Window.Saved, "旧版 settings.json 缺少 Window 字段时应回退默认");
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void TestCompactWindowLayouts()
    {
        var mw = new MainWindow();
        Check(mw.Width == MainWindowMetrics.DefaultWidth && mw.Height == MainWindowMetrics.DefaultHeight,
            $"MainWindow 默认尺寸应为 1024×700，实际 {mw.Width}×{mw.Height}");
        Check(mw.MinWidth == MainWindowMetrics.MinWidth && mw.MinHeight == MainWindowMetrics.MinHeight,
            $"MainWindow 最小尺寸应为 900×600，实际 {mw.MinWidth}×{mw.MinHeight}");
        Check(WindowPlacementMath.Resolve(null, MainWindowMetrics.DefaultWidth, MainWindowMetrics.DefaultHeight,
            MainWindowMetrics.MinWidth, MainWindowMetrics.MinHeight,
            new MonitorWorkArea("m", 0, 0, 1024, 768, 96)).Width == 1024, "1024×768 屏幕应能完整容纳默认窗口");

        var store = new SessionStore();
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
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
            new() { DeviceId = "987654321", Created = now - 3600000 },
            new() { DeviceId = "111222333", Created = now - 1800000 },
        };
        try
        {
            // 登录页：1024×700 与 900×600 下左右栏、表单与设备码协助按钮不裁切
            var loginVm = new LoginViewModel(auth, toast, _ => { }, () => { });
            var loginView = new LoginView { DataContext = loginVm };
            var loginWindow = CreateOffscreenWindow(loginView, 1024, 700);
            try
            {
                loginWindow.Show();
                Pump();
                foreach ((double w, double h) in new[] { (1024.0, 700.0), (900.0, 600.0) })
                {
                    Measure(loginWindow, w, h);
                    Check(loginView.ActualWidth >= w - 24, $"LoginView 宽度未随 {w} 布局: {loginView.ActualWidth}");
                    Button? assist = Collect<Button>(loginView).FirstOrDefault(b =>
                        b.Content is DependencyObject c && CollectLogical<TextBlock>(c).Any(t => t.Text == "使用设备码连接"));
                    Check(assist is not null, "登录页缺少设备码协助按钮");
                    Rect assistRect = BoundsIn(assist!, loginView);
                    Check(assistRect.Left >= 0 && assistRect.Right <= loginView.ActualWidth + 0.5 && assist!.ActualWidth >= 300,
                        $"登录页 {w}×{h} 协助按钮被裁切: {assistRect}, view={loginView.ActualWidth}");
                    TextBlock? title = Collect<TextBlock>(loginView).FirstOrDefault(t => t.Text == "你的电脑，" || t.Text == "随时都在手边。");
                    if (title is not null)
                    {
                        Rect titleRect = BoundsIn(title, loginView);
                        Check(titleRect.Right <= loginView.ActualWidth / 2 + 1, $"登录页 {w}×{h} 左栏标题溢出: {titleRect}");
                    }
                }
            }
            finally
            {
                loginWindow.Close();
                Pump();
            }

            // 外壳/设备页：1024×700 与 900×600 下功能条 6 项、本机密码区、跨账号提示、设置页分辨率卡不溢出
            var shellVm = new ShellViewModel(auth, settings, toast, session, infos, () => { }, _ => { }, null);
            var shellView = new ShellView { DataContext = shellVm };
            var shellWindow = CreateOffscreenWindow(shellView, 1024, 700);
            try
            {
                shellWindow.Show();
                Pump();
                foreach ((double w, double h) in new[] { (1024.0, 700.0), (900.0, 600.0) })
                {
                    shellVm.ShowDevices();
                    Pump();
                    Measure(shellWindow, w, h);
                    double viewWidth = shellView.ActualWidth;
                    Check(viewWidth >= w - 24, $"ShellView 宽度未随 {w} 布局: {viewWidth}");

                    // 功能条 6 项内容不超出按钮
                    string[] stripLabels = { "远程控制", "远程观看", "远程命令行", "文件传输", "虚拟屏", "关闭被控显示器" };
                    foreach (string label in stripLabels)
                    {
                        Button? strip = Collect<Button>(shellView).FirstOrDefault(b =>
                            b.Content is DependencyObject c && CollectLogical<TextBlock>(c).Any(t => t.Text == label));
                        Check(strip is not null, $"未找到功能条按钮 {label}");
                        FrameworkElement content = (FrameworkElement)strip!.Content;
                        Check(content.ActualWidth <= strip.ActualWidth + 0.5,
                            $"{w}×{h} 功能条「{label}」内容溢出: content={content.ActualWidth:F1}, button={strip.ActualWidth:F1}");
                        Rect r = BoundsIn(strip, shellView);
                        Check(r.Left >= 0 && r.Right <= viewWidth + 0.5, $"{w}×{h} 功能条「{label}」超出页面: {r}");
                    }

                    // 设备码连接按钮不与标题区域重叠/不出界
                    Button? connectBtn = Collect<Button>(shellView).FirstOrDefault(b =>
                        b.Content is DependencyObject c && CollectLogical<TextBlock>(c).Any(t => t.Text == "设备码连接"));
                    Check(connectBtn is not null, "未找到设备码连接按钮");
                    Rect connectRect = BoundsIn(connectBtn!, shellView);
                    Check(connectRect.Left >= 0 && connectRect.Right <= viewWidth + 0.5, $"{w}×{h} 设备码连接按钮越界: {connectRect}");

                    // 本机密码输入 + 设置密码按钮在卡片内
                    PasswordBox localBox = Collect<PasswordBox>(shellView).FirstOrDefault(b =>
                        GetBindingPath(b, PasswordBoxHelper.BoundPasswordProperty) == "LocalPasswordInput")
                        ?? throw new Exception("未找到本机密码框 LocalPasswordInput");
                    Rect boxRect = BoundsIn(localBox, shellView);
                    Check(boxRect.Right <= viewWidth + 0.5 && localBox.ActualWidth >= 140,
                        $"{w}×{h} 本机密码框被裁切: {boxRect}, width={localBox.ActualWidth}");

                    // 设置页 4 张分辨率卡完整显示
                    shellVm.ShowSettings(0);
                    Pump();
                    Measure(shellWindow, w, h);
                    var resTitles = new[] { "自适应", "1920 × 1080", "2560 × 1600", "3840 × 2160" };
                    foreach (string res in resTitles)
                    {
                        TextBlock? t = Collect<TextBlock>(shellView).FirstOrDefault(x => x.Text == res && IsEffectivelyVisible(x));
                        Check(t is not null, $"{w}×{h} 设置页缺少分辨率选项 {res}");
                        Rect tr = BoundsIn(t!, shellView);
                        Check(tr.Left >= 0 && tr.Right <= viewWidth + 0.5, $"{w}×{h} 分辨率卡「{res}」越界: {tr}");
                        FrameworkElement card = FindAncestorRadio(t!);
                        Check(t.ActualWidth <= card.ActualWidth + 0.5, $"{w}×{h} 分辨率卡「{res}」文本溢出: text={t.ActualWidth:F1}, card={card.ActualWidth:F1}");
                    }
                }
                shellVm.ShowDevices();
                Pump();
            }
            finally
            {
                shellWindow.Close();
                Pump();
            }
        }
        finally
        {
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
        }
    }

    private static Window CreateOffscreenWindow(object content, double width, double height) => new()
    {
        Content = content,
        Width = width,
        Height = height,
        Left = -4000,
        Top = -4000,
        WindowStyle = WindowStyle.None,
        ShowInTaskbar = false,
        ShowActivated = false,
    };

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
    {
        Point topLeft = element.TransformToAncestor(ancestor).Transform(new Point(0, 0));
        return new Rect(topLeft.X, topLeft.Y, element.ActualWidth, element.ActualHeight);
    }

    private static FrameworkElement FindAncestorRadio(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current is not null && current is not RadioButton)
        {
            current = LogicalTreeHelper.GetParent(current) ?? (current is Visual ? VisualTreeHelper.GetParent(current) : null);
        }
        return current as FrameworkElement ?? throw new Exception("分辨率卡文本未位于 RadioButton 内");
    }

    private static string? GetBindingPath(DependencyObject obj, DependencyProperty dp)
        => BindingOperations.GetBindingExpression(obj, dp)?.ParentBinding.Path?.Path;

    private static PasswordBox FindBoundPassword(DependencyObject root, string path)
    {
        PasswordBox? box = CollectLogical<PasswordBox>(root)
            .FirstOrDefault(b => GetBindingPath(b, PasswordBoxHelper.BoundPasswordProperty) == path);
        Check(box is not null, $"未找到绑定 {path} 的 PasswordBox");
        return box!;
    }

    private static TextBox FindBoundTextBox(DependencyObject root, string path)
    {
        TextBox? box = CollectLogical<TextBox>(root)
            .FirstOrDefault(b => GetBindingPath(b, TextBox.TextProperty) == path);
        Check(box is not null, $"未找到绑定 {path} 的 TextBox");
        return box!;
    }

    private static TextBlock FindOverlayText(DependencyObject root, string text)
    {
        TextBlock? block = CollectLogical<TextBlock>(root)
            .FirstOrDefault(t => t.Text == text && t.TemplatedParent is null);
        Check(block is not null, $"未找到占位文本「{text}」");
        return block!;
    }

    private static List<T> CollectLogical<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            DependencyObject current = stack.Pop();
            if (!seen.Add(current))
            {
                continue;
            }
            if (current is T match)
            {
                result.Add(match);
            }
            foreach (object child in LogicalTreeHelper.GetChildren(current))
            {
                if (child is DependencyObject d)
                {
                    stack.Push(d);
                }
                else if (child is IEnumerable enumerable and not string)
                {
                    foreach (object item in enumerable)
                    {
                        if (item is DependencyObject dd)
                        {
                            stack.Push(dd);
                        }
                    }
                }
            }
        }
        return result;
    }

    private static List<FirstFrameWaitOverlayWindow> OwnedOverlays(Window owner)
        => Application.Current!.Windows.OfType<FirstFrameWaitOverlayWindow>().Where(o => ReferenceEquals(o.Owner, owner)).ToList();

    private sealed class NotifySource : INotifyPropertyChanged
    {
        private string _value = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Value
        {
            get => _value;
            set
            {
                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }
    }

    private static object? TryFindResource(FrameworkElement element, string key)
        => element.TryFindResource(key);

    private static bool IsEffectivelyVisible(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is Window)
            {
                break;
            }
            if (current is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
            DependencyObject? parent = LogicalTreeHelper.GetParent(current);
            if (parent is null && current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                parent = VisualTreeHelper.GetParent(current);
            }
            current = parent;
        }
        return true;
    }

    private static string DescribeVisibilityChain(DependencyObject element)
    {
        var parts = new List<string>();
        DependencyObject? current = element;
        while (current is not null && current is not Window)
        {
            string vis = current is UIElement ui ? ui.Visibility.ToString() : "-";
            parts.Add($"{current.GetType().Name}({vis})");
            DependencyObject? parent = LogicalTreeHelper.GetParent(current);
            if (parent is null && current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                parent = VisualTreeHelper.GetParent(current);
            }
            current = parent;
        }
        return string.Join(" <- ", parts);
    }

    private static bool IsColor(object? brushOrBrushToken, int rgb)
    {
        Color? color = brushOrBrushToken switch
        {
            SolidColorBrush sb => sb.Color,
            Color direct => direct,
            _ => (Color?)null,
        };
        return color is { } value && value.R == ((rgb >> 16) & 0xFF) && value.G == ((rgb >> 8) & 0xFF) && value.B == (rgb & 0xFF);
    }

    private static void Measure(Window window, double width, double height)
    {
        if (window.Content is not FrameworkElement content)
        {
            return;
        }
        content.ApplyTemplate();
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        Pump();
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(15);
        }
        return condition();
    }

    private static List<T> Collect<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            DependencyObject current = stack.Pop();
            if (current is T match)
            {
                result.Add(match);
            }
            foreach (object child in LogicalTreeHelper.GetChildren(current))
            {
                if (child is DependencyObject d)
                {
                    stack.Push(d);
                }
                else if (child is IEnumerable enumerable and not string)
                {
                    foreach (object item in enumerable)
                    {
                        if (item is DependencyObject dd)
                        {
                            stack.Push(dd);
                        }
                    }
                }
            }
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                int visualCount = VisualTreeHelper.GetChildrenCount(current);
                for (int i = 0; i < visualCount; i++)
                {
                    DependencyObject v = VisualTreeHelper.GetChild(current, i);
                    stack.Push(v);
                }
            }
        }
        return result;
    }
}
