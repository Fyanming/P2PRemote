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

        // 14.9s 仍未超时；15s 进入 TimedOut
        machine.Tick(t0 + TimeSpan.FromSeconds(14.9));
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "14.9s 不应超时");
        machine.Tick(t0 + TimeSpan.FromSeconds(15));
        snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.TimedOut, "15s 应进入 TimedOut");
        Check(!snap.TimeoutAcknowledged, "首次超时未确认");
        Check(snap.IsSlow, "超时时应保留慢网标记");
        Check(snap.ConfirmedPath == ConnectionPath.Relay, "超时不应丢失已确认路径");
        Check(machine.IsOverlayVisible, "超时面板仍由覆盖层显示");

        // 超时期间继续累计耗时，不重复触发
        machine.Tick(t0 + TimeSpan.FromSeconds(20));
        Check(machine.Snapshot.Elapsed == TimeSpan.FromSeconds(20), "超时后应继续累计耗时");
        Check(machine.State == FirstFrameWaitState.TimedOut, "超时状态应保持");

        // 继续等待：仅撤超时，不重连、不重置耗时、本尝试不再自动超时
        machine.ContinueWaiting();
        snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.WaitingFirstFrame, "已连接后继续等待应回到 WaitingFirstFrame");
        Check(snap.TimeoutAcknowledged, "继续等待应置 TimeoutAcknowledged");
        Check(snap.Elapsed == TimeSpan.FromSeconds(20), "继续等待不应重置耗时");
        Check(snap.IsSlow, "继续等待应保留慢网提示");
        machine.Tick(t0 + TimeSpan.FromSeconds(45));
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "确认后本尝试不应再次自动超时");
        Check(machine.Snapshot.Elapsed == TimeSpan.FromSeconds(45), "继续等待后耗时继续累计");

        // ContinueWaiting 在非 TimedOut 状态无副作用
        machine.ContinueWaiting();
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "非 TimedOut 调用 ContinueWaiting 应无副作用");

        // 首帧 Present → Fading → Streaming；重复首帧忽略
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(46));
        Check(machine.State == FirstFrameWaitState.Fading, "首帧应进入 Fading");
        Check(machine.Snapshot.Elapsed == TimeSpan.FromSeconds(46), "首帧应记录真实耗时");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(47));
        Check(machine.State == FirstFrameWaitState.Fading, "重复首帧事件应忽略");
        machine.FadeCompleted();
        Check(machine.State == FirstFrameWaitState.Streaming, "淡出完成应进入 Streaming");
        Check(!machine.IsOverlayVisible, "Streaming 应隐藏覆盖层");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(48));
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
        machine.Tick(t0 + TimeSpan.FromSeconds(15));
        Check(machine.State == FirstFrameWaitState.TimedOut, "应进入 TimedOut");
        // 超时期间首帧到达 → 直接 Fading → Streaming（无需用户点击）
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(18));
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
        machine.Tick(t0 + TimeSpan.FromSeconds(15));
        Check(machine.State == FirstFrameWaitState.TimedOut, "连接阶段 15s 也应进入 TimedOut");
        // 超时后底层继续：ARQ 建立只更新底层阶段/路径，保持超时面板
        machine.TransportConnected(ConnectionPath.LanDirect, true, "token", t0 + TimeSpan.FromSeconds(16));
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
        machine2.Tick(t0 + TimeSpan.FromSeconds(15));
        Check(machine2.State == FirstFrameWaitState.TimedOut, "machine2 应超时");
        machine2.ContinueWaiting();
        snap = machine2.Snapshot;
        Check(snap.State == FirstFrameWaitState.Connecting, "未连接继续等待应回到 Connecting");
        Check(snap.Stage == ConnectionStage.Direct && snap.CandidatePath == ConnectionPath.LanDirect, "未连接继续等待应保留当前阶段/候选路径");
        Check(snap.TimeoutAcknowledged, "machine2 应置确认标记");
        machine2.Tick(t0 + TimeSpan.FromSeconds(30));
        Check(machine2.State == FirstFrameWaitState.Connecting, "确认后不应再次自动超时");
        machine2.TransportConnected(ConnectionPath.LanDirect, true, "token", t0 + TimeSpan.FromSeconds(31));
        Check(machine2.State == FirstFrameWaitState.WaitingFirstFrame, "继续等待后连接建立应进入 WaitingFirstFrame");
    }

    private static void TestFailureAndCancel()
    {
        var machine = new FirstFrameWaitStateMachine();
        var t0 = TimeSpan.Zero;
        machine.Start(t0);
        machine.Tick(t0 + TimeSpan.FromSeconds(16));
        machine.Fail("连接失败", "被控端离线", "请重试");
        var snap = machine.Snapshot;
        Check(snap.State == FirstFrameWaitState.Failed, "超时后失败应进入 Failed");
        Check(snap.ErrorTitle == "连接失败" && snap.ErrorMessage == "被控端离线" && snap.ErrorHint == "请重试", "失败文案应保留");
        Check(!machine.IsOverlayVisible, "Failed 应隐藏覆盖层");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(17));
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

    /// <summary>验收补充：阈值边界、首帧/超时/失败竞态、防重触发、进度/hello 边界、路径映射与重启重置。</summary>
    public static async Task TestEdgesAndRaces()
    {
        await Task.CompletedTask;

        // 1) 阈值精确边界（7.999s/8s、14.999s/15s）
        var m = new FirstFrameWaitStateMachine();
        var t0 = TimeSpan.FromSeconds(1000);
        m.Start(t0);
        m.Tick(t0 + TimeSpan.FromMilliseconds(7999));
        Check(!m.IsSlow && m.State == FirstFrameWaitState.Connecting && m.IsWaitingForFirstFrame, "7.999s 不应慢网/超时");
        m.Tick(t0 + TimeSpan.FromMilliseconds(8000));
        Check(m.IsSlow && m.State == FirstFrameWaitState.Connecting, "8.000s 应进入慢网且未超时");
        m.Tick(t0 + TimeSpan.FromMilliseconds(14999));
        Check(m.State == FirstFrameWaitState.Connecting && m.IsSlow, "14.999s 不应超时");
        m.Tick(t0 + TimeSpan.FromMilliseconds(15000));
        Check(m.State == FirstFrameWaitState.TimedOut, "15.000s 应进入超时");
        Check(m.IsOverlayVisible && m.IsWaitingForFirstFrame, "TimedOut 应显示覆盖层且仍属于等待首帧集合");
        Check(m.Snapshot.Elapsed == TimeSpan.FromSeconds(15), "超时耗时应为精确 15s");

        // 2) 自定义阈值与负时间差钳制
        var custom = new FirstFrameWaitStateMachine(new FirstFrameWaitOptions(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)));
        custom.Start(TimeSpan.FromSeconds(100));
        custom.Tick(TimeSpan.FromSeconds(90));
        Check(custom.Snapshot.Elapsed == TimeSpan.Zero && !custom.IsSlow, "时钟回退/负差值应钳制为 0 且不触发慢网");
        custom.Tick(TimeSpan.FromSeconds(102));
        Check(custom.IsSlow && custom.State == FirstFrameWaitState.Connecting, "自定义慢网阈值 2s 应生效");
        custom.Tick(TimeSpan.FromSeconds(104.999));
        Check(custom.State == FirstFrameWaitState.Connecting, "自定义超时阈值前不应超时");
        custom.Tick(TimeSpan.FromSeconds(105));
        Check(custom.State == FirstFrameWaitState.TimedOut, "自定义超时阈值 5s 应生效");

        // 3) 首帧先到：后续 Tick 不得再进入超时/Fading 不被 Tick 改变
        var early = new FirstFrameWaitStateMachine();
        early.Start(TimeSpan.Zero);
        early.TransportConnected(ConnectionPath.WanDirect, true, "same_owner", TimeSpan.FromSeconds(1));
        early.Tick(TimeSpan.FromSeconds(14.5));
        early.FirstFramePresented(TimeSpan.FromSeconds(14.5));
        Check(early.State == FirstFrameWaitState.Fading, "14.5s 首帧应进入 Fading");
        early.Tick(TimeSpan.FromSeconds(20));
        Check(early.State == FirstFrameWaitState.Fading && early.Snapshot.Elapsed == TimeSpan.FromSeconds(14.5),
            "Fading 后 Tick 不得触发超时或改变记录耗时");
        early.FadeCompleted();
        early.Tick(TimeSpan.FromSeconds(40));
        Check(early.State == FirstFrameWaitState.Streaming, "Streaming 后 Tick 应无副作用");

        // 4) 15s 边界同一时刻：超时→首帧 与 首帧→超时 两种顺序
        var tie1 = new FirstFrameWaitStateMachine();
        tie1.Start(TimeSpan.Zero);
        tie1.TransportConnected(ConnectionPath.Relay, false, "ticket", TimeSpan.FromSeconds(2));
        tie1.Tick(TimeSpan.FromSeconds(15));
        Check(tie1.State == FirstFrameWaitState.TimedOut, "tie1 应先超时");
        tie1.FirstFramePresented(TimeSpan.FromSeconds(15));
        Check(tie1.State == FirstFrameWaitState.Fading, "超时后到达的首帧应直接 Fading");
        tie1.FadeCompleted();
        Check(tie1.State == FirstFrameWaitState.Streaming, "tie1 应完成 Streaming");

        var tie2 = new FirstFrameWaitStateMachine();
        tie2.Start(TimeSpan.Zero);
        tie2.TransportConnected(ConnectionPath.Relay, false, "ticket", TimeSpan.FromSeconds(2));
        tie2.FirstFramePresented(TimeSpan.FromSeconds(15));
        Check(tie2.State == FirstFrameWaitState.Fading, "tie2 首帧先到应进入 Fading");
        tie2.Tick(TimeSpan.FromSeconds(16));
        Check(tie2.State == FirstFrameWaitState.Fading, "首帧先到后同帧 Tick 不得进入超时");

        // 5) 失败/取消竞态：超时后失败→首帧忽略；Fading 中失败→淡出完成无效；重复失败保留首个文案
        var race = new FirstFrameWaitStateMachine();
        race.Start(TimeSpan.Zero);
        race.TransportConnected(ConnectionPath.LanDirect, true, "token", TimeSpan.FromSeconds(1));
        race.Tick(TimeSpan.FromSeconds(15));
        race.Fail("连接超时", "首失败", "重试");
        Check(race.State == FirstFrameWaitState.Failed && race.Snapshot.ErrorTitle == "连接超时", "超时后失败应进入 Failed");
        race.Fail("会话异常", "次失败", "重试");
        Check(race.Snapshot.ErrorTitle == "连接超时" && race.Snapshot.ErrorMessage == "首失败", "Failed 后重复 Fail 应保留首个错误文案");
        race.FirstFramePresented(TimeSpan.FromSeconds(16));
        race.FadeCompleted();
        race.ContinueWaiting();
        Check(race.State == FirstFrameWaitState.Failed, "Failed 后首帧/淡出/继续等待均应无效");
        race.Cancel();
        Check(race.State == FirstFrameWaitState.Cancelled, "Failed 后取消应进入 Cancelled");

        var fadeFail = new FirstFrameWaitStateMachine();
        fadeFail.Start(TimeSpan.Zero);
        fadeFail.TransportConnected(ConnectionPath.WanDirect, true, "same_owner", TimeSpan.FromSeconds(1));
        fadeFail.FirstFramePresented(TimeSpan.FromSeconds(2));
        fadeFail.Fail("渲染错误", "D3D 不可用", "重试");
        fadeFail.FadeCompleted();
        fadeFail.FirstFramePresented(TimeSpan.FromSeconds(3));
        Check(fadeFail.State == FirstFrameWaitState.Failed, "Fading 中失败后淡出完成/迟到首帧不得改状态");

        // 6) Idle 边界、Start 完整重置
        var idle = new FirstFrameWaitStateMachine();
        idle.Fail("标题", "消息", "提示");
        idle.Cancel();
        idle.HostHelloReceived(1920, 1080, 60, "enc", true, null);
        Check(idle.State == FirstFrameWaitState.Idle && idle.Snapshot.ErrorTitle is null && idle.Snapshot.Detail == string.Empty,
            "Idle 应忽略 Fail/Cancel/hello");

        var reset = new FirstFrameWaitStateMachine();
        reset.Start(TimeSpan.FromSeconds(10), null);
        Check(reset.Snapshot.Detail == "正在准备连接…", "Start 未传详情应回落默认准备文案");
        reset.ReportProgress(new ConnectionProgress(1, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "正在发现局域网设备…"));
        reset.TransportConnected(ConnectionPath.LanDirect, true, "token", TimeSpan.FromSeconds(11));
        reset.Tick(TimeSpan.FromSeconds(20));
        reset.Fail("失败", "原因", "提示");
        reset.Start(TimeSpan.FromSeconds(100), "正在重试连接…");
        var rs = reset.Snapshot;
        Check(rs.State == FirstFrameWaitState.Connecting && rs.Stage == ConnectionStage.Preparing
            && rs.CandidatePath == ConnectionPath.Unknown && rs.ConfirmedPath is null
            && rs.Elapsed == TimeSpan.Zero && !rs.IsSlow && !rs.TimeoutAcknowledged
            && rs.ErrorTitle is null && rs.ErrorMessage is null && rs.ErrorHint is null
            && rs.Detail == "正在重试连接…",
            "Start 应完整重置阶段/路径/耗时/慢网/超时确认/错误文案");
        reset.ReportProgress(new ConnectionProgress(1, ConnectionStage.Punching, ConnectionPath.Unknown, null, "重新开始序号"));
        Check(reset.Snapshot.Stage == ConnectionStage.Punching, "Start 后序号应重置并接受新尝试进度");

        // 7) 防重触发：尺寸变化/重复回调不改变状态；超时确认后不再自动超时；继续等待保持阶段/耗时且不重连
        var noRetrigger = new FirstFrameWaitStateMachine();
        noRetrigger.Start(TimeSpan.Zero);
        noRetrigger.TransportConnected(ConnectionPath.Relay, false, "ticket", TimeSpan.FromSeconds(1));
        noRetrigger.FirstFramePresented(TimeSpan.FromSeconds(3));
        noRetrigger.FadeCompleted();
        for (int i = 0; i < 5; i++)
        {
            noRetrigger.FirstFramePresented(TimeSpan.FromSeconds(4 + i));
            noRetrigger.FadeCompleted();
            noRetrigger.Tick(TimeSpan.FromSeconds(10 + i));
        }
        Check(noRetrigger.State == FirstFrameWaitState.Streaming, "重复首帧/淡出/尺寸类回调不得重入等待层");

        var ack = new FirstFrameWaitStateMachine();
        ack.Start(TimeSpan.Zero);
        ack.ReportProgress(new ConnectionProgress(1, ConnectionStage.Direct, ConnectionPath.WanDirect, null, "正在建立直连…"));
        ack.Tick(TimeSpan.FromSeconds(15));
        Check(ack.State == FirstFrameWaitState.TimedOut, "未建立连接 15s 应超时");
        ack.ReportProgress(new ConnectionProgress(2, ConnectionStage.Punching, ConnectionPath.Unknown, null, "超时期间底层进度"));
        Check(ack.State == FirstFrameWaitState.TimedOut && ack.Snapshot.Detail == "超时期间底层进度",
            "超时期间（未确认路径）应更新底层进度但保持超时面板");
        ack.ContinueWaiting();
        var ackSnap = ack.Snapshot;
        Check(ackSnap.State == FirstFrameWaitState.Connecting && ackSnap.TimeoutAcknowledged
            && ackSnap.Stage == ConnectionStage.Punching && ackSnap.Elapsed == TimeSpan.FromSeconds(15),
            "未连接继续等待应回 Connecting、保留阶段与耗时");
        ack.Tick(TimeSpan.FromSeconds(60));
        Check(ack.State == FirstFrameWaitState.Connecting && ack.Snapshot.Elapsed == TimeSpan.FromSeconds(60),
            "确认继续等待后不得再次自动超时且耗时继续累计");
        ack.TransportConnected(ConnectionPath.WanDirect, true, "same_owner", TimeSpan.FromSeconds(61));
        Check(ack.State == FirstFrameWaitState.WaitingFirstFrame && ack.Snapshot.ConfirmedPath == ConnectionPath.WanDirect,
            "确认继续等待后连接建立应进入 WaitingFirstFrame 并确认路径");

        // 8) 进度/hello 边界与路径映射
        var prog = new FirstFrameWaitStateMachine();
        prog.Start(TimeSpan.Zero);
        prog.ReportProgress(new ConnectionProgress(0, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "序号0"));
        prog.ReportProgress(new ConnectionProgress(-1, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "负序号"));
        Check(prog.Snapshot.Stage == ConnectionStage.Preparing, "序号 <= 0 的进度应忽略");
        prog.ReportProgress(new ConnectionProgress(1, ConnectionStage.Preparing, ConnectionPath.Unknown, null, "正在准备连接…"));
        Check(prog.Snapshot.Stage == ConnectionStage.Preparing, "Preparing 进度应允许但显示为连接中");
        prog.ReportProgress(new ConnectionProgress(2, ConnectionStage.Punching, ConnectionPath.Unknown, null, "正在打洞探测…"));
        prog.ReportProgress(new ConnectionProgress(2, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "重复序号"));
        Check(prog.Snapshot.Stage == ConnectionStage.Punching, "重复序号进度应忽略");
        prog.HostHelloReceived(1920, 1080, 60, "enc", true, null);
        Check(prog.Snapshot.Detail == "正在打洞探测…", "未进入等待首帧阶段前 hello 不应改写详情");
        prog.TransportConnected(ConnectionPath.Relay, false, "ticket", TimeSpan.FromSeconds(2));
        prog.HostHelloReceived(null, null, null, null, null, "old host");
        Check(prog.Snapshot.Detail == "已收到被控端信息，等待视频首帧…", "hello 字段缺失也应退化为安全文案");
        prog.Tick(TimeSpan.FromSeconds(16));
        Check(prog.State == FirstFrameWaitState.TimedOut, "prog 应超时");
        var progDetailBefore = prog.Snapshot.Detail;
        prog.ReportProgress(new ConnectionProgress(3, ConnectionStage.Direct, ConnectionPath.LanDirect, null, "迟到进度"));
        Check(prog.Snapshot.Detail == progDetailBefore && prog.Snapshot.ConfirmedPath == ConnectionPath.Relay,
            "已确认路径后超时期间迟到进度不得覆盖路径/详情");
        prog.HostHelloReceived(2560, 1600, 60, "enc", true, null);
        Check(prog.Snapshot.Detail == "已收到被控端信息，等待视频首帧…" && prog.State == FirstFrameWaitState.TimedOut,
            "超时期间 hello 只更新底层详情并保持 TimedOut");
        prog.FirstFramePresented(TimeSpan.FromSeconds(17));
        prog.HostHelloReceived(1280, 720, 60, "enc", true, null);
        Check(prog.State == FirstFrameWaitState.Fading, "Fading 后 hello 不得改变状态");

        Check(ConnectionPath.LanDirect.ToDisplayName() == "LAN Direct"
            && ConnectionPath.WanDirect.ToDisplayName() == "WAN Direct"
            && ConnectionPath.Relay.ToDisplayName() == "Relay"
            && ConnectionPath.Unknown.ToDisplayName() == "链路选择中",
            "路径展示映射错误");
        Check(ConnectionPath.LanDirect.ToConnectionTypeText() == "LAN Direct"
            && ConnectionPath.WanDirect.ToConnectionTypeText() == "WAN Direct"
            && ConnectionPath.Relay.ToConnectionTypeText() == "Relay"
            && ConnectionPath.Unknown.ToConnectionTypeText() == "连接中",
            "顶栏连接类型映射错误");
        Check(ConnectionPathExtensions.FromLastPath("lan") == ConnectionPath.LanDirect
            && ConnectionPathExtensions.FromLastPath("direct") == ConnectionPath.WanDirect
            && ConnectionPathExtensions.FromLastPath("relay") == ConnectionPath.Relay
            && ConnectionPathExtensions.FromLastPath("other") == ConnectionPath.Unknown,
            "LastPath 兼容映射错误");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
