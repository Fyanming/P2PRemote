using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.SelfTest;

/// <summary>开机自启架构（协议/IPC/首帧桌面等待/服务-助手桌面状态流转/旧客户端兼容）跨平台自测。</summary>
internal static class AutostartTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static Task TestControlProtocolExtensions()
    {
        var clientHello = new ControlMessage
        {
            Type = ControlMessageTypes.ClientHello,
            ProtocolVersion = ControlChannel.ExtendedProtocolVersion,
            Capabilities = new[] { "desktop_state", "sas", "waiting_desktop" },
        };
        string json = JsonSerializer.Serialize(clientHello, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        ControlMessage? parsed = JsonSerializer.Deserialize<ControlMessage>(json);
        Check(parsed is not null && parsed.Type == "client_hello" && parsed.ProtocolVersion == 2
            && parsed.Capabilities is { Length: 3 } && parsed.Capabilities.Contains("sas"), "client_hello 序列化/反序列化失败");

        var desktopState = new ControlMessage
        {
            Type = ControlMessageTypes.DesktopState,
            DesktopState = new DesktopStateWire
            {
                State = "waiting_for_login",
                Reason = "no_active_console_session",
                DesktopKind = "none",
                DesktopName = null,
                SecureDesktop = false,
                CaptureSource = "none",
                HelperGeneration = 3,
                InputAvailable = false,
                ClipboardAvailable = false,
                RetryAfterMs = 1000,
            },
            Capabilities = new[] { "desktop_state", "sas" },
        };
        string dsJson = JsonSerializer.Serialize(desktopState, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        ControlMessage? dsParsed = JsonSerializer.Deserialize<ControlMessage>(dsJson);
        Check(dsParsed?.DesktopState is not null
            && dsParsed.DesktopState.State == "waiting_for_login"
            && dsParsed.DesktopState.Reason == "no_active_console_session"
            && dsParsed.DesktopState.HelperGeneration == 3
            && dsParsed.DesktopState.RetryAfterMs == 1000
            && dsParsed.Capabilities?.Contains("sas") == true, "desktop_state 字段不完整");

        string helloJson = "{\"type\":\"hello\",\"protocolVersion\":1,\"role\":\"host\",\"width\":2560,\"height\":1600,\"fps\":60,\"codec\":\"H264\",\"hardware\":true,\"encoder\":\"AMDh264Encoder\",\"desktopState\":{\"state\":\"active\",\"desktopKind\":\"default\",\"secureDesktop\":false,\"captureSource\":\"dxgi\",\"helperGeneration\":3},\"capabilities\":[\"desktop_state\",\"sas\",\"dxgi\",\"gdi\"],\"futureField\":123}";
        ControlMessage? hello = JsonSerializer.Deserialize<ControlMessage>(helloJson);
        Check(hello?.DesktopState?.State == "active" && hello.Capabilities?.Contains("dxgi") == true
            && hello.Width == 2560 && hello.Fps == 60, "hello 扩展字段/未知字段忽略失败");

        var err = new ControlMessage
        {
            Type = ControlMessageTypes.Error,
            Code = "desktop_unavailable",
            Message = "等待用户登录 / 无可用桌面",
            Retryable = true,
        };
        ControlMessage? errParsed = JsonSerializer.Deserialize<ControlMessage>(JsonSerializer.Serialize(err));
        Check(errParsed?.Code == "desktop_unavailable" && errParsed.Retryable == true, "error.code/retryable 序列化失败");

        var sas = new ControlMessage { Type = ControlMessageTypes.InputSas, RequestId = "17" };
        var sasResult = new ControlMessage { Type = ControlMessageTypes.InputSasResult, RequestId = "17", Ok = true };
        Check(JsonSerializer.Deserialize<ControlMessage>(JsonSerializer.Serialize(sas))?.Type == "input.sas", "input.sas 类型错误");
        Check(JsonSerializer.Deserialize<ControlMessage>(JsonSerializer.Serialize(sasResult))?.Ok == true, "input.sas.result 类型错误");
        return Task.CompletedTask;
    }

    public static Task TestFirstFrameWaitDesktopState()
    {
        TimeSpan t0 = TimeSpan.FromSeconds(10);
        var machine = new FirstFrameWaitStateMachine();
        machine.Start(t0, "正在准备连接…");
        machine.TransportConnected(ConnectionPath.WanDirect, true, "token", t0 + TimeSpan.FromSeconds(1));
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame, "ARQ 建立后应进入 WaitingFirstFrame");

        machine.DesktopWaiting("waiting_for_login", "no_active_console_session", "none", 1000, t0 + TimeSpan.FromSeconds(2), "等待被控端用户登录或桌面可用…");
        Check(machine.State == FirstFrameWaitState.WaitingForDesktop && machine.IsOverlayVisible && machine.IsWaitingForDesktop, "应进入 WaitingForDesktop");
        Check(machine.Snapshot.DesktopState == "waiting_for_login" && machine.Snapshot.DesktopReason == "no_active_console_session", "等待桌面快照字段缺失");

        // 等待桌面期间不触发 8s 慢网与 15s 首帧超时（即使等待数分钟）
        machine.Tick(t0 + TimeSpan.FromSeconds(120));
        Check(machine.State == FirstFrameWaitState.WaitingForDesktop, "等待桌面期间不应超时");
        Check(!machine.IsSlow && !machine.TimeoutAcknowledged, "等待桌面期间不应显示慢网提示");

        // 恢复 active：回到等待首帧并重置计时；随后正常 15s 超时仍生效
        machine.DesktopActive(t0 + TimeSpan.FromSeconds(121));
        Check(machine.State == FirstFrameWaitState.WaitingFirstFrame && !machine.IsWaitingForDesktop, "桌面恢复后应回到 WaitingFirstFrame");
        machine.Tick(t0 + TimeSpan.FromSeconds(121 + 8));
        Check(machine.IsSlow && machine.State == FirstFrameWaitState.WaitingFirstFrame, "恢复后 8s 应进入慢网提示");
        machine.Tick(t0 + TimeSpan.FromSeconds(121 + 15));
        Check(machine.State == FirstFrameWaitState.TimedOut, "恢复后 15s 应正常超时");

        // 流媒体中切换桌面：Streaming → WaitingForDesktop（显示切换覆盖层，不显示旧帧）
        var streaming = new FirstFrameWaitStateMachine();
        streaming.Start(t0);
        streaming.TransportConnected(ConnectionPath.LanDirect, true, "token", t0);
        streaming.FirstFramePresented(t0 + TimeSpan.FromSeconds(1));
        streaming.FadeCompleted();
        Check(streaming.State == FirstFrameWaitState.Streaming && !streaming.IsOverlayVisible, "应先进入 Streaming");
        streaming.DesktopWaiting("switching", "desktop_changed", "none", 500, t0 + TimeSpan.FromSeconds(2), "被控端正在切换桌面…");
        Check(streaming.State == FirstFrameWaitState.WaitingForDesktop && streaming.IsOverlayVisible, "流媒体中切换桌面应重新显示等待覆盖层");
        streaming.FirstFramePresented(t0 + TimeSpan.FromSeconds(3));
        Check(streaming.State == FirstFrameWaitState.Fading, "桌面恢复首帧后应淡出");
        return Task.CompletedTask;
    }

    public static async Task TestHelperPipeCodec()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");
        var frame = new HelperPipeFrame
        {
            Type = HelperMessageType.VideoFrame,
            Flags = HelperPipeFlags.KeyFrame,
            Generation = 0x11223344,
            RequestId = 0x0102030405060708,
            Sequence = 42,
            Payload = payload,
        };
        byte[] encoded = HelperPipeProtocol.Encode(frame);
        Check(encoded.Length == HelperPipeProtocol.HeaderSize + payload.Length, "IPC 编码长度错误");
        Check(encoded[0] == (byte)'P' && encoded[1] == (byte)'P' && encoded[2] == (byte)'H' && encoded[3] == (byte)'I', "IPC magic 应为 PPHI");
        Check(BitConverter.ToUInt16(encoded, 4) == HelperPipeProtocol.CurrentVersion, "IPC 版本字段错误");
        Check(HelperPipeProtocol.TryDecodeHeader(encoded.AsSpan(0, 36), out var type, out var flags, out uint gen,
            out ulong req, out ulong seq, out int len, out string? err), $"IPC 头解码失败: {err}");
        Check(type == HelperMessageType.VideoFrame && flags == HelperPipeFlags.KeyFrame && gen == 0x11223344
            && req == 0x0102030405060708 && seq == 42 && len == payload.Length, "IPC 头字段不匹配");

        using var ms = new MemoryStream(encoded);
        HelperPipeFrame? read = await HelperPipeProtocol.ReadFrameAsync(ms);
        Check(read is not null && read.Type == frame.Type && read.Generation == frame.Generation
            && read.RequestId == frame.RequestId && read.Sequence == frame.Sequence
            && read.Payload.SequenceEqual(payload), "IPC 流式读写不一致");

        byte[] badMagic = (byte[])encoded.Clone();
        badMagic[0] = 0;
        Check(!HelperPipeProtocol.TryDecodeHeader(badMagic.AsSpan(0, 36), out _, out _, out _, out _, out _, out _, out _), "错误 magic 应被拒绝");
        byte[] badVersion = (byte[])encoded.Clone();
        badVersion[4] = 99;
        Check(!HelperPipeProtocol.TryDecodeHeader(badVersion.AsSpan(0, 36), out _, out _, out _, out _, out _, out _, out _), "错误版本应被拒绝");
        byte[] badLength = (byte[])encoded.Clone();
        BitConverter.GetBytes((uint)(HelperPipeProtocol.MaxPayloadLength + 1)).CopyTo(badLength, 32);
        Check(!HelperPipeProtocol.TryDecodeHeader(badLength.AsSpan(0, 36), out _, out _, out _, out _, out _, out _, out _), "超限负载应被拒绝");
        byte[] badReserved = (byte[])encoded.Clone();
        badReserved[10] = 1;
        Check(!HelperPipeProtocol.TryDecodeHeader(badReserved.AsSpan(0, 36), out _, out _, out _, out _, out _, out _, out _), "非零 reserved 应被拒绝");

        var video = new EncodedVideoFrame
        {
            Codec = VideoCodec.H264,
            Flags = VideoFrameFlags.KeyFrame,
            Width = 1920,
            Height = 1080,
            Sequence = 7,
            PtsUs = 123456789,
            Payload = new byte[] { 1, 2, 3, 4, 5 },
        };
        byte[] vp = HelperVideoFramePayload.Encode(video);
        Check(vp.Length == HelperVideoFramePayload.HeaderSize + 5, "video_frame 长度错误");
        Check(HelperVideoFramePayload.TryDecode(vp, out EncodedVideoFrame? decoded, out string? vErr) && decoded is not null, $"video_frame 解码失败: {vErr}");
        Check(decoded!.Codec == VideoCodec.H264 && decoded.IsKeyFrame && decoded.Width == 1920 && decoded.Height == 1080
            && decoded.Sequence == 7 && decoded.PtsUs == 123456789 && decoded.Payload.SequenceEqual(video.Payload), "video_frame 字段不匹配");
        Check(!HelperVideoFramePayload.TryDecode(new byte[10], out _, out _), "过短 video_frame 应被拒绝");

        ClipboardPayload textPayload = ClipboardPayload.FromText("hello-剪贴板", isSensitive: true);
        byte[] cp = HelperClipboardPayload.Encode(textPayload);
        Check(HelperClipboardPayload.TryDecode(cp, out ClipboardPayload? decodedText, out string? cErr)
            && decodedText is not null && decodedText.Text == "hello-剪贴板" && decodedText.IsSensitive, $"剪贴板文本 IPC 编解码失败: {cErr}");
        byte[] tampered = (byte[])cp.Clone();
        tampered[^1] ^= 0x01;
        Check(!HelperClipboardPayload.TryDecode(tampered, out _, out _), "剪贴板哈希篡改应被拒绝");
        byte[] tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==");
        ClipboardPayload pngPayload = ClipboardPayload.FromPng(tinyPng);
        byte[] pngEncoded = HelperClipboardPayload.Encode(pngPayload);
        Check(HelperClipboardPayload.TryDecode(pngEncoded, out ClipboardPayload? decodedPng, out string? pErr)
            && decodedPng is not null && decodedPng.Kind == ClipboardContentKind.Png && decodedPng.Data.SequenceEqual(tinyPng), $"剪贴板 PNG IPC 编解码失败: {pErr}");
    }

    public static async Task TestHostDesktopStateFlow()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        var provider = new FakeDesktopMediaProvider(HostDesktopState.WaitingForLogin("no_active_console_session"));
        IHostDesktopSession desktopSession = await provider.OpenSessionAsync(default);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var host = new RemoteSessionHost(
            hostConn,
            provider,
            desktopSession,
            msg => Console.WriteLine("       [host] " + msg),
            new RemoteSessionHostOptions(),
            inputInjector: new RecordingInputInjector(),
            inputOptions: new InputHostOptions());

        var renderer = new CountingRenderer();
        var controller = new RemoteSessionController(
            controllerConn,
            new SyntheticVideoDecoder(),
            renderer,
            msg => Console.WriteLine("       [ctrl] " + msg),
            helloTimeout: Timeout.InfiniteTimeSpan);
        var states = new ConcurrentQueue<DesktopStateWire>();
        controller.DesktopStateReceived += s => states.Enqueue(s);
        int hellos = 0;
        controller.HostHelloReceived += _ => Interlocked.Increment(ref hellos);

        Task<HostSessionStats> hostTask = Task.Run(() => host.RunAsync(cts.Token));
        Task<ControllerSessionStats> controllerTask = Task.Run(() => controller.RunAsync(cts.Token));

        // 新控制端连接无桌面/等待登录 -> 保持连接等待，不发送 hello
        await WaitUntilAsync(() => states.Any(s => s.State == "waiting_for_login"), TimeSpan.FromSeconds(5), "未收到 waiting_for_login desktop_state");
        Check(Volatile.Read(ref hellos) == 0, "无桌面时不应发送 hello");
        Check(controller.HostHello is null, "无桌面时不应有 hello 元数据");

        // 桌面恢复 active -> 自动发 hello + 首帧
        provider.SetState(new HostDesktopState(HostDesktopStateKind.Active, null, "default", "Default", false, "dxgi", 2, true, true));
        await WaitUntilAsync(() => Volatile.Read(ref hellos) >= 1 && renderer.Frames > 0, TimeSpan.FromSeconds(6), "桌面恢复后未收到 hello/首帧");
        Check(controller.HostCapabilities.Contains("sas"), "hello/desktop_state 应声明 sas 能力");

        // 同会话输入桌面切换（Default→Winlogon）：switching -> 暂停/清旧帧；恢复后新 hello + 新帧
        int framesBeforeSwitch = renderer.Frames;
        provider.SetState(new HostDesktopState(HostDesktopStateKind.Switching, "desktop_changed", "none", null, false, "none", 2, false, false, 500));
        await WaitUntilAsync(() => states.Any(s => s.State == "switching"), TimeSpan.FromSeconds(4), "切换桌面未收到 switching");
        await Task.Delay(250);
        int framesAfterSwitch = renderer.Frames;
        Check(framesAfterSwitch - framesBeforeSwitch <= 2, $"切换桌面后仍持续渲染旧帧（{framesBeforeSwitch}→{framesAfterSwitch}）");

        provider.SetState(new HostDesktopState(HostDesktopStateKind.Active, null, "winlogon", "Winlogon", true, "dxgi", 2, true, true));
        await WaitUntilAsync(() => Volatile.Read(ref hellos) >= 2 && renderer.Frames > framesAfterSwitch, TimeSpan.FromSeconds(6), "切换后未恢复新 hello/视频帧");
        Check(states.Any(s => s.State == "active" && s.DesktopKind == "winlogon" && s.SecureDesktop == true), "应收到 winlogon active 状态");

        // Ctrl+Alt+Del：服务能力声明 -> input.sas -> SendSAS -> input.sas.result；1 次/秒限频
        ControlMessage sas1 = await controller.SendSasAsync(cts.Token);
        Check(sas1.Ok == true && provider.SasCalls == 1, $"首次 Ctrl+Alt+Del 应成功: ok={sas1.Ok} err={sas1.ErrorText} calls={provider.SasCalls}");
        ControlMessage sas2 = await controller.SendSasAsync(cts.Token);
        Check(sas2.Ok == false && provider.SasCalls == 1, $"1 秒内重复 Ctrl+Alt+Del 应被限频拒绝: ok={sas2.Ok} calls={provider.SasCalls}");

        cts.Cancel();
        try
        {
            await controllerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }
        try
        {
            await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }
        await host.DisposeAsync();
        await desktopSession.DisposeAsync();
    }

    public static async Task TestLegacyClientRejectedWithoutDesktop()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        var provider = new FakeDesktopMediaProvider(HostDesktopState.WaitingForLogin("no_active_console_session"));
        IHostDesktopSession desktopSession = await provider.OpenSessionAsync(default);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var host = new RemoteSessionHost(hostConn, provider, desktopSession, null, new RemoteSessionHostOptions(),
            inputInjector: null, inputOptions: null);
        var controller = new RemoteSessionController(controllerConn, new SyntheticVideoDecoder(), new NullVideoRenderer(), null,
            helloTimeout: TimeSpan.FromSeconds(5))
        {
            LegacyMode = true,
        };
        Task<HostSessionStats> hostTask = Task.Run(() => host.RunAsync(cts.Token));
        string? errorText = null;
        try
        {
            await controller.RunAsync(cts.Token);
        }
        catch (Exception ex)
        {
            errorText = ex.Message;
        }
        Check(errorText is not null && errorText.Contains("等待用户登录", StringComparison.Ordinal),
            $"旧控制端无桌面应收到明确 error 文本并断开，实际: {errorText ?? "未抛错"}");
        await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
        await host.DisposeAsync();
        await desktopSession.DisposeAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string error)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(25);
        }
        throw new Exception(error);
    }

    private sealed class CountingRenderer : IVideoRenderer
    {
        private int _frames;
        public int Frames => Volatile.Read(ref _frames);
        public string Name => "CountingRenderer";
        public void Render(DecodedVideoFrame frame)
        {
            Interlocked.Increment(ref _frames);
        }
        public void Dispose()
        {
        }
    }

    private sealed class FakeDesktopMediaProvider : IHostDesktopMediaProvider
    {
        private int _sasCalls;
        public FakeDesktopMediaProvider(HostDesktopState initial)
        {
            CurrentState = initial;
        }
        public HostDesktopState CurrentState { get; private set; }
        public string[] Capabilities { get; } = { HostCapabilities.DesktopState, HostCapabilities.Sas, HostCapabilities.Dxgi, HostCapabilities.Gdi };
        public event Action<HostDesktopState>? DesktopStateChanged;
        public int SasCalls => Volatile.Read(ref _sasCalls);
        public int ReleaseCalls { get; private set; }

        public void SetState(HostDesktopState state)
        {
            CurrentState = state;
            DesktopStateChanged?.Invoke(state);
        }

        public Task<IHostDesktopSession> OpenSessionAsync(CancellationToken ct) =>
            Task.FromResult<IHostDesktopSession>(new FakeSession(this));

        public Task<SasResult> SendSasAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _sasCalls);
            return Task.FromResult(new SasResult(true));
        }

        public Task RequestInputReleaseAsync(CancellationToken ct = default)
        {
            ReleaseCalls++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSession : IHostDesktopSession
    {
        private readonly FakeDesktopMediaProvider _provider;
        public FakeSession(FakeDesktopMediaProvider provider) => _provider = provider;
        public HostDesktopState State => _provider.CurrentState;
        public IInputInjector? InputInjector => null;
        public IHostClipboardBridge? ClipboardBridge => null;
        public IHostDisplayController? DisplayControl => null;
        public Task<IHostVideoSession> StartVideoAsync(VideoPipelineOptions pipeline, CancellationToken ct) =>
            Task.FromResult<IHostVideoSession>(new FakeVideoSession(pipeline));
        public Task StopVideoAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RequestInputReleaseAsync(CancellationToken ct = default) => _provider.RequestInputReleaseAsync(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeVideoSession : IHostVideoSession
    {
        private readonly VideoPipelineOptions _pipeline;
        private readonly SyntheticVideoSource _source;
        private readonly SyntheticVideoEncoder _encoder;
        private bool _disposed;
        public FakeVideoSession(VideoPipelineOptions pipeline)
        {
            _pipeline = new VideoPipelineOptions
            {
                Width = 320,
                Height = 180,
                FrameRate = 30,
                BitRate = 2_000_000,
                KeyFrameInterval = 15,
            };
            _source = new SyntheticVideoSource(_pipeline);
            _encoder = new SyntheticVideoEncoder(_pipeline);
        }
        public VideoFormat Format => _source.Format;
        public string Codec => _encoder.Codec.ToString();
        public string EncoderName => _encoder.Name;
        public bool IsHardware => _encoder.IsHardware;
        public string? FallbackReason => _encoder.FallbackReason;
        public string CaptureSource => "dxgi";
        public HostDesktopState DesktopState => new(HostDesktopStateKind.Active, null, "default", "Default", false, "dxgi", 2, true, true);

        public async Task<EncodedVideoFrame?> ReadFrameAsync(CancellationToken ct)
        {
            RawVideoFrame? raw = await _source.CaptureAsync(ct).ConfigureAwait(false);
            if (raw is null)
            {
                return null;
            }
            IReadOnlyList<EncodedVideoFrame> frames = await _encoder.EncodeAsync(raw, ct).ConfigureAwait(false);
            return frames.Count > 0 ? frames[0] : null;
        }

        public Task RequestKeyFrameAsync(CancellationToken ct = default)
        {
            _encoder.RequestKeyFrame();
            return Task.CompletedTask;
        }

        public Task FrameSentAsync(EncodedVideoFrame frame, CancellationToken ct = default) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            await _encoder.DisposeAsync().ConfigureAwait(false);
            await _source.DisposeAsync().ConfigureAwait(false);
        }
    }
}
