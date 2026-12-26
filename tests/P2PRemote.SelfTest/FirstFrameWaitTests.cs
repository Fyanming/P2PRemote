using P2PRemote.Session;

namespace P2PRemote.SelfTest;

internal static class FirstFrameWaitTests
{
    public static async Task TestStateMachine()
    {
        await Task.CompletedTask;
        TestHappyPathWithTimeoutAndContinue();
        TestTimeoutThenFirstFrame();
        TestTimeoutWhileConnectingThenConnect();
        TestFailureAndCancel();
        TestStaleAndLateProgress();
    }

    private static void TestHappyPathWithTimeoutAndContinue()
    {
        var machine = new FirstFrameWaitStateMachine();
        var t0 = TimeSpan.FromSeconds(100);
        machine.Start(t0, "正在准备连接…");
        var snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.Connecting, "Start 后应进入 Connecting");
        Check(snap.Stage == ConnectionStage.Preparing, "初始阶段应为 Preparing");
        Check(snap.Detail == "正在准备连接…", "初始详情应保留传入文案");
        Check(machine.IsOverlayVisible, "Connecting 时应显示覆盖层");

        // 7.9s 不应触发慢网
        machine.Tick(t0 + TimeSpan.FromSeconds(7.9));
        Check(!machine.IsSlow, "7.9s 不应进入慢网提示");
        // 8s 锁存慢网
        machine.Tick(t0 + TimeSpan.FromSeconds(8));
        Check(machine.IsSlow, "8s 应进入慢网提示");
        machine.Tick(t0 + TimeSpan.FromSeconds(9));
        Check(machine.IsSlow, "慢网提示应锁存");

        // 进度：打洞 → 直连候选；序号必须单调，过期序号忽略
        machine.ReportProgress(new ConnectionProgress(2, ConnectionStage.Punching, ConnectionPath.Unknown, null, "正在请求打洞信息…"));
        snap = machine.Snapshot;
        Check(snap.Stage == ConnectionStage.Punching && snap.CandidatePath == ConnectionPath.Unknown, "应进入打洞阶段且路径未知");
        Check(snap.Detail == "正在请求打洞信息…", "详情应更新");
        machine.ReportProgress(new ConnectionProgress(1, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "过期进度"));
        snap = machine.Snapshot;
        Check(snap.Stage == ConnectionStage.Punching, "过期序号不应回退阶段");
        Check(snap.CandidatePath == ConnectionPath.Unknown, "过期序号不应改变候选路径");

        // 直连候选
        machine.ReportProgress(new ConnectionProgress(3, ConnectionStage.Direct, ConnectionPath.WanDirect, null, "正在建立直连…"));
        snap = machine.Snapshot;
        Check(snap.Stage == ConnectionStage.Direct && snap.CandidatePath == ConnectionPath.WanDirect, "应进入 WAN 直连阶段");

        // ARQ 建立 → 等待首帧
        machine.TransportConnected(ConnectionPath.Relay, false, "ticket", t0 + TimeSpan.FromSeconds(4));
        snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.WaitingFirstFrame, "TransportConnected 应进入 WaitingFirstFrame");
        Check(snap.ConfirmedPath == ConnectionPath.Relay && snap.CandidatePath == ConnectionPath.Relay, "应确认路径 Relay");
        Check(snap.Stage == ConnectionStage.WaitingFirstFrame, "阶段应为 WaitingFirstFrame");

        // WaitingFirstFrame 后迟到进度不得回退阶段/覆盖已确认路径
        machine.ReportProgress(new ConnectionProgress(4, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "迟到进度"));
        snap = machine.Snapshot;
        Check(snap.Stage == ConnectionStage.WaitingFirstFrame, "等待首帧后不应接受阶段回退");
        Check(snap.ConfirmedPath == ConnectionPath.Relay && snap.CandidatePath == ConnectionPath.Relay, "已确认路径不应被迟到进度覆盖");

        machine.HostHelloReceived(2560, 1600, 60, "AMDh264Encoder", true, null);
        snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.WaitingFirstFrame, "hello 不应结束等待");
        Check(snap.Detail == "已收到被控端信息，等待视频首帧…", "hello 详情不正确");

        // 29.9s 仍未超时；30s 进入 TimedOut（BLK-03 低带宽首帧等待阈值）
        machine.Tick(t0 + TimeSpan.FromSeconds(29.9));
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "29.9s 不应超时");
        machine.Tick(t0 + TimeSpan.FromSeconds(30));
        snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.TimedOut, "30s 应进入 TimedOut");
        Check(!snap.TimeoutAcknowledged, "首次超时未确认");
        Check(snap.IsSlow, "超时时应保留慢网标记");
        Check(snap.ConfirmedPath == ConnectionPath.Relay, "超时不应丢失已确认路径");
        Check(machine.IsOverlayVisible, "超时面板仍由覆盖层显示");

        // 超时期间继续累计耗时，不重复触发
        machine.Tick(t0 + TimeSpan.FromSeconds(35));
        Check(machine.Snapshot.Elapsed == TimeSpan.FromSeconds(35), "超时后应继续累计耗时");
        Check(machine.State == FirstFrameWaitState.TimedOut, "超时状态应保持");

        // 继续等待：仅撤超时，不重连、不重置耗时、本尝试不再自动超时
        machine.ContinueWaiting();
        snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.WaitingFirstFrame, "已连接后继续等待应回到 WaitingFirstFrame");
        Check(snap.TimeoutAcknowledged, "继续等待应置 TimeoutAcknowledged");
        Check(snap.Elapsed == TimeSpan.FromSeconds(35), "继续等待不应重置耗时");
        Check(snap.IsSlow, "继续等待应保留慢网提示");
        machine.Tick(t0 + TimeSpan.FromSeconds(60));
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "确认后本尝试不应再次自动超时");
        Check(machine.Snapshot.Elapsed == TimeSpan.FromSeconds(60), "继续等待后耗时继续累计");

        // ContinueWaiting 在非 TimedOut 状态无副作用
        machine.ContinueWaiting();
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "非 TimedOut 调用 ContinueWaiting 应无副作用");

        // 首帧 Present → Fading → Streaming；重复首帧忽略
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(61));
        Check(machine.State == FirstFrameWaitState.Fading, "首帧应进入 Fading");
        Check(machine.Snapshot.Elapsed == TimeSpan.FromSeconds(61), "首帧应记录真实耗时");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(62));
        Check(machine.State == FirstFrameWaitState.Fading, "重复首帧事件应忽略");
        machine.FadeCompleted();
        Check(machine.State == FirstFrameWaitState.Streaming, "淡出完成应进入 Streaming");
        Check(!machine.IsOverlayVisible, "Streaming 应隐藏覆盖层");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(63));
        Check(machine.State == FirstFrameWaitState.Streaming, "Streaming 后迟到首帧应忽略");
        machine.FadeCompleted();
        Check(machine.State == FirstFrameWaitState.Streaming, "Streaming 重复 FadeCompleted 应无副作用");
    }

    private static void TestTimeoutThenFirstFrame()
    {
        var machine = new FirstFrameWaitStateMachine();
        var t0 = TimeSpan.Zero;
        machine.Start(t0);
        machine.TransportConnected(ConnectionPath.WanDirect, true, "same_owner", t0 + TimeSpan.FromSeconds(1));
        machine.Tick(t0 + TimeSpan.FromSeconds(30));
        Check(machine.State == FirstFrameWaitState.TimedOut, "应进入 TimedOut");
        // 超时期间首帧到达 → 直接 Fading → Streaming（无需用户点击）
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(33));
        Check(machine.State == FirstFrameWaitState.Fading, "超时期间首帧到达应直接进入 Fading");
        machine.FadeCompleted();
        Check(machine.State == FirstFrameWaitState.Streaming, "超时期间首帧完成后应进入 Streaming");
    }

    private static void TestTimeoutWhileConnectingThenConnect()
    {
        var machine = new FirstFrameWaitStateMachine();
        var t0 = TimeSpan.FromSeconds(10);
        machine.Start(t0);
        machine.ReportProgress(new ConnectionProgress(1, ConnectionStage.Punching, ConnectionPath.Unknown, null, "正在打洞探测…"));
        machine.Tick(t0 + TimeSpan.FromSeconds(30));
        Check(machine.State == FirstFrameWaitState.TimedOut, "连接阶段 30s 也应进入 TimedOut");
        // 超时后底层继续：ARQ 建立只更新底层阶段/路径，保持超时面板
        machine.TransportConnected(ConnectionPath.LanDirect, true, "token", t0 + TimeSpan.FromSeconds(31));
        var snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.TimedOut, "超时期间建立连接应保持 TimedOut");
        Check(snap.ConfirmedPath == ConnectionPath.LanDirect, "超时期间应记录确认路径");
        Check(snap.Stage == ConnectionStage.WaitingFirstFrame, "底层阶段应更新为 WaitingFirstFrame");
        Check(snap.Detail == "连接已建立，等待被控端响应…", "底层详情应更新");
        // 超时期间 hello 只更新底层详情
        machine.HostHelloReceived(1920, 1080, 60, null, null, null);
        Check(machine.Snapshot.Detail == "已收到被控端信息，等待视频首帧…", "超时期间 hello 应更新底层详情");
        Check(machine.State == FirstFrameWaitState.TimedOut, "超时期间 hello 不应离开 TimedOut");

        // 未连接时继续等待 → Connecting，且不再自动超时
        var machine2 = new FirstFrameWaitStateMachine();
        machine2.Start(t0);
        machine2.ReportProgress(new ConnectionProgress(1, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "正在建立局域网直连…"));
        machine2.Tick(t0 + TimeSpan.FromSeconds(30));
        Check(machine2.State == FirstFrameWaitState.TimedOut, "machine2 应超时");
        machine2.ContinueWaiting();
        snap = machine2.Snapshot;
        Check(snap.State == FirstFrameWaitState.Connecting, "未连接继续等待应回到 Connecting");
        Check(snap.Stage == ConnectionStage.Direct && snap.CandidatePath == ConnectionPath.LanDirect, "未连接继续等待应保留当前阶段/候选路径");
        Check(snap.TimeoutAcknowledged, "machine2 应置确认标记");
        machine2.Tick(t0 + TimeSpan.FromSeconds(60));
        Check(machine2.State == FirstFrameWaitState.Connecting, "确认后不应再次自动超时");
        machine2.TransportConnected(ConnectionPath.LanDirect, true, "token", t0 + TimeSpan.FromSeconds(61));
        Check(machine2.State == FirstFrameWaitState.WaitingFirstFrame, "继续等待后连接建立应进入 WaitingFirstFrame");
    }

    private static void TestFailureAndCancel()
    {
        var machine = new FirstFrameWaitStateMachine();
        var t0 = TimeSpan.Zero;
        machine.Start(t0);
        machine.Tick(t0 + TimeSpan.FromSeconds(31));
        machine.Fail("连接失败", "被控端离线", "请重试");
        var snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.Failed, "超时后失败应进入 Failed");
        Check(snap.ErrorTitle == "连接失败" && snap.ErrorMessage == "被控端离线" && snap.ErrorHint == "请重试", "失败文案应保留");
        Check(!machine.IsOverlayVisible, "Failed 应隐藏覆盖层");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(32));
        Check(machine.State == FirstFrameWaitState.Failed, "Failed 后首帧应忽略");
        machine.ContinueWaiting();
        Check(machine.State == FirstFrameWaitState.Failed, "Failed 时继续等待应无效");
        machine.Cancel();
        Check(machine.State == FirstFrameWaitState.Cancelled, "Failed 后可取消进入 Cancelled");

        // Fading 期间失败也可进入 Failed（首帧后淡出中的真实错误）
        var machine2 = new FirstFrameWaitStateMachine();
        machine2.Start(t0);
        machine2.TransportConnected(ConnectionPath.Relay, false, "ticket", t0 + TimeSpan.FromSeconds(1));
        machine2.FirstFramePresented(t0 + TimeSpan.FromSeconds(2));
        Check(machine2.State == FirstFrameWaitState.Fading, "machine2 应进入 Fading");
        machine2.Fail("渲染错误", "D3D 不可用", "重试");
        Check(machine2.State == FirstFrameWaitState.Failed, "Fading 期间失败应进入 Failed");

        // Streaming 后错误不经过等待状态机
        var machine3 = new FirstFrameWaitStateMachine();
        machine3.Start(t0);
        machine3.FirstFramePresented(t0 + TimeSpan.FromSeconds(1));
        machine3.FadeCompleted();
        machine3.Fail("会话结束", "断开", "重试");
        Check(machine3.State == FirstFrameWaitState.Streaming, "Streaming 后 Fail 不应改变状态");
        machine3.Cancel();
        Check(machine3.State == FirstFrameWaitState.Cancelled, "Streaming 时窗口关闭可取消");
    }

    private static void TestStaleAndLateProgress()
    {
        var machine = new FirstFrameWaitStateMachine();
        // Idle 时进度/事件均被忽略
        machine.ReportProgress(new ConnectionProgress(1, ConnectionStage.Punching, ConnectionPath.Unknown, null, "ignore"));
        Check(machine.State == FirstFrameWaitState.Idle && machine.Snapshot.Detail == string.Empty, "Idle 应忽略进度");
        machine.Tick(TimeSpan.FromSeconds(30));
        machine.FirstFramePresented(TimeSpan.FromSeconds(30));
        machine.ContinueWaiting();
        Check(machine.State == FirstFrameWaitState.Idle, "Idle 应忽略 Tick/首帧/继续等待");

        machine.Start(TimeSpan.FromSeconds(50));
        // 进度阶段允许回退（LAN → WAN；直连 → 中继）
        machine.ReportProgress(new ConnectionProgress(1, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "LAN"));
        machine.ReportProgress(new ConnectionProgress(2, ConnectionStage.Punching, ConnectionPath.Unknown, null, "WAN 打洞"));
        Check(machine.Snapshot.Stage == ConnectionStage.Punching && machine.Snapshot.CandidatePath == ConnectionPath.Unknown, "阶段应允许从 LAN 回退 WAN");
        machine.ReportProgress(new ConnectionProgress(3, ConnectionStage.Direct, ConnectionPath.WanDirect, null, "WAN 直连"));
        machine.ReportProgress(new ConnectionProgress(4, ConnectionStage.Relay, ConnectionPath.Relay, null, "回退中继"));
        Check(machine.Snapshot.Stage == ConnectionStage.Relay && machine.Snapshot.CandidatePath == ConnectionPath.Relay, "阶段应允许从直连回退中继");
        // 非法阶段 WaitingFirstFrame 不得由进度直接设置
        machine.ReportProgress(new ConnectionProgress(5, ConnectionStage.WaitingFirstFrame, ConnectionPath.Relay, null, "不应设置"));
        Check(machine.Snapshot.Stage == ConnectionStage.Relay, "进度不得直接进入 WaitingFirstFrame 阶段");

        // Fading 后进度忽略
        machine.FirstFramePresented(TimeSpan.FromSeconds(55));
        machine.ReportProgress(new ConnectionProgress(6, ConnectionStage.Punching, ConnectionPath.Unknown, null, "late"));
        Check(machine.Snapshot.Stage == ConnectionStage.Relay, "Fading 后进度应忽略");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
