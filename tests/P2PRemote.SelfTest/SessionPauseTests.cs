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
        var pause = new SessionPauseState();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var host = new ClipboardSession(
            hostConn,
            "222222222",
            new ClipboardSessionOptions { SameAccount = true, ReassemblyTimeoutMs = 3000 },
            pause: pause);
        await using var client = new ClipboardSession(
            clientConn,
            "111111111",
            new ClipboardSessionOptions { SameAccount = true },
            pause: pause);
        var received = new SemaphoreSlim(0, 4);
        host.ContentReceived += (_, _) => received.Release();
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token));
        Task clientTask = Task.Run(() => client.RunAsync(cts.Token));
        await Task.Delay(40);

        pause.SetPaused(true);
        Task<ClipboardSendResult> sendTask = client.SendAsync(ClipboardPayload.FromText("paused-clipboard-text"), ct: cts.Token);
        await Task.Delay(250);
        Assert(!sendTask.IsCompleted, "暂停期间剪贴板发送未被暂停");
        pause.SetPaused(false);
        ClipboardSendResult result = await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(result.Status == ClipboardSendStatus.Sent, $"恢复后剪贴板发送失败: {result.Status} {result.Reason}");
        Assert(await received.WaitAsync(TimeSpan.FromSeconds(3)), "恢复后被控端未收到剪贴板内容");

        cts.Cancel();
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        try { await clientTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
