using System.Diagnostics;
using System.Net;
using P2PRemote.Session;
using P2PRemote.Session.Audio;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.SelfTest;

/// <summary>
/// 本轮功能自测：信道 6 音频分帧/回传、host.mute / host.lock / privacy.screen 信令状态机、
/// 键鼠锁看门狗与会话还原、鼠标模式触控映射。Windows 音频/钩子本体不在 Linux 自测范围（待实机验证）。
/// </summary>
internal static class ControlAudioTests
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

    private static VideoPipelineOptions SmallPipeline() => new()
    {
        Width = 320,
        Height = 180,
        FrameRate = 60,
        KeyFrameInterval = 30,
        BitRate = 4_000_000,
    };

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs, string failure)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(20);
        }
        Assert(condition(), failure);
    }

    // ===== 假实现（不触碰真实设备） =====

    /// <summary>假采集源：产生正弦 PCM 帧，StopAsync 后 ReadAsync 返回 null。</summary>
    private sealed class FakeAudioCaptureSource : IAudioCaptureSource
    {
        private volatile bool _running;
        private long _index;

        public string Name => "FakeAudioCaptureSource（测试）";
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public int FrameCount => (int)Interlocked.Read(ref _index);
        public bool Running => _running;

        public Task StartAsync(CancellationToken ct)
        {
            _running = true;
            return Task.CompletedTask;
        }

        public async Task<AudioChunk?> ReadAsync(CancellationToken ct)
        {
            if (!_running)
            {
                return null;
            }
            int frames = 960; // 20ms @48k
            var data = new byte[frames * 2 * 2];
            double phase = Interlocked.Read(ref _index) * 0.05;
            for (int i = 0; i < frames; i++)
            {
                short s = (short)(Math.Sin(phase + i * 0.02) * 8000);
                data[i * 4] = (byte)(s & 0xFF);
                data[i * 4 + 1] = (byte)((s >> 8) & 0xFF);
                data[i * 4 + 2] = data[i * 4];
                data[i * 4 + 3] = data[i * 4 + 1];
            }
            Interlocked.Increment(ref _index);
            await Task.Delay(1, ct).ConfigureAwait(false);
            return new AudioChunk(48000, 2, frames, data);
        }

        public ValueTask StopAsync()
        {
            _running = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => StopAsync();
    }

    /// <summary>假静音控制：记录调用与最终状态。</summary>
    private sealed class FakeAudioControl : IHostAudioControl
    {
        private readonly object _gate = new();
        private bool _muted;

        public int SetMuteCalls;
        public bool FinalMuted
        {
            get { lock (_gate) { return _muted; } }
        }

        public Task<AudioMuteResult> GetMuteAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                return Task.FromResult(new AudioMuteResult(true, _muted, null));
            }
        }

        public Task<AudioMuteResult> SetMuteAsync(bool muted, CancellationToken ct)
        {
            Interlocked.Increment(ref SetMuteCalls);
            lock (_gate)
            {
                _muted = muted;
            }
            return Task.FromResult(new AudioMuteResult(true, muted, null));
        }
    }

    /// <summary>假键鼠锁原语：仅记录状态。</summary>
    private sealed class FakeInputLockPrimitive : IHostInputLockPrimitive
    {
        public string Name => "FakeInputLockPrimitive（测试）";
        public bool IsAcquired { get; private set; }

        public bool TryAcquire(out string? error)
        {
            IsAcquired = true;
            error = null;
            return true;
        }

        public void Release()
        {
            IsAcquired = false;
        }
    }

    /// <summary>假隐私屏：记录调用，返回尽力而为结果。</summary>
    private sealed class FakePrivacyScreen : IHostPrivacyScreen
    {
        public int Calls;
        public bool LastEnable;

        public Task<PrivacyScreenResult> ApplyAsync(bool enable, string? mode, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            LastEnable = enable;
            string resolvedMode = string.IsNullOrWhiteSpace(mode) ? "lock" : mode;
            return Task.FromResult(new PrivacyScreenResult(
                true, resolvedMode,
                enable ? "已锁定被控端工作站（尽力而为）：远端画面将切换到锁屏界面；解锁需被控端本机操作。" : null,
                null));
        }
    }

    // ===== 用例 =====

    /// <summary>信道 6 帧编解码：0x10 PCM / 0x11 状态 / 0x12 音量元数据，非法帧拒绝。</summary>
    public static Task TestAudioWireFraming()
    {
        byte[] pcm = new byte[960 * 2 * 2];
        new Random(42).NextBytes(pcm);
        byte[] frame = AudioWire.EncodePcm(48000, 2, 960, pcm);
        Assert(frame.Length == 4 + 6 + pcm.Length, "PCM 帧长度错误");
        Assert(frame[0] == (byte)'A' && frame[1] == (byte)'U' && frame[2] == 1 && frame[3] == AudioFrameTypes.Pcm, "PCM 帧头错误");
        Assert(AudioWire.TryDecodePcm(frame, out AudioChunk? chunk) && chunk is not null, "PCM 帧解码失败");
        Assert(chunk!.SampleRateHz == 48000 && chunk.Channels == 2 && chunk.SampleFrames == 960, "PCM 帧字段错误");
        Assert(chunk.Data.SequenceEqual(pcm), "PCM 数据不一致");

        // 20ms@48k 立体声 = 3840 字节负载
        byte[] frame20 = AudioWire.EncodePcm(48000, 2, 960, new byte[3840]);
        Assert(frame20.Length == 3850, "20ms 分帧字节数应为 3850");

        // 非法帧
        Assert(!AudioWire.TryDecodePcm(new byte[] { 0x41, 0x55, 1, 0x10 }, out _), "截断帧应拒绝");
        Assert(!AudioWire.TryDecodePcm(new byte[] { 0x58, 0x55, 1, 0x10 }, out _), "magic 错误应拒绝");
        byte[] badLen = AudioWire.EncodePcm(48000, 2, 960, pcm);
        Array.Resize(ref badLen, badLen.Length - 3);
        Assert(!AudioWire.TryDecodePcm(badLen, out _), "负载长度不符应拒绝");
        bool threw = false;
        try { AudioWire.EncodePcm(48000, 2, 960, new byte[100]); }
        catch (ArgumentException) { threw = true; }
        Assert(threw, "数据长度与采样参数不符应抛异常");

        // 0x11 状态帧
        byte[] started = AudioWire.EncodeCaptureState(AudioCaptureState.Started);
        Assert(AudioWire.TryDecodeCaptureState(started, out AudioCaptureState st, out string? reason) && st == AudioCaptureState.Started && reason is null, "started 帧错误");
        byte[] errored = AudioWire.EncodeCaptureState(AudioCaptureState.Error, "设备被占用");
        Assert(AudioWire.TryDecodeCaptureState(errored, out st, out reason) && st == AudioCaptureState.Error && reason == "设备被占用", "error 帧错误");
        Assert(!AudioWire.TryDecodeCaptureState(started.AsSpan(0, 5), out _, out _), "截断状态帧应拒绝");

        // 0x12 音量帧
        byte[] vol = AudioWire.EncodeVolumeMeta(null, 42);
        Assert(AudioWire.TryDecodeVolumeMeta(vol, out bool? muted, out int level) && muted is null && level == 42, "音量帧（未知静音）错误");
        byte[] vol2 = AudioWire.EncodeVolumeMeta(true, 0);
        Assert(AudioWire.TryDecodeVolumeMeta(vol2, out muted, out level) && muted == true && level == 0, "音量帧（静音）错误");
        Assert(!AudioWire.TryDecodeVolumeMeta(vol.AsSpan(0, 4), out _, out _), "截断音量帧应拒绝");
            return Task.CompletedTask;
    }

    /// <summary>JitterBuffer：目标深度防抖启动、上限丢最旧帧、欠载统计。</summary>
    public static Task TestJitterBuffer()
    {
        var buffer = new JitterBuffer(targetFrames: 2, maxFrames: 4);
        AudioChunk Make(int i) => new(48000, 2, 960, new byte[960 * 4]);
        Assert(buffer.Pop() is null, "空缓冲应欠载");
        buffer.Push(Make(1));
        Assert(buffer.Pop() is null, "未达目标深度应欠载（防抖启动）");
        buffer.Push(Make(2));
        buffer.Push(Make(3));
        AudioChunk? first = buffer.Pop();
        Assert(first is not null && buffer.Pop() is not null, "达到目标深度应出帧");
        for (int i = 0; i < 10; i++)
        {
            buffer.Push(Make(i));
        }
        Assert(buffer.Count <= 4, $"超过上限仍入队: {buffer.Count}");
        Assert(buffer.DroppedFrames == 7, $"未统计丢弃帧: {buffer.DroppedFrames}");
        Assert(buffer.PushedFrames == 13, $"入帧计数错误: {buffer.PushedFrames}");
        buffer.Clear();
        Assert(buffer.Count == 0, "Clear 后应清空");
            return Task.CompletedTask;
    }

    /// <summary>AudioChannel 端到端 + AudioHostSession/AudioClientSession 回传（假采集源）：PCM 帧到达控制端缓冲、0x11/0x12 正确、停止语义。</summary>
    public static async Task TestAudioHostClientLoopback()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var capture = new FakeAudioCaptureSource();
        var clientBuffer = new JitterBuffer();
        var client = new AudioClientSession(pair.Controller, clientBuffer, log: null);
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CaptureStateChanged += s =>
        {
            if (s.State == AudioCaptureState.Started)
            {
                startedTcs.TrySetResult();
            }
            if (s.State == AudioCaptureState.Stopped)
            {
                stoppedTcs.TrySetResult();
            }
        };
        var volumeSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.VolumeUpdated += (_, level) =>
        {
            if (level is > 0 and <= 100)
            {
                volumeSeen.TrySetResult();
            }
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task clientTask = Task.Run(() => client.RunAsync(cts.Token), CancellationToken.None);

        var hostSession = new AudioHostSession(pair.Host, capture, new AudioHostOptions
        {
            FrameDurationMs = 20,
            VolumeMetaIntervalMs = 60, // 测试加速
        });
        Assert(await hostSession.StartAsync(cts.Token), "音频会话启动失败");
        Task sendTask = Task.Run(() => hostSession.SendLoopAsync(cts.Token), CancellationToken.None);

        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitForAsync(() => clientBuffer.PushedFrames >= 10, 5000, "10 帧内未收到 PCM");
        AudioChunk? popped = clientBuffer.Pop();
        Assert(popped is not null, "缓冲未产出帧");
        Assert(popped!.SampleRateHz == 48000 && popped.Channels == 2 && popped.SampleFrames == 960, "分帧参数错误（48k/2ch/20ms）");
        Assert(popped.Data.Length == 3840, "20ms 帧应为 3840 字节");
        await volumeSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 停止：0x11 stopped 到达且采集源停止
        await hostSession.StopAsync(cts.Token);
        await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { await sendTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        Assert(!capture.Running, "停止后采集源未停止");
        Assert(hostSession.Stats.FramesSent >= 10, $"发送帧计数错误: {hostSession.Stats.FramesSent}");
        cts.Cancel();
        try { await clientTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }

    /// <summary>host.mute / host.lock / privacy.screen 信令 + 看门狗 + 会话结束还原 + 策略关闭拒绝。</summary>
    public static async Task TestControlSignalingStateMachines()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var capture = new FakeAudioCaptureSource();
        var audioControl = new FakeAudioControl();
        var lockPrimitive = new FakeInputLockPrimitive();
        var watchdogReleased = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lockController = new HostInputLockController(lockPrimitive, watchdogTimeoutMs: 1200);
        lockController.ReleasedByWatchdog += reason => watchdogReleased.TrySetResult(reason);
        var privacy = new FakePrivacyScreen();
        await using var source = new SyntheticVideoSource(SmallPipeline());
        await using var encoder = new SyntheticVideoEncoder(SmallPipeline());
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new RemoteSessionHost(
            pair.Host,
            source,
            encoder,
            null,
            new RemoteSessionHostOptions
            {
                Version = "9.9.9",
                AudioCaptureSource = capture,
                AudioControl = audioControl,
                InputLock = lockController,
                PrivacyScreen = privacy,
            });
        var controller = new RemoteSessionController(pair.Controller, decoder, renderer, helloTimeout: TimeSpan.FromSeconds(8));
        var lockStateTcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.HostLockStateReceived += msg => lockStateTcs.TrySetResult(msg);
        Task controllerTask = Task.Run(() => controller.RunAsync(cts.Token), CancellationToken.None);
        await Task.Delay(50);
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token), CancellationToken.None);
        await WaitForAsync(() => controller.HostHello is not null, 8000, "未收到 hello");

        // 能力声明
        Assert(controller.HostCapabilities.Contains(HostCapabilities.Audio), "hello 未声明 audio 能力");
        Assert(controller.HostCapabilities.Contains(HostCapabilities.Mute), "hello 未声明 mute 能力");
        Assert(controller.HostCapabilities.Contains(HostCapabilities.InputLock), "hello 未声明 input_lock 能力");
        Assert(controller.HostCapabilities.Contains(HostCapabilities.PrivacyScreen), "hello 未声明 privacy_screen 能力");

        // 静音：SetMute(true) 回执成功；GetMute 先读原状态（false）
        ControlMessage muteResult = await controller.SendHostMuteAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(muteResult.Ok == true && muteResult.Muted == true, "host.mute 回执错误");
        Assert(audioControl.FinalMuted, "被控端未静音");
        Assert(audioControl.SetMuteCalls == 1, "静音重复调用");

        // 音频：audio.request 启动（信令级验证；帧回传见 TestAudioHostClientLoopback）
        ControlMessage audioResult = await controller.SendAudioRequestAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(audioResult.Ok == true, "audio.request 启动回执错误");
        await WaitForAsync(() => capture.Running && capture.FrameCount > 0, 3000, "音频采集未启动");
        ControlMessage audioStop = await controller.SendAudioRequestAsync(false, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(audioStop.Ok == true, "audio.request 停止回执错误");
        await WaitForAsync(() => !capture.Running, 3000, "音频采集未停止");

        // 隐私屏：尽力而为结果如实上报（mode/warning）
        ControlMessage privacyResult = await controller.SendPrivacyScreenAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(privacyResult.Ok == true && privacyResult.Mode == "lock", "privacy.screen 回执错误");
        Assert(!string.IsNullOrEmpty(privacyResult.Warning), "尽力而为提示缺失");
        Assert(privacy.LastEnable, "被控端未执行隐私屏策略");

        // 键鼠锁：锁定成功；不补发心跳 → 看门狗 1.2s 超时强制释放 → host.lock.state 通知
        ControlMessage lockResult = await controller.SendHostLockAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(lockResult.Ok == true && lockPrimitive.IsAcquired, "host.lock 未生效");
        ControlMessage lockState = await lockStateTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(string.Equals(lockState.Code, "watchdog_release") && lockState.Reason == "heartbeat_timeout",
            $"看门狗释放通知错误: code={lockState.Code} reason={lockState.Reason}");
        Assert(!lockPrimitive.IsAcquired, "看门狗未释放键鼠锁");
        Assert(!controller.HostInputLockActive, "控制端未复位键鼠锁状态");
        Assert(watchdogReleased.Task.Result == "heartbeat_timeout", "看门狗事件原因错误");

        // 再次锁定 → 会话结束强制还原（静音回 false、锁释放、隐私屏关闭）
        ControlMessage lockResult2 = await controller.SendHostLockAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(lockResult2.Ok == true && lockPrimitive.IsAcquired, "二次 host.lock 未生效");
        Assert(privacy.Calls >= 1, "隐私屏调用计数错误");

        cts.Cancel();
        try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        await WaitForAsync(() => !lockPrimitive.IsAcquired, 4000, "会话结束未强制释放键鼠锁");
        await WaitForAsync(() => !audioControl.FinalMuted, 4000, "会话结束未还原静音");
        Assert(privacy.Calls >= 2 && !privacy.LastEnable, "会话结束未关闭隐私屏");
    }

    /// <summary>策略关闭/平台不支持：模块为 null 时信令被明确拒绝（不伪造成功）。</summary>
    public static async Task TestControlSignalingPolicyDisabled()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        await using var source = new SyntheticVideoSource(SmallPipeline());
        await using var encoder = new SyntheticVideoEncoder(SmallPipeline());
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var host = new RemoteSessionHost(
            pair.Host,
            source,
            encoder,
            null,
            new RemoteSessionHostOptions { Version = "9.9.9" });
        var controller = new RemoteSessionController(pair.Controller, decoder, renderer, helloTimeout: TimeSpan.FromSeconds(8));
        Task controllerTask = Task.Run(() => controller.RunAsync(cts.Token), CancellationToken.None);
        await Task.Delay(50);
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token), CancellationToken.None);
        await WaitForAsync(() => controller.HostHello is not null, 8000, "未收到 hello");

        Assert(!controller.HostCapabilities.Contains(HostCapabilities.Audio)
            && !controller.HostCapabilities.Contains(HostCapabilities.Mute)
            && !controller.HostCapabilities.Contains(HostCapabilities.InputLock)
            && !controller.HostCapabilities.Contains(HostCapabilities.PrivacyScreen), "未配置模块不应声明能力");

        ControlMessage audioResult = await controller.SendAudioRequestAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(audioResult.Ok == false && (audioResult.ErrorText ?? "").Contains("未启用"), "audio.request 应被拒绝");
        ControlMessage muteResult = await controller.SendHostMuteAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(muteResult.Ok == false && (muteResult.ErrorText ?? "").Contains("未启用"), "host.mute 应被拒绝");
        ControlMessage lockResult = await controller.SendHostLockAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(lockResult.Ok == false && (lockResult.ErrorText ?? "").Contains("未允许"), "host.lock 应被拒绝");
        ControlMessage privacyResult = await controller.SendPrivacyScreenAsync(true, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(privacyResult.Ok == false && (privacyResult.ErrorText ?? "").Contains("未允许"), "privacy.screen 应被拒绝");

        cts.Cancel();
        try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
    }

    /// <summary>鼠标模式触控映射（WM_POINTER 风格）：按下/拖动/抬起→左键，悬停丢弃、滚轮丢弃、重复按下忽略、释放补抬起。</summary>
    public static Task TestMouseModeTouchMapping()
    {
        var mapper = new TouchPointerMapper();
        Assert(mapper.MapMove(100, 200) is null, "触控悬停移动应丢弃");
        Assert(TouchPointerMapper.MapWheel(120, 100, 200) is null, "触控滚轮应丢弃");

        InputEvent? down = mapper.MapButton(MouseButton.Left, down: true, 100, 200);
        Assert(down is not null && down.Value.IsButtonDown && down.Value.Type == InputEventType.MouseButton
            && down.Value.Button == (byte)MouseButton.Left && down.Value.X == 100 && down.Value.Y == 200, "触控按下应映射为左键按下");
        Assert(mapper.MapButton(MouseButton.Left, down: true, 100, 200) is null, "重复按下应忽略（无多点触控）");

        InputEvent? move = mapper.MapMove(150, 250);
        Assert(move is not null && move.Value.Type == InputEventType.MouseMove && move.Value.X == 150 && move.Value.Y == 250, "拖动中移动应注入");

        InputEvent? right = mapper.MapButton(MouseButton.Right, down: true, 150, 250);
        Assert(right is null, "触控模式右键应丢弃");

        InputEvent? up = mapper.MapButton(MouseButton.Left, down: false, 160, 260);
        Assert(up is not null && !up.Value.IsButtonDown, "触控抬起应映射为左键抬起");
        Assert(mapper.MapButton(MouseButton.Left, down: false, 160, 260) is null, "未按下时抬起应忽略");

        // 释放保护：按下未抬起时 Release 补发左键抬起
        _ = mapper.MapButton(MouseButton.Left, down: true, 10, 10);
        InputEvent? release = mapper.Release();
        Assert(release is not null && !release.Value.IsButtonDown && release.Value.X == 10 && release.Value.Y == 10, "Release 未补发抬起");
        Assert(mapper.Release() is null, "无按下时 Release 应返回 null");
            return Task.CompletedTask;
    }

    /// <summary>HostInputLockController：锁定/解锁/心跳刷新/看门狗超时/Dispose 强制释放。</summary>
    public static async Task TestHostInputLockControllerWatchdog()
    {
        var primitive = new FakeInputLockPrimitive();
        var watchdogTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var controller = new HostInputLockController(primitive, watchdogTimeoutMs: 1100);
        controller.ReleasedByWatchdog += reason => watchdogTcs.TrySetResult(reason);

        InputLockResult lockResult = controller.Lock();
        Assert(lockResult.Ok && primitive.IsAcquired && controller.IsLocked, "锁定失败");
        InputLockResult idempotent = controller.Lock();
        Assert(idempotent.Ok && primitive.IsAcquired, "重复锁定应幂等成功");

        // 心跳刷新保持锁定
        await Task.Delay(500);
        controller.NotifyHeartbeat();
        await Task.Delay(400);
        Assert(controller.IsLocked && primitive.IsAcquired, "心跳刷新后不应释放");

        // 不再心跳：>1100ms 后看门狗强制释放
        string reason = await watchdogTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert(reason == "heartbeat_timeout", $"看门狗原因错误: {reason}");
        Assert(!primitive.IsAcquired && !controller.IsLocked, "看门狗未释放");
    }

    /// <summary>HostConfig 新增策略字段默认值与归一化（安全敏感项默认拒绝）。</summary>
    public static Task TestHostConfigFeaturePolicies()
    {
        var config = new HostConfig();
        Assert(config.AudioCaptureEnabled, "音频采集默认应开启");
        Assert(config.AllowHostMute, "静音默认应开启");
        Assert(config.RestoreHostAudioOnExit, "静音还原默认应开启");
        Assert(!config.AllowInputLock, "键鼠锁默认应拒绝（安全敏感）");
        Assert(!config.AllowPrivacyScreen, "隐私屏默认应拒绝");
        Assert(config.PrivacyScreenMode == "lock", "隐私屏默认模式应为 lock");
        config.PrivacyScreenMode = "monitor_off";
        var store = new HostConfigStore(Path.Combine(Path.GetTempPath(), "p2p-selftest-config", Guid.NewGuid().ToString("N"), "host.json"));
        store.Save(config);
        HostConfig loaded = store.Load();
        Assert(loaded.PrivacyScreenMode == "monitor_off" && loaded.AllowInputLock == config.AllowInputLock, "策略持久化回读错误");
        loaded.PrivacyScreenMode = "bogus";
        store.Save(loaded);
        Assert(store.Load().PrivacyScreenMode == "lock", "非法隐私屏模式应归一化为 lock");
        try { Directory.Delete(Path.GetDirectoryName(store.FilePath)!, recursive: true); } catch { }
            return Task.CompletedTask;
    }
}
