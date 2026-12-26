using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using P2PRemote.Session;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.SelfTest;

internal static class Program
{
    private static int _failed;
    private static readonly List<string> Failures = new();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        bool quick = args.Contains("--quick");
        Console.WriteLine("=== P2PRemote 跨平台自测 (M1 传输 / M2 合成管线 / M2c 回环) ===");
        Console.WriteLine($"运行时: {Environment.Version}, OS: {Environment.OSVersion}, 快速模式: {quick}");
        Console.WriteLine("说明: 本自测不涉及 DXGI / Media Foundation（Windows 专有，需在 Windows 上运行 P2PRemote.Client）。");
        Console.WriteLine();

        await Run("CRC32C 已知向量", TestCrc32C);
        await Run("Packet 编解码与 CRC 校验", TestPacketCodec);
        await Run("Annex-B 转换与 SPS/PPS 补齐", TestAnnexB);
        await Run("视频帧协议序列化/反序列化", TestVideoFrameProtocol);

        await Run("ARQ 握手与多信道有序传输（无丢包）", TestArqOrderedNoLoss);
        await Run("ARQ 丢包/乱序/重复下可靠传输", () => TestArqLossy(quick));
        await Run("ARQ 超大消息（> 拥塞窗口）背压与重组", TestLargeMessage);
        await Run("中继承载（RelayDatagramLink + 假中继服务）", TestRelayLoopback);
        await Run("合成视频管线回环（无丢包）", () => TestSyntheticPipeline(lossRate: 0, frames: quick ? 8 : 20));
        await Run("合成视频管线回环（3% 丢包 + 乱序 + 重复）", () => TestSyntheticPipeline(lossRate: 0.03, frames: quick ? 10 : 25));
        await Run("mux 信道表与并发消息原子性", FeatureTests.TestChannelTableAndConcurrentSend);
        await Run("剪贴板校验/去重/敏感识别", FeatureTests.TestClipboardValidationAndDedup);
        await Run("剪贴板会话（双向文本/PNG/策略/分片/超时/去重）", FeatureTests.TestClipboardSession);
        await Run("文件传输端到端（浏览/断点/覆盖/取消/路径安全）", FeatureTests.TestFileTransferEndToEnd);
        await Run("文件传输权限与大小/数量限额", FeatureTests.TestFileTransferLimits);
        await Run("端口映射端到端（多映射/限额/非回环授权）", FeatureTests.TestPortMappingEndToEnd);
        await Run("输入事件协议序列化与边界校验", InputTests.TestInputEventValidation);
        await Run("输入信道 2 端到端收发与消息边界校验", InputTests.TestInputChannelEndToEnd);
        await Run("输入发送移动合并限速与顺序", InputTests.TestInputSenderCoalescing);
        await Run("输入控制端闸门/暂停释放/快捷键开关", InputTests.TestInputControllerGateAndRelease);
        await Run("输入被控端注入会话（暂停/权限/非法消息/不记内容）", InputTests.TestInputHostSession);

        Console.WriteLine();
        if (_failed == 0)
        {
            Console.WriteLine("全部自测通过。");
            return 0;
        }
        Console.WriteLine($"失败 {_failed} 项:");
        foreach (var f in Failures)
        {
            Console.WriteLine("  - " + f);
        }
        return 1;
    }

    private static async Task Run(string name, Func<Task> test)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await test();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static async Task TestCrc32C()
    {
        uint crc = Crc32C.Compute("123456789"u8);
        Assert(crc == 0xE3069283u, $"CRC32C 向量错误: {crc:X8}");
        Assert(Crc32C.Compute(ReadOnlySpan<byte>.Empty) == 0u, "空数据 CRC 应为 0");
        await Task.CompletedTask;
    }

    private static async Task TestPacketCodec()
    {
        byte[] payload = new byte[1000];
        new Random(1).NextBytes(payload);
        byte[] packet = PacketCodec.BuildDataPacket(0x11223344, MuxChannelIds.Video, 7, PacketFlags.FirstFragment | PacketFlags.LastFragment, payload);
        Assert(packet.Length == TransportConstants.HeaderSize + payload.Length, "包长度错误");
        Assert(PacketCodec.TryParse(packet, out var header, out var parsed), "解析有效包失败");
        Assert(header.Type == PacketType.Data && header.Channel == MuxChannelIds.Video && header.Seq == 7, "包头字段错误");
        Assert(header.SessionId == 0x11223344, "sessionId 错误");
        Assert(parsed.SequenceEqual(payload), "负载不一致");

        byte[] corrupt = (byte[])packet.Clone();
        corrupt[100] ^= 0x5A;
        Assert(!PacketCodec.TryParse(corrupt, out _, out _), "损坏包未被 CRC 拒绝");

        byte[] truncated = packet[..^1];
        Assert(!PacketCodec.TryParse(truncated, out _, out _), "截断包未被拒绝");

        byte[] badMagic = (byte[])packet.Clone();
        badMagic[0] = 0;
        Assert(!PacketCodec.TryParse(badMagic, out _, out _), "错误魔数未被拒绝");

        bool tooLargeRejected = false;
        try
        {
            PacketCodec.BuildDataPacket(1, 0, 0, PacketFlags.None, new byte[TransportConstants.MaxPayloadSize + 1]);
        }
        catch (ArgumentOutOfRangeException)
        {
            tooLargeRejected = true;
        }
        Assert(tooLargeRejected, "超长分片应被拒绝");
        await Task.CompletedTask;
    }

    private static async Task TestAnnexB()
    {
        byte[] sps = { 0x67, 0x42, 0x00, 0x1E, 0xAA };
        byte[] pps = { 0x68, 0xCE, 0x3C, 0x80 };
        byte[] idr = { 0x65, 0x88, 0x84, 0x01, 0x02 };
        byte[] avcc = BuildAvcc(sps, pps, idr);

        Assert(AnnexB.LooksLikeAvcc(avcc), "应识别为 AVCC");
        byte[] annex = AnnexB.ToAnnexB(avcc);
        Assert(AnnexB.HasStartCode(annex), "转换后应为 Annex-B");
        Assert(AnnexB.ContainsIdr(annex), "应检测到 IDR");
        Assert(AnnexB.ContainsNalType(annex, 7) && AnnexB.ContainsNalType(annex, 8), "应包含 SPS/PPS");
        Assert(!AnnexB.LooksLikeAvcc(annex), "Annex-B 不应识别为 AVCC");

        // 仅 IDR、缺少 SPS/PPS 的关键帧，需要从 sequence header 补齐。
        byte[] idrOnly = BuildAvcc(idr);
        byte[] sequenceHeader = BuildAvcc(sps, pps);
        byte[] normalized = AnnexB.Normalize(idrOnly, sequenceHeader, keyFrame: true);
        Assert(AnnexB.ContainsNalType(normalized, 7) && AnnexB.ContainsNalType(normalized, 8) && AnnexB.ContainsIdr(normalized),
            "关键帧未补齐 SPS/PPS");

        // 非关键帧不补参数集。
        byte[] pFrame = BuildAvcc(new byte[] { 0x41, 0x9A, 0x01 });
        byte[] normalizedP = AnnexB.Normalize(pFrame, sequenceHeader, keyFrame: false);
        Assert(!AnnexB.ContainsNalType(normalizedP, 7), "非关键帧不应补 SPS");

        // Annex-B 输入本身已含 SPS/PPS，不应重复补齐。
        byte[] already = AnnexB.Normalize(annex, sequenceHeader, keyFrame: true);
        Assert(already.Length == annex.Length, "已有 SPS/PPS 时不应重复前置");
        await Task.CompletedTask;
    }

    private static byte[] BuildAvcc(params byte[][] nals)
    {
        using var ms = new MemoryStream();
        foreach (var nal in nals)
        {
            byte[] len = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)nal.Length);
            ms.Write(len);
            ms.Write(nal);
        }
        return ms.ToArray();
    }

    private static async Task TestVideoFrameProtocol()
    {
        var frame = new EncodedVideoFrame
        {
            Codec = VideoCodec.H264,
            Flags = VideoFrameFlags.KeyFrame,
            Width = 3840,
            Height = 2160,
            Sequence = 42,
            PtsUs = 123_456_789,
            Payload = new byte[] { 0, 0, 0, 1, 0x65, 1, 2, 3 },
        };
        byte[] wire = VideoFrameProtocol.Serialize(frame);
        var parsed = VideoFrameProtocol.Deserialize(wire);
        Assert(parsed.Width == 3840 && parsed.Height == 2160 && parsed.Sequence == 42 && parsed.PtsUs == 123_456_789, "帧头字段错误");
        Assert(parsed.Codec == VideoCodec.H264 && parsed.IsKeyFrame && parsed.Payload.SequenceEqual(frame.Payload), "帧负载/标志错误");

        bool rejected = false;
        try
        {
            VideoFrameProtocol.Deserialize(wire[..^2]);
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }
        Assert(rejected, "截断的视频帧应被拒绝");
        await Task.CompletedTask;
    }

    private static async Task TestArqOrderedNoLoss()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);

        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;
        Assert(client.IsConnected && server.IsConnected, "连接未建立");

        const int count = 100;
        var sendTask = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                byte[] payload = MakePayload(i, 100 + (i * 137) % 4000);
                await client.SendMessageAsync(MuxChannelIds.Control, payload);
            }
            // 信道 1 同时发大一点的消息
            for (int i = 0; i < 5; i++)
            {
                await client.SendMessageAsync(MuxChannelIds.Video, MakePayload(10_000 + i, 60_000 + i * 10_000));
            }
        });

        for (int i = 0; i < count; i++)
        {
            byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Control).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert(msg is not null, "信道 0 消息为空");
            Assert(msg!.SequenceEqual(MakePayload(i, 100 + (i * 137) % 4000)), $"信道 0 第 {i} 条消息不一致");
        }
        for (int i = 0; i < 5; i++)
        {
            byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert(msg is not null && msg.SequenceEqual(MakePayload(10_000 + i, 60_000 + i * 10_000)), $"信道 1 第 {i} 条大消息不一致");
        }
        await sendTask.WaitAsync(TimeSpan.FromSeconds(10));

        var stats = client.Stats;
        Assert(stats.MessagesSent == count + 5, $"MessagesSent 计数错误: {stats.MessagesSent}");
        Assert(stats.RttMs >= 0, "RTT 异常");
        Assert(stats.InvalidPackets == 0, "出现无效包");
        // 反向发一条，确认双向可用
        await server.SendMessageAsync(MuxChannelIds.Control, "ping-back"u8.ToArray());
        byte[]? back = await client.ReceiveMessageAsync(MuxChannelIds.Control).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert(back is not null && Encoding.UTF8.GetString(back) == "ping-back", "反向消息失败");
    }

    private static byte[] MakePayload(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task TestArqLossy(bool quick)
    {
        const double loss = 0.08, dup = 0.03, reorder = 0.05;
        await using var serverInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverInner.LocalEndPoint!);
        await using var serverLink = new LossyDatagramLink(serverInner, loss, dup, reorder, seed: 11);
        await using var clientLink = new LossyDatagramLink(clientInner, loss, dup, reorder, seed: 23);

        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        int count = quick ? 80 : 200;
        var received = new List<byte[]>(count);

        var senderTask = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                int size = i % 7 == 0 ? 45_000 : 300 + (i * 97) % 2500;
                await client.SendMessageAsync(MuxChannelIds.Control, MakePayload(i, size));
                if (i % 10 == 0)
                {
                    await client.SendMessageAsync(MuxChannelIds.Video, MakePayload(50_000 + i, 8_000 + i * 113));
                }
            }
        });

        // 两个信道并发接收，验证互不阻塞
        var controlReceiver = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Control).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                Assert(msg is not null, $"丢包场景信道 0 第 {i} 条为空");
                int size = i % 7 == 0 ? 45_000 : 300 + (i * 97) % 2500;
                Assert(msg!.SequenceEqual(MakePayload(i, size)), $"丢包场景信道 0 第 {i} 条不一致");
            }
        });
        var videoReceiver = Task.Run(async () =>
        {
            for (int i = 0; i < count; i += 10)
            {
                byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                Assert(msg is not null && msg.SequenceEqual(MakePayload(50_000 + i, 8_000 + i * 113)), $"丢包场景信道 1 第 {i} 条不一致");
            }
        });

        await Task.WhenAll(senderTask, controlReceiver, videoReceiver).WaitAsync(TimeSpan.FromSeconds(60));

        var stats = client.Stats;
        var serverStats = server.Stats;
        Console.WriteLine($"       client: sent={stats.PacketsSent} retrans={stats.Retransmits} (fast={stats.FastRetransmits}, timeout={stats.Timeouts}) nackRx={stats.NacksReceived} dupRx={stats.DuplicatePackets} oooRx={stats.OutOfOrderPackets} cwnd={stats.Cwnd:F0} rtt={stats.RttMs:F1}ms");
        Console.WriteLine($"       server: recv={serverStats.PacketsReceived} nackTx={serverStats.NacksSent} dupRx={serverStats.DuplicatePackets} oooRx={serverStats.OutOfOrderPackets} msgs={serverStats.MessagesReceived}");
        Assert(stats.Retransmits > 0, "人为丢包下应发生重传");
        Assert(stats.InvalidPackets == 0 && serverStats.InvalidPackets == 0, "出现 CRC/格式无效包");
        Assert(clientLink.Dropped > 0, "模拟链路未丢包");
    }

    private static async Task TestLargeMessage()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        // 3 MB > MaxUnackedPerChannel(2048 分片 * 1168B ≈ 2.39MB)，强制触发发送端背压等待 ACK。
        const int size = 3 * 1024 * 1024;
        byte[] payload = MakePayload(7, size);
        var sw = Stopwatch.StartNew();
        var sendTask = client.SendMessageAsync(MuxChannelIds.Video, payload).AsTask();
        byte[]? received = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await sendTask.WaitAsync(TimeSpan.FromSeconds(30));
        sw.Stop();
        Assert(received is not null && received.Length == size, $"大消息长度错误: {received?.Length}");
        Assert(received!.SequenceEqual(payload), "大消息内容不一致");
        Console.WriteLine($"       3MB 消息经 1168B 分片传输并重组耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static async Task TestRelayLoopback()
    {
        await using var relay = new FakeRelayServer();
        string session = "selftest-" + Guid.NewGuid().ToString("N");
        await using var clientInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var serverInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new RelayDatagramLink(clientInner, relay.EndPoint, session, "111111111");
        await using var serverLink = new RelayDatagramLink(serverInner, relay.EndPoint, session, "222222222");

        var readyTask = Task.WhenAll(
            clientLink.WaitReadyAsync(TimeSpan.FromSeconds(5)),
            serverLink.WaitReadyAsync(TimeSpan.FromSeconds(5)));
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await readyTask;
        // 中继链路两侧都不知道对端地址，ARQ 通过中继收到握手包即可建立连接。
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        byte[] payload = MakePayload(99, 70_000);
        await client.SendMessageAsync(MuxChannelIds.Video, payload);
        byte[]? received = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert(received is not null && received.SequenceEqual(payload), "中继链路消息不一致");
        Assert(relay.ForwardedPackets > 0, "假中继未转发任何数据");
        Console.WriteLine($"       假中继注册端点数={relay.RegisteredEndpoints} 转发包数={relay.ForwardedPackets}");
    }

    private static async Task TestSyntheticPipeline(double lossRate, int frames)
    {
        CreatePipelineOptions(out var options);
        await using var serverInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverInner.LocalEndPoint!);
        bool lossy = lossRate > 0;
        await using IDatagramLink serverLink = lossy ? new LossyDatagramLink(serverInner, lossRate, 0.01, 0.02, seed: 101) : serverInner;
        await using IDatagramLink clientLink = lossy ? new LossyDatagramLink(clientInner, lossRate, 0.01, 0.02, seed: 202) : clientInner;

        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var verifyingRenderer = new VerifyingRenderer(frames);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        verifyingRenderer.OnCompleted = () => cts.Cancel();

        var host = new RemoteSessionHost(hostConn, source, encoder, msg => Console.WriteLine("       " + msg));
        var controller = new RemoteSessionController(controllerConn, decoder, verifyingRenderer, msg => Console.WriteLine("       " + msg));

        var controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        // 让 controller 先发出 start_video；host 等收到 start_video 后才开始采集发送。
        await Task.Delay(50);
        var hostTask = Task.Run(() => host.RunAsync(cts.Token));

        ControllerSessionStats controllerStats;
        try
        {
            await controllerTask.WaitAsync(TimeSpan.FromSeconds(60));
            controllerStats = await controllerTask;
        }
        finally
        {
            cts.Cancel();
        }
        HostSessionStats hostStats;
        try
        {
            hostStats = await hostTask.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (OperationCanceledException)
        {
            throw new Exception("被控端未能在取消后退出");
        }

        Console.WriteLine($"       host: captured={hostStats.FramesCaptured} encoded={hostStats.FramesEncoded} key={hostStats.KeyFrames} {hostStats.Fps:F1}fps {hostStats.BitrateMbps:F2}Mbps encoder={hostStats.Encoder}");
        Console.WriteLine($"       ctrl: recv={controllerStats.FramesReceived} decoded={controllerStats.FramesDecoded} rendered={controllerStats.FramesRendered} err={controllerStats.DecodeErrors} {controllerStats.Fps:F1}fps {controllerStats.BitrateMbps:F2}Mbps decode={controllerStats.AverageDecodeMs:F3}ms");
        var hostTransport = hostConn.Stats;
        var ctrlTransport = controllerConn.Stats;
        Console.WriteLine($"       transport(host): retrans={hostTransport.Retransmits} timeout={hostTransport.Timeouts} cwnd={hostTransport.Cwnd:F0} rtt={hostTransport.RttMs:F1}ms maxUnackedMode");
        Console.WriteLine($"       transport(ctrl): msgs={ctrlTransport.MessagesReceived} invalid={ctrlTransport.InvalidPackets}");

        Assert(controllerStats.DecodeErrors == 0, $"解码错误 {controllerStats.DecodeErrors} 次: {controllerStats.LastError}");
        Assert(controllerStats.FramesRendered == frames, $"渲染帧数 {controllerStats.FramesRendered} != {frames}");
        Assert(verifyingRenderer.VerifiedFrames == frames, "校验帧数不足");
        Assert(verifyingRenderer.LastSequence == (uint)(frames - 1), $"最后帧序号错误: {verifyingRenderer.LastSequence}");
        Assert(hostStats.FramesEncoded >= frames, $"编码帧数不足: {hostStats.FramesEncoded}");
        Assert(controllerStats.FramesReceived == frames, "接收帧数与渲染帧数不一致");
        if (lossy)
        {
            long retrans = hostTransport.Retransmits + ctrlTransport.Retransmits;
            Assert(retrans > 0, "丢包场景未发生重传");
            Assert(hostTransport.InvalidPackets == 0 && ctrlTransport.InvalidPackets == 0, "传输层出现无效包");
        }
    }

    private static void CreatePipelineOptions(out VideoPipelineOptions options)
    {
        options = new VideoPipelineOptions { Width = 320, Height = 180, FrameRate = 60, KeyFrameInterval = 30, BitRate = 8_000_000 };
    }

    private sealed class VerifyingRenderer : IVideoRenderer
    {
        private readonly int _target;
        private long _verified;
        public Action? OnCompleted { get; set; }
        public long VerifiedFrames => Interlocked.Read(ref _verified);
        public uint LastSequence { get; private set; }
        public string Name => "SyntheticPatternVerifier";

        public VerifyingRenderer(int target) => _target = target;

        public void Render(DecodedVideoFrame frame)
        {
            if (frame.Width != 320 || frame.Height != 180)
            {
                throw new InvalidDataException($"渲染帧分辨率错误: {frame.Width}x{frame.Height}");
            }
            byte[] expected = SyntheticPayload.GenerateNv12(frame.Sequence, frame.Width, frame.Height);
            if (frame.YStride != frame.Width || frame.UvStride != frame.Width)
            {
                throw new InvalidDataException("NV12 行跨度错误");
            }
            if (!expected.AsSpan().SequenceEqual(frame.Nv12))
            {
                throw new InvalidDataException($"渲染帧 seq={frame.Sequence} 像素校验失败");
            }
            long n = Interlocked.Increment(ref _verified);
            LastSequence = frame.Sequence;
            if (n >= _target)
            {
                OnCompleted?.Invoke();
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>测试用：对发送方向按概率丢包/重复/乱序的 UDP 链路装饰器。</summary>
    private sealed class LossyDatagramLink : IDatagramLink
    {
        private readonly IDatagramLink _inner;
        private readonly double _drop, _dup, _reorder;
        private readonly Random _random;
        private readonly object _gate = new();
        private long _dropped, _duplicated, _reordered, _sent;

        public LossyDatagramLink(IDatagramLink inner, double drop, double dup, double reorder, int seed)
        {
            _inner = inner;
            _drop = drop;
            _dup = dup;
            _reorder = reorder;
            _random = new Random(seed);
        }

        public long Dropped => Interlocked.Read(ref _dropped);
        public long Duplicated => Interlocked.Read(ref _duplicated);
        public long Reordered => Interlocked.Read(ref _reordered);
        public long Sent => Interlocked.Read(ref _sent);

        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

        public EndPoint? RemoteEndPoint
        {
            get => _inner.RemoteEndPoint;
            set => _inner.RemoteEndPoint = value;
        }

        public ChannelReader<ReceivedDatagram> Incoming => _inner.Incoming;

        public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            double a, b, c;
            lock (_gate)
            {
                a = _random.NextDouble();
                b = _random.NextDouble();
                c = _random.NextDouble();
            }
            Interlocked.Increment(ref _sent);
            if (a < _drop)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            byte[] copy = datagram.ToArray();
            await _inner.SendAsync(copy, ct).ConfigureAwait(false);
            if (b < _dup)
            {
                Interlocked.Increment(ref _duplicated);
                await _inner.SendAsync(copy, ct).ConfigureAwait(false);
            }
            if (c < _reorder)
            {
                Interlocked.Increment(ref _reordered);
                int delayMs;
                lock (_gate)
                {
                    delayMs = 2 + _random.Next(8);
                }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    try
                    {
                        await _inner.SendAsync(copy, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                });
            }
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    /// <summary>测试用假中继：按线上协议（0x01 注册 / 0x02 数据 / 0x03 状态）转发原始 payload。</summary>
    private sealed class FakeRelayServer : IAsyncDisposable
    {
        private sealed class SessionState
        {
            public IPEndPoint? A;
            public IPEndPoint? B;
        }

        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Dictionary<string, SessionState> _sessions = new();
        public long ForwardedPackets;
        public int RegisteredEndpoints;

        public FakeRelayServer()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
            _loop = Task.Run(LoopAsync);
        }

        public IPEndPoint EndPoint { get; }

        private async Task LoopAsync()
        {
            byte[] buffer = new byte[4096];
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token).ConfigureAwait(false);
                    var span = buffer.AsSpan(0, result.ReceivedBytes);
                    if (span.Length == 0)
                    {
                        continue;
                    }
                    var source = (IPEndPoint)result.RemoteEndPoint;
                    if (span[0] == 1)
                    {
                        Register(span[1..], source);
                    }
                    else if (span[0] == 2)
                    {
                        Forward(span, source);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                }
            }
        }

        private void Register(ReadOnlySpan<byte> jsonSpan, IPEndPoint source)
        {
            string? session;
            try
            {
                using var doc = JsonDocument.Parse(jsonSpan.ToArray());
                session = doc.RootElement.TryGetProperty("session", out var s) ? s.GetString() : null;
            }
            catch (JsonException)
            {
                return;
            }
            if (string.IsNullOrEmpty(session))
            {
                return;
            }

            SessionState state;
            bool initiator;
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(session, out state!))
                {
                    state = new SessionState();
                    _sessions[session] = state;
                }
                if (state.A is not null && state.A.Equals(source))
                {
                    initiator = true;
                }
                else if (state.B is not null && state.B.Equals(source))
                {
                    initiator = false;
                }
                else if (state.A is null)
                {
                    state.A = source;
                    initiator = true;
                    RegisteredEndpoints++;
                }
                else
                {
                    state.B = source;
                    initiator = false;
                    RegisteredEndpoints++;
                }
                int ready = (state.A is null ? 0 : 1) + (state.B is null ? 0 : 1);
                byte[] replyJson = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    ok = true,
                    ready,
                    initiator,
                });
                byte[] reply = new byte[1 + replyJson.Length];
                reply[0] = 3;
                replyJson.CopyTo(reply, 1);
                _socket.SendTo(reply, SocketFlags.None, source);
            }
        }

        private void Forward(ReadOnlySpan<byte> span, IPEndPoint source)
        {
            if (span.Length < 3)
            {
                return;
            }
            int sLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(1, 2));
            if (span.Length < 3 + sLen)
            {
                return;
            }
            string session = Encoding.UTF8.GetString(span.Slice(3, sLen));
            byte[] payload = span[(3 + sLen)..].ToArray();
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(session, out var state) || state.A is null || state.B is null)
                {
                    return;
                }
                IPEndPoint? target = null;
                if (state.A.Equals(source))
                {
                    target = state.B;
                }
                else if (state.B.Equals(source))
                {
                    target = state.A;
                }
                if (target is not null)
                {
                    _socket.SendTo(payload, SocketFlags.None, target);
                    Interlocked.Increment(ref ForwardedPackets);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket.Dispose();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }
}
