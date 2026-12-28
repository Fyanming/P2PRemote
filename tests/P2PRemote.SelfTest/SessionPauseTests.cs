using System.Diagnostics;
using System.Net;
using P2PRemote.Session;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.SelfTest;

/// <summary>远控中更新暂停协议自测：session.pause/paused/resume、视频与输入暂停、session.updating+bye、剪贴板暂停闸门。</summary>
internal static class SessionPauseTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class ArqPair : IAsyncDisposable
    {
        private readonly UdpDatagramLink _serverLink;
        private readonly UdpDatagramLink _clientLink;

        private ArqPair(UdpDatagramLink serverLink, UdpDatagramLink clientLink, ArqConnection host, ArqConnection controller)
        {
            _serverLink = serverLink;
            _clientLink = clientLink;
            Host = host;
            Controller = controller;
        }

        public ArqConnection Host { get; }
        public ArqConnection Controller { get; }

        public static async Task<ArqPair> CreateAsync()
        {
            var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
            var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
            Task<ArqConnection> acceptTask = ArqConnection.AcceptAsync(serverLink);
            ArqConnection controller = await ArqConnection.ConnectAsync(clientLink);
            ArqConnection host = await acceptTask;
            return new ArqPair(serverLink, clientLink, host, controller);
        }

        public async ValueTask DisposeAsync()
        {
            try { await Host.DisposeAsync(); } catch { }
            try { await Controller.DisposeAsync(); } catch { }
            try { await _serverLink.DisposeAsync(); } catch { }
            try { await _clientLink.DisposeAsync(); } catch { }
        }
    }

    public static async Task TestSessionPauseResumeAndHostUpdating()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        ArqConnection hostConn = pair.Host;
        ArqConnection controllerConn = pair.Controller;
        var options = new VideoPipelineOptions
        {
            Width = 320,
            Height = 180,
            FrameRate = 60,
            KeyFrameInterval = 30,
            BitRate = 4_000_000,
        };
        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        var injector = new RecordingInputInjector();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new RemoteSessionHost(
            hostConn,
            source,
            encoder,
            null,
            new RemoteSessionHostOptions { Version = "9.9.9" },
            inputInjector: injector,
            inputOptions: new InputHostOptions { Enabled = true });
        var controller = new RemoteSessionController(controllerConn, decoder, renderer);

        var updatingReceived = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var byeReceived = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SessionUpdatingReceived += msg => updatingReceived.TrySetResult(msg);
        controller.ByeReceived += msg => byeReceived.TrySetResult(msg);

        Task controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        await Task.Delay(50);
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token));

        var sw = Stopwatch.StartNew();
        while (controller.HostHello is null && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(20);
        }
        Assert(controller.HostHello is not null, "未收到 hello");
        Assert(controller.HostHello!.Version == "9.9.9" && controller.HostHello.AgentVersion == "9.9.9", "hello 未携带版本可选字段");
        Assert(controller.HostHello.Paused == false, "hello 初始不应处于暂停");
        Assert(controller.HostHello.Capabilities?.Contains(ControlChannel.UpdateCapability) == true, "hello 未声明 session.update.v1 能力");
        Assert(controller.HostSupportsUpdateProtocol, "控制端未识别被控端更新能力");

        sw.Restart();
        while (renderer.FramesRendered < 3 && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(20);
        }
        Assert(renderer.FramesRendered >= 3, "暂停前未收到视频帧");
        Assert(host.InputHost is not null, "被控端输入会话未创建");

        // 控制端请求暂停：被控端回执 session.paused，视频/输入暂停，信道 0 与连接保持
        bool paused = await controller.SendSessionPauseAsync("update", TimeSpan.FromSeconds(2), cts.Token);
        Assert(paused && controller.IsPaused, "未收到 session.paused 回执");
        await Task.Delay(150);
        long baseline = renderer.FramesRendered;
        await Task.Delay(350);
        long afterPause = renderer.FramesRendered;
        Assert(afterPause - baseline <= 1, $"暂停期间仍持续发送视频帧: {baseline} -> {afterPause}");
        Assert(host.InputHost!.Paused, "暂停期间被控端输入会话未暂停");
        Assert(paused, "暂停回执确认丢失");

        // 恢复：视频恢复、输入恢复
        await controller.SendSessionResumeAsync("test_resume", cts.Token);
        Assert(!controller.IsPaused, "恢复后控制端仍标记暂停");
        sw.Restart();
        while (renderer.FramesRendered < afterPause + 3 && sw.ElapsedMilliseconds < 4000)
        {
            await Task.Delay(20);
        }
        Assert(renderer.FramesRendered >= afterPause + 3, "恢复后视频未继续");
        await Task.Delay(100);
        Assert(!host.InputHost!.Paused, "恢复后被控端输入会话仍暂停");

        // 被控端即将更新：session.updating + bye(reason=updating, retryAfterMs, version)，控制端识别为更新而非断线
        await host.NotifyUpdatingAsync(TimeSpan.FromMilliseconds(1800), cts.Token);
        Task updateWinner = await Task.WhenAny(updatingReceived.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert(ReferenceEquals(updateWinner, updatingReceived.Task), "控制端未收到 session.updating");
        Task byeWinner = await Task.WhenAny(byeReceived.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert(ReferenceEquals(byeWinner, byeReceived.Task), "控制端未收到 bye(updating)");
        ControlMessage updating = await updatingReceived.Task;
        ControlMessage bye = await byeReceived.Task;
        Assert(updating.Updating == true && updating.RetryAfterMs == 1800 && updating.UpdateVersion == "9.9.9", "session.updating 可选字段错误");
        Assert(updating.UpdateRole == "host" && updating.UpdateState == "applying" && !string.IsNullOrEmpty(updating.ResumeId), "session.updating 架构字段错误");
        Assert(bye.ByeReason == "updating" && bye.Updating == true && bye.RetryAfterMs == 1800 && bye.UpdateRole == "host", "bye(updating) 可选字段错误");
        Assert(controller.HostUpdating && controller.ByeReason == "updating" && controller.HostRetryAfterMs == 1800,
            "控制端未识别被控端更新状态");

        cts.Cancel();
        try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
    }

    public static async Task TestHostInitiatedPauseAndUpdatingStates()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var options = new VideoPipelineOptions
        {
            Width = 320,
            Height = 180,
            FrameRate = 60,
            KeyFrameInterval = 30,
            BitRate = 4_000_000,
        };
        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        var injector = new RecordingInputInjector();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new RemoteSessionHost(
            pair.Host,
            source,
            encoder,
            null,
            new RemoteSessionHostOptions { Version = "9.9.9" },
            inputInjector: injector,
            inputOptions: new InputHostOptions { Enabled = true });
        var controller = new RemoteSessionController(pair.Controller, decoder, renderer, agentVersion: "9.9.9");
        var pauseEvent = new SemaphoreSlim(0, 4);
        var resumeEvent = new SemaphoreSlim(0, 4);
        var updatingQueue = new System.Collections.Concurrent.ConcurrentQueue<ControlMessage>();
        var updatingEvent = new SemaphoreSlim(0, 8);
        var byeTcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SessionPauseReceived += _ => pauseEvent.Release();
        controller.SessionResumed += _ => resumeEvent.Release();
        controller.SessionUpdatingReceived += msg => { updatingQueue.Enqueue(msg); updatingEvent.Release(); };
        controller.ByeReceived += msg => byeTcs.TrySetResult(msg);

        Task controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        await Task.Delay(50);
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token));
        var sw = Stopwatch.StartNew();
        while (controller.HostHello is null && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(20);
        }
        Assert(controller.HostHello is not null, "未收到 hello");
        sw.Restart();
        while (renderer.FramesRendered < 3 && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(20);
        }
        Assert(renderer.FramesRendered >= 3, "暂停前未收到视频帧");

        // 被控端发起 session.pause → 控制端回 session.paused → 双方暂停视频/输入
        bool paused = await host.SendSessionPauseAsync("update", TimeSpan.FromSeconds(2), "9.9.9", cts.Token);
        Assert(paused && controller.IsPaused, "被控端发起 session.pause 未完成握手");
        Assert(await pauseEvent.WaitAsync(TimeSpan.FromSeconds(2)), "控制端未触发 SessionPauseReceived");
        await Task.Delay(150);
        long baseline = renderer.FramesRendered;
        await Task.Delay(350);
        Assert(renderer.FramesRendered - baseline <= 1, "被控端暂停后控制端仍收到视频帧");
        Assert(host.InputHost!.Paused, "被控端本机输入未暂停");

        // 被控端广播 downloading（带进度）→ applying → session.resume 恢复
        await host.SendSessionUpdatingAsync("downloading", 42, "9.9.9", null, cts.Token);
        Assert(await updatingEvent.WaitAsync(TimeSpan.FromSeconds(2)), "控制端未收到 downloading 状态");
        Assert(updatingQueue.TryDequeue(out ControlMessage? downloading) && downloading is not null, "downloading 消息缺失");
        Assert(downloading!.UpdateRole == "host" && downloading.UpdateState == "downloading" && downloading.UpdateProgress == 42
            && downloading.UpdateVersion == "9.9.9", "被控端 downloading 状态字段错误");

        await host.SendSessionUpdatingAsync("applying", null, "9.9.9", 1800, cts.Token);
        Assert(await updatingEvent.WaitAsync(TimeSpan.FromSeconds(2)), "控制端未收到 applying 状态");
        Assert(updatingQueue.TryDequeue(out ControlMessage? applying) && applying is not null, "applying 消息缺失");
        Assert(applying!.UpdateState == "applying" && applying.RetryAfterMs == 1800 && applying.UpdateRole == "host", "被控端 applying 状态字段错误");
        Assert(controller.HostUpdating, "控制端未切换为被控端更新中");

        await host.SendSessionResumeAsync("update_failed", cts.Token);
        Assert(await resumeEvent.WaitAsync(TimeSpan.FromSeconds(2)), "控制端未收到 session.resume");
        Assert(!controller.IsPaused, "恢复后控制端仍暂停");
        await Task.Delay(100);
        Assert(!host.InputHost.Paused, "恢复后被控端输入仍暂停");

        // bye(updating) 计划内告别
        await host.SendByeUpdatingAsync(TimeSpan.FromMilliseconds(1800), cts.Token);
        Task byeWinner = await Task.WhenAny(byeTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert(ReferenceEquals(byeWinner, byeTcs.Task), "控制端未收到 bye(updating)");
        ControlMessage bye = await byeTcs.Task;
        Assert(bye.ByeReason == "updating" && bye.UpdateRole == "host" && bye.RetryAfterMs == 1800, "bye(updating) 字段错误");

        cts.Cancel();
        try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
    }

    public static async Task TestClipboardPauseGate()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        ArqConnection hostConn = pair.Host;
        ArqConnection clientConn = pair.Controller;
        var hostPause = new SessionPauseState();
        var clientPause = new SessionPauseState();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var host = new ClipboardSession(
            hostConn,
            "222222222",
            new ClipboardSessionOptions { SameAccount = true, ReassemblyTimeoutMs = 3000 },
            pause: hostPause);
        await using var client = new ClipboardSession(
            clientConn,
            "111111111",
            new ClipboardSessionOptions { SameAccount = true },
            pause: clientPause);
        var received = new SemaphoreSlim(0, 4);
        host.ContentReceived += (_, _) => received.Release();
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token));
        Task clientTask = Task.Run(() => client.RunAsync(cts.Token));
        await Task.Delay(40);

        // 控制端暂停：SendAsync 立即拒绝（不阻塞、不假成功）
        clientPause.SetPaused(true);
        var sw = Stopwatch.StartNew();
        ClipboardSendResult clientPaused = await client.SendAsync(ClipboardPayload.FromText("paused-by-client"), ct: cts.Token);
        Assert(clientPaused.Status == ClipboardSendStatus.Rejected && clientPaused.Reason == "session_paused",
            $"控制端暂停应主动拒绝发送: {clientPaused.Status} {clientPaused.Reason}");
        Assert(sw.ElapsedMilliseconds < 1000, $"控制端暂停拒绝不应阻塞: {sw.ElapsedMilliseconds}ms");
        Assert(!await received.WaitAsync(200), "控制端暂停时不应发出内容");
        clientPause.SetPaused(false);

        // 被控端暂停：控制端未暂停也会收到主动拒绝（Offer 被拒绝）
        hostPause.SetPaused(true);
        ClipboardSendResult hostPaused = await client.SendAsync(ClipboardPayload.FromText("paused-by-host"), ct: cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert(hostPaused.Status == ClipboardSendStatus.Rejected && hostPaused.Reason == "session_paused",
            $"被控端暂停应主动拒绝 Offer: {hostPaused.Status} {hostPaused.Reason}");
        Assert(!await received.WaitAsync(200), "被控端暂停时不应接收内容");
        hostPause.SetPaused(false);

        // 恢复后重新可用
        ClipboardSendResult result = await client.SendAsync(ClipboardPayload.FromText("resumed-clipboard-text"), ct: cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(result.Status == ClipboardSendStatus.Sent, $"恢复后剪贴板发送失败: {result.Status} {result.Reason}");
        Assert(await received.WaitAsync(TimeSpan.FromSeconds(3)), "恢复后被控端未收到剪贴板内容");

        cts.Cancel();
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        try { await clientTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }

    /// <summary>暂停 ack 必须按 resumeId 独立等待且校验 Accepted；第二次 pause 不得复用旧回执 0ms 假成功。</summary>
    public static async Task TestPauseAckResumeIdIsolation()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var options = new VideoPipelineOptions { Width = 320, Height = 180, FrameRate = 30, BitRate = 1_000_000 };
        await using var decoder = new SyntheticVideoDecoder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var renderer = new NullVideoRenderer();
        var controller = new RemoteSessionController(pair.Controller, decoder, renderer, helloTimeout: TimeSpan.FromSeconds(5));
        var peer = new ControlChannel(pair.Host);
        Task controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        try
        {
            // 等待控制端 start_video 后回 hello（声明更新协议能力），进入控制循环
            ControlMessage? start = null;
            while (start is null || start.Type != ControlMessageTypes.StartVideo)
            {
                start = await peer.ReceiveAsync(cts.Token);
                Assert(start is not null, "控制端提前断开");
            }
            await peer.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.Hello,
                Encoder = "fake",
                Width = 320,
                Height = 180,
                Fps = 30,
                Hardware = false,
                Capabilities = new[] { ControlChannel.UpdateCapability },
            }, cts.Token);
            var swWait = Stopwatch.StartNew();
            while (controller.HostHello is null && swWait.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(20);
            }
            Assert(controller.HostHello is not null, "未完成 hello 握手");

            async Task<ControlMessage> ReadSessionPauseAsync(string resumeIdMustDifferFrom = "")
            {
                while (true)
                {
                    ControlMessage? msg = await peer.ReceiveAsync(cts.Token);
                    Assert(msg is not null, "等待 session.pause 时连接断开");
                    if (msg!.Type == ControlMessageTypes.SessionPause)
                    {
                        Assert(!string.IsNullOrEmpty(msg.ResumeId), "session.pause 缺少 resumeId");
                        Assert(msg.ResumeId != resumeIdMustDifferFrom, "第二次 pause 复用了旧 resumeId");
                        return msg;
                    }
                }
            }

            // 1) 第一次 pause 对端不回执：超时返回 false（不是 0ms 假成功），且不置暂停
            var sw1 = Stopwatch.StartNew();
            bool first = await controller.SendSessionPauseAsync("update", TimeSpan.FromMilliseconds(250), cts.Token);
            sw1.Stop();
            Assert(!first && !controller.IsPaused, "未收到回执不应成功暂停");
            Assert(sw1.ElapsedMilliseconds >= 150, $"第一次 pause 不应 0ms 返回: {sw1.ElapsedMilliseconds}ms");
            ControlMessage pause1 = await ReadSessionPauseAsync();
            string resumeId1 = pause1.ResumeId!;

            // 2) 第二次 pause 到达时，收到第一次 resumeId 的迟到回执必须被忽略（不得假成功）
            Task<bool> secondTask = controller.SendSessionPauseAsync("update", TimeSpan.FromMilliseconds(350), cts.Token);
            ControlMessage pause2 = await ReadSessionPauseAsync(resumeId1);
            await peer.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionPaused,
                ResumeId = resumeId1,
                Accepted = true,
                Paused = true,
                Reason = "stale",
            }, cts.Token);
            bool second = await secondTask;
            Assert(!second && !controller.IsPaused, "迟到旧 resumeId 回执不得让第二次 pause 假成功");

            // 3) 第三次 pause：延迟 120ms 回复正确 resumeId + Accepted=true，应等待并成功
            Task<bool> thirdTask = controller.SendSessionPauseAsync("update", TimeSpan.FromMilliseconds(1000), cts.Token);
            ControlMessage pause3 = await ReadSessionPauseAsync(pause2.ResumeId!);
            var sw3 = Stopwatch.StartNew();
            await Task.Delay(120);
            await peer.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionPaused,
                ResumeId = pause3.ResumeId,
                Accepted = true,
                Paused = true,
                Reason = "update",
            }, cts.Token);
            bool third = await thirdTask;
            sw3.Stop();
            Assert(third && controller.IsPaused, "正确 resumeId + Accepted 的暂停回执应成功");
            Assert(sw3.ElapsedMilliseconds >= 80, $"pause 应在收到回执后才返回: {sw3.ElapsedMilliseconds}ms");

            // 4) session.resume 后再次 pause 收到 Accepted=false：必须返回 false 且保持未暂停
            await controller.SendSessionResumeAsync("test_reset", cts.Token);
            Assert(!controller.IsPaused, "session.resume 后本地暂停标记未复位");
            Task<bool> fourthTask = controller.SendSessionPauseAsync("update", TimeSpan.FromMilliseconds(1000), cts.Token);
            ControlMessage pause4 = await ReadSessionPauseAsync(pause3.ResumeId!);
            await peer.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionPaused,
                ResumeId = pause4.ResumeId,
                Accepted = false,
                Paused = false,
                Reason = "busy",
            }, cts.Token);
            bool fourth = await fourthTask;
            Assert(!fourth && !controller.IsPaused, "Accepted=false 的暂停回执不得成功");

            // 5) host 侧 resume 后 HostUpdating 复位
            await peer.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionUpdating,
                Updating = true,
                UpdateRole = "host",
                UpdateState = "applying",
                UpdateVersion = "9.9.9",
            }, cts.Token);
            var sw5 = Stopwatch.StartNew();
            while (!controller.HostUpdating && sw5.ElapsedMilliseconds < 2000)
            {
                await Task.Delay(10);
            }
            Assert(controller.HostUpdating, "未进入 HostUpdating 状态");
            await peer.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionResume,
                Reason = "update_failed",
            }, cts.Token);
            sw5.Restart();
            while (controller.HostUpdating && sw5.ElapsedMilliseconds < 2000)
            {
                await Task.Delay(10);
            }
            Assert(!controller.HostUpdating && controller.ByeReason is null, "session.resume 后 HostUpdating 未复位");
        }
        finally
        {
            cts.Cancel();
            try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
    }
}
