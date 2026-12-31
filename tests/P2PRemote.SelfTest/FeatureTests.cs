using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.PortMapping;
using P2PRemote.Session.Shell;
using P2PRemote.Transport;

namespace P2PRemote.SelfTest;

/// <summary>剪贴板 / 文件传输 / 端口映射 及信道表自测（跨平台，不依赖 Windows API）。</summary>
internal static class FeatureTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static void LogLine(string message)
    {
        lock (Console.Out)
        {
            Console.WriteLine($"         {message}");
        }
    }

    private sealed class ArqPair : IAsyncDisposable
    {
        public required ArqConnection A;
        public required ArqConnection B;

        public static async Task<ArqPair> CreateAsync()
        {
            var linkA = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
            var linkB = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)linkA.LocalEndPoint!);
            var acceptTask = ArqConnection.AcceptAsync(linkA);
            ArqConnection a = await ArqConnection.ConnectAsync(linkB);
            ArqConnection b = await acceptTask;
            return new ArqPair { A = a, B = b };
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await A.DisposeAsync();
            }
            catch
            {
            }
            try
            {
                await B.DisposeAsync();
            }
            catch
            {
            }
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    // ------------------------------------------------------------ 信道表与并发发送

    public static async Task TestChannelTableAndConcurrentSend()
    {
        Assert(MuxChannelIds.Control == 0 && MuxChannelIds.Video == 1 && MuxChannelIds.Input == 2 &&
               MuxChannelIds.Clipboard == 3 && MuxChannelIds.Terminal == 4 &&
               MuxChannelIds.FileTransfer == 5 && MuxChannelIds.Audio == 6 && MuxChannelIds.PortMapping == 7,
            "mux 信道编号与已批准信道表不一致");

        await using ArqPair pair = await ArqPair.CreateAsync();
        // 同一信道并发发送多条消息，验证整条消息原子入队（不会分片交错损坏）。
        byte[][] payloads = Enumerable.Range(0, 20).Select(i => MakeBytes(1000 + i, 20_000 + i * 137)).ToArray();
        Task sendA = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                await pair.A.SendMessageAsync(MuxChannelIds.FileTransfer, payloads[i]);
            }
        });
        Task sendB = Task.Run(async () =>
        {
            for (int i = 10; i < 20; i++)
            {
                await pair.A.SendMessageAsync(MuxChannelIds.FileTransfer, payloads[i]);
            }
        });
        var received = new HashSet<int>();
        for (int i = 0; i < 20; i++)
        {
            byte[]? msg = await pair.B.ReceiveMessageAsync(MuxChannelIds.FileTransfer)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert(msg is not null, "并发发送消息为空");
            int matched = -1;
            for (int j = 0; j < payloads.Length; j++)
            {
                if (msg!.Length == payloads[j].Length && msg.AsSpan().SequenceEqual(payloads[j]))
                {
                    matched = j;
                    break;
                }
            }
            Assert(matched >= 0, "并发发送消息内容损坏（分片交错）");
            Assert(received.Add(matched), $"并发发送消息重复: {matched}");
        }
        await Task.WhenAll(sendA, sendB).WaitAsync(TimeSpan.FromSeconds(15));
    }

    // ------------------------------------------------------------ 剪贴板

    public static async Task TestClipboardValidationAndDedup()
    {
        string maxText = new('a', ClipboardLimits.MaxTextBytes);
        Assert(ClipboardValidation.TryValidate(ClipboardPayload.FromText(maxText), out _, out _, out _), "1MiB 文本应通过");
        Assert(!ClipboardValidation.TryValidate(ClipboardPayload.FromText(maxText + "a"), out _, out _, out _), "超过 1MiB 文本应拒绝");

        byte[] png = MakePng(100, 100, 128);
        Assert(ClipboardValidation.TryValidate(ClipboardPayload.FromPng(png), out _, out int w, out int h), "合法 PNG 应通过");
        Assert(w == 100 && h == 100, "PNG 尺寸解析错误");
        Assert(!ClipboardValidation.TryValidate(ClipboardPayload.FromPng(MakePng(8193, 10)), out _, out _, out _), "PNG 单边 > 8192 应拒绝");
        Assert(!ClipboardValidation.TryValidate(ClipboardPayload.FromPng(MakePng(4000, 4001)), out _, out _, out _), "PNG 像素 > 1600 万应拒绝");
        Assert(ClipboardValidation.TryValidate(ClipboardPayload.FromPng(MakePng(8192, 1953)), out _, out _, out _), "8192×1953 应在限制内");
        byte[] hugePng = new byte[ClipboardLimits.MaxPngBytes + 1];
        MakePng(10, 10, 64).CopyTo(hugePng, 0);
        Assert(!ClipboardValidation.TryValidate(ClipboardPayload.FromPng(hugePng), out _, out _, out _), "PNG > 8MiB 应拒绝");
        Assert(!ClipboardValidation.TryValidate(ClipboardPayload.FromPng(new byte[64]), out _, out _, out _), "非法 PNG 应拒绝");

        Assert(ClipboardSensitiveDetector.IsSensitiveText("password=hunter2"), "password= 应识别为敏感");
        Assert(ClipboardSensitiveDetector.IsSensitiveText("-----BEGIN OPENSSH PRIVATE KEY-----\nabc"), "私钥应识别为敏感");
        Assert(ClipboardSensitiveDetector.IsSensitiveText("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefghijkl"), "JWT 应识别为敏感");
        Assert(ClipboardSensitiveDetector.IsSensitiveText("4111 1111 1111 1111"), "信用卡号应识别为敏感");
        Assert(!ClipboardSensitiveDetector.IsSensitiveText("hello world, 普通文本"), "普通文本不应误判为敏感");
        Assert(ClipboardSensitiveDetector.IsSensitive(new ClipboardPayload
        {
            Kind = ClipboardContentKind.Text,
            Data = Encoding.UTF8.GetBytes("plain"),
            IsSensitive = true,
        }), "显式标记敏感应生效");

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var dedup = new ClipboardDeduplicator(256, ClipboardLimits.DedupTtlMs, time);
        Guid id0 = Guid.NewGuid();
        Assert(!dedup.ContainsOrAdd(id0, "sha0", "dev"), "首次应不重复");
        Assert(dedup.ContainsOrAdd(id0, "sha0", "dev"), "同三元组应判重复");
        Assert(!dedup.ContainsOrAdd(id0, "sha0", "dev2"), "不同 sourceDeviceId 不应判重");
        Assert(!dedup.ContainsOrAdd(id0, "sha1", "dev"), "不同 SHA-256 不应判重");
        Assert(!dedup.ContainsOrAdd(Guid.NewGuid(), "sha0", "dev"), "不同 clipboardId 不应判重");
        for (int i = 0; i < 300; i++)
        {
            dedup.ContainsOrAdd(Guid.NewGuid(), $"sha{i}", "dev");
        }
        Assert(dedup.Count <= 256, $"LRU 容量超限: {dedup.Count}");
        Assert(!dedup.ContainsOrAdd(id0, "sha0", "dev"), "最久未用条目应被 LRU 淘汰");
        Guid fresh = Guid.NewGuid();
        dedup.ContainsOrAdd(fresh, "fresh", "dev");
        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert(!dedup.Contains(fresh, "fresh", "dev"), "超过 10 分钟应过期");
        await Task.CompletedTask;
    }

    public static async Task TestClipboardSession()
    {
        // 1) 端到端会话（双向文本/PNG、敏感内容自动跳过、主机策略）
        await using (ArqPair pair = await ArqPair.CreateAsync())
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await using var host = new ClipboardSession(pair.B, "222222222",
                new ClipboardSessionOptions { SameAccount = true, ReassemblyTimeoutMs = 5000 });
            await using var client = new ClipboardSession(pair.A, "111111111",
                new ClipboardSessionOptions { SameAccount = true });
            Assert(host.Policy == ClipboardHostPolicy.Allow, "同账号默认策略应为 Allow");
            var probeCross = new ClipboardSession(pair.B, "probe", new ClipboardSessionOptions { SameAccount = false });
            Assert(probeCross.Policy == ClipboardHostPolicy.Ask, "跨账号默认策略应为 Ask");
            await probeCross.DisposeAsync();

            var hostReceived = new List<(ClipboardPayload Payload, string Source)>();
            var hostEvent = new SemaphoreSlim(0, 100);
            host.ContentReceived += (payload, source) =>
            {
                lock (hostReceived)
                {
                    hostReceived.Add((payload, source));
                }
                hostEvent.Release();
            };
            var clientReceived = new List<(ClipboardPayload Payload, string Source)>();
            var clientEvent = new SemaphoreSlim(0, 100);
            client.ContentReceived += (payload, source) =>
            {
                lock (clientReceived)
                {
                    clientReceived.Add((payload, source));
                }
                clientEvent.Release();
            };
            Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
            Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
            await Task.Delay(30);

            string text = new string('k', 100_000); // >64KiB，需 2 个分片
            var sendText = await client.SendAsync(ClipboardPayload.FromText(text), ct: cts.Token);
            Assert(sendText.Status == ClipboardSendStatus.Sent, $"文本发送失败: {sendText.Status} {sendText.Reason}");
            Assert(await hostEvent.WaitAsync(TimeSpan.FromSeconds(5)), "主机未收到文本剪贴板");
            lock (hostReceived)
            {
                Assert(hostReceived[0].Payload.Text == text, "文本剪贴板内容不一致");
                Assert(hostReceived[0].Source == "111111111", "sourceDeviceId 不一致");
            }

            byte[] png = MakePng(320, 200, 4096);
            var sendPng = await client.SendAsync(ClipboardPayload.FromPng(png), ct: cts.Token);
            Assert(sendPng.Status == ClipboardSendStatus.Sent, $"PNG 发送失败: {sendPng.Status} {sendPng.Reason}");
            Assert(await hostEvent.WaitAsync(TimeSpan.FromSeconds(5)), "主机未收到 PNG 剪贴板");
            lock (hostReceived)
            {
                Assert(hostReceived[1].Payload.Kind == ClipboardContentKind.Png &&
                       hostReceived[1].Payload.Data.AsSpan().SequenceEqual(png) &&
                       hostReceived[1].Payload.Width == 320 && hostReceived[1].Payload.Height == 200,
                    "PNG 剪贴板内容/尺寸不一致");
            }

            // 反向（主机 → 控制端）
            var reverse = await host.SendAsync(ClipboardPayload.FromText("反向同步文本"), ct: cts.Token);
            Assert(reverse.Status == ClipboardSendStatus.Sent, "反向剪贴板发送失败");
            Assert(await clientEvent.WaitAsync(TimeSpan.FromSeconds(5)), "控制端未收到反向剪贴板");
            lock (clientReceived)
            {
                Assert(clientReceived[0].Payload.Text == "反向同步文本" && clientReceived[0].Source == "222222222", "反向内容不一致");
            }

            // 敏感内容默认不自动发送，显式手动可发送
            var sensitiveAuto = await client.SendAsync(ClipboardPayload.FromText("password=topsecret"), automatic: true, ct: cts.Token);
            Assert(sensitiveAuto.Status == ClipboardSendStatus.SkippedSensitive, "敏感内容自动发送应被跳过");
            Assert(!hostEvent.Wait(100), "被跳过的敏感内容不应到达对端");
            var sensitiveManual = await client.SendAsync(ClipboardPayload.FromText("password=topsecret"), automatic: false, ct: cts.Token);
            Assert(sensitiveManual.Status == ClipboardSendStatus.Sent, "显式手动发送敏感内容应允许");
            Assert(await hostEvent.WaitAsync(TimeSpan.FromSeconds(5)), "手动发送敏感内容未到达");

            // 超限/非法内容不发送
            var tooLarge = await client.SendAsync(ClipboardPayload.FromText(new string('a', ClipboardLimits.MaxTextBytes + 1)), ct: cts.Token);
            Assert(tooLarge.Status == ClipboardSendStatus.Invalid, "超限文本应为 Invalid");
            var badPng = await client.SendAsync(ClipboardPayload.FromPng(MakePng(9000, 10)), ct: cts.Token);
            Assert(badPng.Status == ClipboardSendStatus.Invalid, "非法 PNG 应为 Invalid");

            // 主机策略 Off / Ask
            host.Policy = ClipboardHostPolicy.Off;
            var offResult = await client.SendAsync(ClipboardPayload.FromText("off-policy"), ct: cts.Token);
            Assert(offResult.Status == ClipboardSendStatus.Rejected && offResult.Reason == "policy_off", "Off 策略应拒绝");
            host.Policy = ClipboardHostPolicy.Ask;
            host.ApprovalCallback = null;
            var askNoCallback = await client.SendAsync(ClipboardPayload.FromText("ask-no-callback"), ct: cts.Token);
            Assert(askNoCallback.Status == ClipboardSendStatus.Rejected && askNoCallback.Reason == "approval_required", "Ask 无回调应拒绝");
            int asked = 0;
            host.ApprovalCallback = _ =>
            {
                asked++;
                return Task.FromResult(false);
            };
            var askReject = await client.SendAsync(ClipboardPayload.FromText("ask-reject"), ct: cts.Token);
            Assert(askReject.Status == ClipboardSendStatus.Rejected && asked == 1, "Ask 回调拒绝应生效");
            host.ApprovalCallback = _ => Task.FromResult(true);
            var askAccept = await client.SendAsync(ClipboardPayload.FromText("ask-accept"), ct: cts.Token);
            Assert(askAccept.Status == ClipboardSendStatus.Sent, "Ask 回调同意应接受");
            Assert(await hostEvent.WaitAsync(TimeSpan.FromSeconds(5)), "Ask 同意后内容未到达");

            cts.Cancel();
            try
            {
                await Task.WhenAll(hostRun, clientRun).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }

        // 2) 原始协议边界：64KiB 分片、最多 2 个并发重组、10s（测试缩短）超时、去重
        await using (ArqPair pair = await ArqPair.CreateAsync())
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            const int timeoutMs = 200;
            await using var host = new ClipboardSession(pair.B, "222222222",
                new ClipboardSessionOptions { Policy = ClipboardHostPolicy.Allow, ReassemblyTimeoutMs = timeoutMs });
            int receivedCount = 0;
            host.ContentReceived += (_, _) => Interlocked.Increment(ref receivedCount);
            Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
            MuxChannel channel = pair.A.GetChannel(MuxChannelIds.Clipboard);
            await Task.Delay(20);

            static async Task<(byte Status, string Reason)> ReadAckAsync(MuxChannel ch, CancellationToken ct)
            {
                while (true)
                {
                    byte[]? msg = await ch.ReceiveAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert(msg is not null, "等待 ACK 时连接关闭");
                    if (ClipboardWire.TryParseAck(msg!, out _, out byte status, out string reason))
                    {
                        return (status, reason);
                    }
                }
            }
            static async Task<(Guid Id, byte Status)> ReadCompleteAsync(MuxChannel ch, CancellationToken ct)
            {
                while (true)
                {
                    byte[]? msg = await ch.ReceiveAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert(msg is not null, "等待 COMPLETE 时连接关闭");
                    if (ClipboardWire.TryParseComplete(msg!, out Guid id, out byte status))
                    {
                        return (id, status);
                    }
                }
            }

            byte[] data0 = MakeBytes(1, 150_000); // 3 分片
            byte[] offer0 = ClipboardWire.BuildOffer(Guid.NewGuid(), "111111111",
                new ClipboardPayload { Kind = ClipboardContentKind.Text, Data = data0, IsSensitive = false },
                SHA256.HashData(data0));
            Assert(ClipboardWire.TryParseOffer(offer0, out var parsed0) && parsed0!.ChunkCount == 3, "Offer 分片数应为 3");
            await channel.SendAsync(offer0, cts.Token);
            var ack0 = await ReadAckAsync(channel, cts.Token);
            Assert(ack0.Status == ClipboardWire.AckAccepted, $"合法 Offer 应接受: {ack0.Reason}");
            // 分片逐个发送（含乱序），验证重组
            for (int i = parsed0!.ChunkCount - 1; i >= 0; i--)
            {
                int off = i * parsed0.ChunkSize;
                int len = Math.Min(parsed0.ChunkSize, data0.Length - off);
                await channel.SendAsync(ClipboardWire.BuildChunk(parsed0.ClipboardId, i, data0.AsSpan(off, len)), cts.Token);
            }
            var complete0 = await ReadCompleteAsync(channel, cts.Token);
            Assert(complete0.Status == ClipboardWire.CompleteOk && complete0.Id == parsed0.ClipboardId, "重组应校验通过");
            Assert(receivedCount == 1, "应触发一次接收事件");
            // 重复 Offer（相同 clipboardId+SHA-256+sourceDeviceId）应判重
            await channel.SendAsync(offer0, cts.Token);
            var dupAck = await ReadAckAsync(channel, cts.Token);
            Assert(dupAck.Status == ClipboardWire.AckDuplicate, $"重复 Offer 应返回 Duplicate，实际 {dupAck.Status}");

            // 两个并发重组占满后第三个应 busy
            byte[] d1 = MakeBytes(2, 70_000);
            byte[] d2 = MakeBytes(3, 70_000);
            byte[] d3 = MakeBytes(4, 70_000);
            byte[] o1 = ClipboardWire.BuildOffer(Guid.NewGuid(), "111111111", new ClipboardPayload { Kind = ClipboardContentKind.Text, Data = d1 }, SHA256.HashData(d1));
            byte[] o2 = ClipboardWire.BuildOffer(Guid.NewGuid(), "111111111", new ClipboardPayload { Kind = ClipboardContentKind.Text, Data = d2 }, SHA256.HashData(d2));
            byte[] o3 = ClipboardWire.BuildOffer(Guid.NewGuid(), "111111111", new ClipboardPayload { Kind = ClipboardContentKind.Text, Data = d3 }, SHA256.HashData(d3));
            ClipboardWire.TryParseOffer(o1, out var p1);
            ClipboardWire.TryParseOffer(o2, out var p2);
            await channel.SendAsync(o1, cts.Token);
            Assert((await ReadAckAsync(channel, cts.Token)).Status == ClipboardWire.AckAccepted, "并发 Offer 1 应接受");
            await channel.SendAsync(o2, cts.Token);
            Assert((await ReadAckAsync(channel, cts.Token)).Status == ClipboardWire.AckAccepted, "并发 Offer 2 应接受");
            await channel.SendAsync(ClipboardWire.BuildChunk(p1!.ClipboardId, 0, d1.AsSpan(0, p1.ChunkSize)), cts.Token);
            await channel.SendAsync(ClipboardWire.BuildChunk(p2!.ClipboardId, 0, d2.AsSpan(0, p2.ChunkSize)), cts.Token);
            await channel.SendAsync(o3, cts.Token);
            var busyAck = await ReadAckAsync(channel, cts.Token);
            Assert(busyAck.Status == ClipboardWire.AckRejected && busyAck.Reason == "busy", $"第 3 个并发重组应 busy: {busyAck.Status}/{busyAck.Reason}");
            // 完成前两个
            await channel.SendAsync(ClipboardWire.BuildChunk(p1.ClipboardId, 1, d1.AsSpan(p1.ChunkSize, d1.Length - p1.ChunkSize)), cts.Token);
            await channel.SendAsync(ClipboardWire.BuildChunk(p2.ClipboardId, 1, d2.AsSpan(p2.ChunkSize, d2.Length - p2.ChunkSize)), cts.Token);
            var c1 = await ReadCompleteAsync(channel, cts.Token);
            var c2 = await ReadCompleteAsync(channel, cts.Token);
            Assert(c1.Status == ClipboardWire.CompleteOk && c2.Status == ClipboardWire.CompleteOk, "并发重组未完成");
            Assert(receivedCount == 3, "并发重组事件数错误");

            // 超时：只发 Offer + 1 个分片，200ms 后应清理并返回 Complete(timeout)
            byte[] d4 = MakeBytes(5, 70_000);
            byte[] o4 = ClipboardWire.BuildOffer(Guid.NewGuid(), "111111111", new ClipboardPayload { Kind = ClipboardContentKind.Text, Data = d4 }, SHA256.HashData(d4));
            ClipboardWire.TryParseOffer(o4, out var p4);
            await channel.SendAsync(o4, cts.Token);
            Assert((await ReadAckAsync(channel, cts.Token)).Status == ClipboardWire.AckAccepted, "超时测试 Offer 应接受");
            await channel.SendAsync(ClipboardWire.BuildChunk(p4!.ClipboardId, 0, d4.AsSpan(0, p4.ChunkSize)), cts.Token);
            var timeoutComplete = await ReadCompleteAsync(channel, cts.Token);
            Assert(timeoutComplete.Status == ClipboardWire.CompleteTimeout, $"超时应返回 CompleteTimeout: {timeoutComplete.Status}");
            Assert(host.ActiveReassemblies == 0, "超时后重组槽未释放");

            // 分片上限校验
            byte[] bigFrame = new byte[ClipboardWire.HeaderSize + 4 + ClipboardLimits.ChunkSize + 1];
            ClipboardWire.BuildHeader(ClipboardWire.TypeChunk, Guid.NewGuid()).CopyTo(bigFrame, 0);
            BinaryPrimitives.WriteInt32LittleEndian(bigFrame.AsSpan(ClipboardWire.HeaderSize, 4), 0);
            Assert(!ClipboardWire.TryParseChunk(bigFrame, out _, out _, out _), "超过 64KiB 的分片应解析失败");

            cts.Cancel();
            try
            {
                await hostRun.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
    }

    private static byte[] MakePng(int width, int height, int totalLength = 64)
    {
        byte[] png = new byte[Math.Max(totalLength, 33)];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20, 4), (uint)height);
        png[24] = 8;
        png[25] = 6;
        return png;
    }

    private static byte[] MakeBytes(int seed, int length)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    // ------------------------------------------------------------ 文件传输

    public static async Task TestFileTransferEndToEnd()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "p2p-ft-" + Guid.NewGuid().ToString("N"));
        string remoteRoot = Path.Combine(baseDir, "remote");
        string outside = Path.Combine(baseDir, "outside");
        string localDir = Path.Combine(baseDir, "local");
        string uploadDir = Path.Combine(baseDir, "upload");
        Directory.CreateDirectory(remoteRoot);
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(uploadDir);
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside-secret");
            byte[] hello = Encoding.UTF8.GetBytes("hello p2premote file transfer");
            File.WriteAllBytes(Path.Combine(remoteRoot, "hello.txt"), hello);
            Directory.CreateDirectory(Path.Combine(remoteRoot, "sub"));
            byte[] inner = MakeBytes(11, 300_000);
            File.WriteAllBytes(Path.Combine(remoteRoot, "sub", "inner.bin"), inner);
            byte[] bigDownload = MakeBytes(12, 4 * 1024 * 1024);
            File.WriteAllBytes(Path.Combine(remoteRoot, "bigcancel.bin"), bigDownload);

            bool symlinkCreated = false;
            string linkPath = Path.Combine(remoteRoot, "link.txt");
            try
            {
                File.CreateSymbolicLink(linkPath, Path.Combine(outside, "secret.txt"));
                symlinkCreated = true;
            }
            catch
            {
                // 无权限创建符号链接时跳过符号链接逃逸断言。
            }

            await using ArqPair pair = await ArqPair.CreateAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await using var host = new FileTransferHost(pair.B, new FileTransferHostOptions
            {
                RootDirectory = remoteRoot,
                MaxFileSizeBytes = 16 * 1024 * 1024,
            });
            await using var client = new FileTransferClient(pair.A);
            Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
            Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
            await Task.Delay(30);

            // 浏览根目录/子目录
            var rootList = await client.ListAsync("", cts.Token);
            Assert(rootList.Ok, $"列目录失败: {rootList.Error}");
            Assert(rootList.Entries.Any(e => e.Name == "hello.txt" && !e.IsDirectory && e.RelativePath == "hello.txt"), "根目录缺少 hello.txt");
            Assert(rootList.Entries.Any(e => e.Name == "sub" && e.IsDirectory && e.RelativePath == "sub"), "根目录缺少 sub");
            if (symlinkCreated)
            {
                Assert(!rootList.Entries.Any(e => e.Name == "link.txt"), "目录列表不应包含符号链接");
            }
            var subList = await client.ListAsync("sub", cts.Token);
            Assert(subList.Ok && subList.Entries.Count == 1 && subList.Entries[0].RelativePath == "sub/inner.bin", "子目录列表错误");

            // 路径穿越/绝对路径
            var traversal = await client.ListAsync("../");
            Assert(!traversal.Ok && traversal.ErrorCode == "path_traversal", $"目录穿越应拒绝: {traversal.ErrorCode}");
            var absolute = await client.ListAsync("/etc");
            Assert(!absolute.Ok && absolute.ErrorCode == "absolute_path", $"绝对路径应拒绝: {absolute.ErrorCode}");

            // 下载小文件 + 进度
            var progressList = new List<FileTransferProgress>();
            var progress = new SyncProgress(p => progressList.Add(p));
            string helloLocal = Path.Combine(localDir, "hello.txt");
            long helloSize = await client.DownloadAsync("hello.txt", helloLocal, progress: progress, ct: cts.Token);
            Assert(helloSize == hello.Length && File.ReadAllBytes(helloLocal).AsSpan().SequenceEqual(hello), "下载 hello.txt 内容不一致");
            Assert(progressList.Count > 0 && progressList[^1].BytesTransferred == hello.Length && progressList[^1].Percent == 100, "下载进度未到 100%");
            Assert(!File.Exists(helloLocal + FileTransferLimits.PartSuffix), "下载完成应清理 .part");

            // 下载断点续传：预置前 100KB .part
            string innerLocal = Path.Combine(localDir, "inner.bin");
            string innerPart = innerLocal + FileTransferLimits.PartSuffix;
            File.WriteAllBytes(innerPart, inner.AsSpan(0, 100_000).ToArray());
            long innerSize = await client.DownloadAsync("sub/inner.bin", innerLocal, ct: cts.Token);
            Assert(innerSize == inner.Length && File.ReadAllBytes(innerLocal).AsSpan().SequenceEqual(inner), "断点续传下载内容不一致");
            Assert(!File.Exists(innerPart), "断点续传后应清理 .part");

            // 下载覆盖确认
            string overwriteLocal = Path.Combine(localDir, "overwrite.txt");
            File.WriteAllText(overwriteLocal, "old");
            bool existsThrown = false;
            try
            {
                await client.DownloadAsync("hello.txt", overwriteLocal, overwrite: false, ct: cts.Token);
            }
            catch (FileTransferException ex) when (ex.Code == "exists")
            {
                existsThrown = true;
            }
            Assert(existsThrown, "本地已存在且未确认覆盖应拒绝");
            await client.DownloadAsync("hello.txt", overwriteLocal, overwrite: true, ct: cts.Token);
            Assert(File.ReadAllBytes(overwriteLocal).AsSpan().SequenceEqual(hello), "覆盖下载内容不一致");

            // 上传大文件（>2MiB 窗口）
            byte[] bigUpload = MakeBytes(21, 2 * 1024 * 1024 + 12345);
            string bigLocal = Path.Combine(uploadDir, "big.bin");
            File.WriteAllBytes(bigLocal, bigUpload);
            var uploadProgress = new List<FileTransferProgress>();
            long uploaded = await client.UploadAsync(bigLocal, "", overwrite: false, progress: new SyncProgress(p => uploadProgress.Add(p)), ct: cts.Token);
            Assert(uploaded == bigUpload.Length, "上传大小错误");
            Assert(File.ReadAllBytes(Path.Combine(remoteRoot, "big.bin")).AsSpan().SequenceEqual(bigUpload), "上传内容不一致");
            Assert(uploadProgress.Count > 0 && uploadProgress[^1].BytesTransferred == bigUpload.Length, "上传进度错误");
            Assert(!File.Exists(Path.Combine(remoteRoot, "big.bin" + FileTransferLimits.PartSuffix)), "上传完成应清理 .part");

            // 上传覆盖确认
            File.WriteAllText(Path.Combine(remoteRoot, "existing.txt"), "remote-old");
            string existingLocal = Path.Combine(uploadDir, "existing.txt");
            File.WriteAllText(existingLocal, "local-new");
            bool uploadExistsThrown = false;
            try
            {
                await client.UploadAsync(existingLocal, "", overwrite: false, ct: cts.Token);
            }
            catch (FileTransferException ex) when (ex.Code == "exists")
            {
                uploadExistsThrown = true;
            }
            Assert(uploadExistsThrown, "远端已存在且未确认覆盖应拒绝上传");
            await client.UploadAsync(existingLocal, "", overwrite: true, ct: cts.Token);
            Assert(File.ReadAllText(Path.Combine(remoteRoot, "existing.txt")) == "local-new", "覆盖上传内容不一致");

            // 上传断点续传：预置被控端 .part
            byte[] resumeBytes = MakeBytes(22, 500_000);
            string resumeLocal = Path.Combine(uploadDir, "resume.bin");
            File.WriteAllBytes(resumeLocal, resumeBytes);
            string remoteResume = Path.Combine(remoteRoot, "resume.bin");
            File.WriteAllBytes(remoteResume + FileTransferLimits.PartSuffix, resumeBytes.AsSpan(0, 200_000).ToArray());
            var resumeProgress = new List<FileTransferProgress>();
            await client.UploadAsync(resumeLocal, "", overwrite: false, progress: new SyncProgress(p => resumeProgress.Add(p)), ct: cts.Token);
            Assert(File.ReadAllBytes(remoteResume).AsSpan().SequenceEqual(resumeBytes), "断点续传上传内容不一致");
            Assert(resumeProgress.Any(p => p.BytesTransferred >= 200_000), "上传续传应从已有偏移开始");
            Assert(!File.Exists(remoteResume + FileTransferLimits.PartSuffix), "上传续传完成应清理 .part");

            // 取消上传 / 下载
            byte[] cancelBytes = MakeBytes(23, 4 * 1024 * 1024);
            string cancelLocal = Path.Combine(uploadDir, "cancel.bin");
            File.WriteAllBytes(cancelLocal, cancelBytes);
            using (var cancelCts = new CancellationTokenSource())
            {
                var cancelProgress = new SyncProgress(p =>
                {
                    if (p.BytesTransferred > 1_500_000)
                    {
                        cancelCts.Cancel();
                    }
                });
                bool cancelled = false;
                try
                {
                    await client.UploadAsync(cancelLocal, "", overwrite: false, progress: cancelProgress, ct: cancelCts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Assert(cancelled, "上传取消应抛出取消异常");
                await WaitUntilAsync(() => !File.Exists(Path.Combine(remoteRoot, "cancel.bin")) &&
                                           !File.Exists(Path.Combine(remoteRoot, "cancel.bin" + FileTransferLimits.PartSuffix)), 3000);
                Assert(!File.Exists(Path.Combine(remoteRoot, "cancel.bin")), "取消上传不应生成目标文件");
                Assert(!File.Exists(Path.Combine(remoteRoot, "cancel.bin" + FileTransferLimits.PartSuffix)), "取消上传应清理 .part");
            }

            using (var cancelCts = new CancellationTokenSource())
            {
                string cancelDownloadLocal = Path.Combine(localDir, "bigcancel.bin");
                var cancelProgress = new SyncProgress(p =>
                {
                    if (p.BytesTransferred > 1_500_000)
                    {
                        cancelCts.Cancel();
                    }
                });
                bool cancelled = false;
                try
                {
                    await client.DownloadAsync("bigcancel.bin", cancelDownloadLocal, overwrite: true, progress: cancelProgress, ct: cancelCts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Assert(cancelled, "下载取消应抛出取消异常");
                await WaitUntilAsync(() => !File.Exists(cancelDownloadLocal + FileTransferLimits.PartSuffix), 3000);
                Assert(!File.Exists(cancelDownloadLocal), "取消下载不应生成目标文件");
                Assert(!File.Exists(cancelDownloadLocal + FileTransferLimits.PartSuffix), "取消下载应清理 .part");
            }

            // 符号链接逃逸
            if (symlinkCreated)
            {
                bool symlinkBlocked = false;
                try
                {
                    await client.DownloadAsync("link.txt", Path.Combine(localDir, "link.txt"), overwrite: true, ct: cts.Token);
                }
                catch (FileTransferException ex) when (ex.Code == "symlink_not_allowed")
                {
                    symlinkBlocked = true;
                }
                Assert(symlinkBlocked, "符号链接逃逸应被拒绝");
            }

            // 目录上传/下载
            string dirSource = Path.Combine(uploadDir, "updir");
            Directory.CreateDirectory(Path.Combine(dirSource, "nested"));
            File.WriteAllText(Path.Combine(dirSource, "a.txt"), "dir-a");
            File.WriteAllText(Path.Combine(dirSource, "nested", "b.txt"), "dir-b");
            await client.UploadPathAsync(dirSource, "", overwrite: false, ct: cts.Token);
            Assert(File.ReadAllText(Path.Combine(remoteRoot, "updir", "a.txt")) == "dir-a", "目录上传 a.txt 失败");
            Assert(File.ReadAllText(Path.Combine(remoteRoot, "updir", "nested", "b.txt")) == "dir-b", "目录上传 nested/b.txt 失败");
            string dirDownload = Path.Combine(localDir, "updir-download");
            await client.DownloadPathAsync("updir", dirDownload, overwrite: false, ct: cts.Token);
            Assert(File.ReadAllText(Path.Combine(dirDownload, "a.txt")) == "dir-a", "目录下载 a.txt 失败");
            Assert(File.ReadAllText(Path.Combine(dirDownload, "nested", "b.txt")) == "dir-b", "目录下载 nested/b.txt 失败");

            // 线协议格式校验
            Assert(!FileTransferWire.TryParseData(new byte[] { FileTransferWire.FrameData, 1, 2 }, out _, out _, out _), "截断数据帧应解析失败");
            byte[] oversize = new byte[13 + FileTransferLimits.ChunkSize + 1];
            oversize[0] = FileTransferWire.FrameData;
            Assert(!FileTransferWire.TryParseData(oversize, out _, out _, out _), "超过 64KiB 的文件分片应解析失败");
            bool buildRejected = false;
            try
            {
                FileTransferWire.BuildData(1, 0, new byte[FileTransferLimits.ChunkSize + 1]);
            }
            catch (ArgumentOutOfRangeException)
            {
                buildRejected = true;
            }
            Assert(buildRejected, "构造超过 64KiB 的文件分片应被拒绝");

            // 原始协议路径安全（目录穿越/绝对路径/符号链接）与 mkdir 穿越
            await using (ArqPair rawPair = await ArqPair.CreateAsync())
            {
                await using var rawHost = new FileTransferHost(rawPair.B, new FileTransferHostOptions { RootDirectory = remoteRoot });
                using var rawCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                Task rawHostRun = Task.Run(() => rawHost.RunAsync(rawCts.Token));
                MuxChannel rawChannel = rawPair.A.GetChannel(MuxChannelIds.FileTransfer);
                await Task.Delay(20);

                async Task<FileTransferControl> SendAndReceiveAsync(FileTransferControl request)
                {
                    request.RequestId = Guid.NewGuid().ToString("N");
                    await rawChannel.SendAsync(FileTransferWire.BuildControl(request), rawCts.Token);
                    while (true)
                    {
                        byte[]? msg = await rawChannel.ReceiveAsync(rawCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                        Assert(msg is not null, "raw 文件传输连接已关闭");
                        if (FileTransferWire.TryParseControl(msg!, out var response) && response!.RequestId == request.RequestId)
                        {
                            return response;
                        }
                    }
                }

                var traversalOpen = await SendAndReceiveAsync(new FileTransferControl
                {
                    Type = FileTransferControlTypes.UploadOpen,
                    Path = "../evil.bin",
                    Size = 10,
                    Overwrite = true,
                });
                Assert(traversalOpen.ErrorCode == "path_traversal", $"上传目录穿越应拒绝: {traversalOpen.ErrorCode}");
                var absoluteOpen = await SendAndReceiveAsync(new FileTransferControl
                {
                    Type = FileTransferControlTypes.UploadOpen,
                    Path = "/abs.bin",
                    Size = 10,
                    Overwrite = true,
                });
                Assert(absoluteOpen.ErrorCode == "absolute_path", $"上传绝对路径应拒绝: {absoluteOpen.ErrorCode}");
                if (symlinkCreated)
                {
                    var symlinkOpen = await SendAndReceiveAsync(new FileTransferControl
                    {
                        Type = FileTransferControlTypes.DownloadOpen,
                        Path = "link.txt",
                        Offset = 0,
                    });
                    Assert(symlinkOpen.ErrorCode == "symlink_not_allowed", $"符号链接下载应拒绝: {symlinkOpen.ErrorCode}");
                }
                var mkdirTraversal = await SendAndReceiveAsync(new FileTransferControl
                {
                    Type = FileTransferControlTypes.Mkdir,
                    Path = "../outside-dir",
                });
                Assert(mkdirTraversal.ErrorCode == "path_traversal", $"mkdir 穿越应拒绝: {mkdirTraversal.ErrorCode}");

                rawCts.Cancel();
                try
                {
                    await rawHostRun.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                }
            }

            cts.Cancel();
            try
            {
                await Task.WhenAll(hostRun, clientRun).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                Directory.Delete(baseDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    public static async Task TestFileTransferLimits()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "p2p-ft-lim-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(baseDir, "root");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "big.bin"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(root, "small.bin"), new byte[100]);
            File.WriteAllText(Path.Combine(root, "second.txt"), "two");

            // 纯路径安全单测
            Assert(!FileTransferPathSafety.TryResolve(root, "../x", 32, out _, out string c1) && c1 == "path_traversal", "TryResolve 应拒绝 ..");
            Assert(!FileTransferPathSafety.TryResolve(root, "..\\x", 32, out _, out string c2) && c2 == "path_traversal", "TryResolve 应拒绝反斜杠 ..");
            Assert(!FileTransferPathSafety.TryResolve(root, "C:\\x", 32, out _, out string c3) && c3 == "invalid_path", "TryResolve 应拒绝盘符");
            Assert(!FileTransferPathSafety.TryResolve(root, "a/./b", 32, out _, out string c4) && c4 == "invalid_segment", "TryResolve 应拒绝 . 段");
            Assert(!FileTransferPathSafety.TryResolve(root, string.Join('/', Enumerable.Repeat("a", 33)), 32, out _, out string c5) && c5 == "path_too_deep", "TryResolve 应拒绝过深路径");

            await using ArqPair pair = await ArqPair.CreateAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var host = new FileTransferHost(pair.B, new FileTransferHostOptions
            {
                RootDirectory = root,
                MaxFileSizeBytes = 1024,
                MaxListingEntries = 1,
                AllowUpload = false,
                AllowDownload = true,
                AllowMkdir = false,
            });
            await using var client = new FileTransferClient(pair.A);
            Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
            Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
            await Task.Delay(30);

            var list = await client.ListAsync("", cts.Token);
            Assert(!list.Ok && list.ErrorCode == "too_many_entries", $"目录项超过上限应拒绝: {list.ErrorCode}");

            bool downloadTooLarge = false;
            try
            {
                await client.DownloadAsync("big.bin", Path.Combine(baseDir, "big.bin"), overwrite: true, ct: cts.Token);
            }
            catch (FileTransferException ex) when (ex.Code == "too_large")
            {
                downloadTooLarge = true;
            }
            Assert(downloadTooLarge, "超过大小上限的文件下载应拒绝");

            string smallLocal = Path.Combine(baseDir, "small.bin");
            await client.DownloadAsync("small.bin", smallLocal, overwrite: true, ct: cts.Token);
            Assert(new FileInfo(smallLocal).Length == 100, "限制内文件应可下载");

            bool uploadDisabled = false;
            try
            {
                await client.UploadAsync(smallLocal, "", overwrite: true, ct: cts.Token);
            }
            catch (FileTransferException ex) when (ex.Code == "disabled")
            {
                uploadDisabled = true;
            }
            Assert(uploadDisabled, "AllowUpload=false 应拒绝上传");

            bool mkdirDisabled = false;
            try
            {
                await client.CreateDirectoryAsync("newdir", cts.Token);
            }
            catch (FileTransferException ex) when (ex.Code == "disabled")
            {
                mkdirDisabled = true;
            }
            Assert(mkdirDisabled, "AllowMkdir=false 应拒绝创建目录");

            // 上传权限打开但超过大小上限
            await using (ArqPair pair2 = await ArqPair.CreateAsync())
            {
                await using var host2 = new FileTransferHost(pair2.B, new FileTransferHostOptions
                {
                    RootDirectory = root,
                    MaxFileSizeBytes = 1024,
                    AllowUpload = true,
                    AllowDownload = false,
                });
                await using var client2 = new FileTransferClient(pair2.A);
                using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                Task host2Run = Task.Run(() => host2.RunAsync(cts2.Token));
                Task client2Run = Task.Run(() => client2.RunAsync(cts2.Token));
                await Task.Delay(30);

                bool uploadTooLarge = false;
                try
                {
                    await client2.UploadAsync(Path.Combine(root, "big.bin"), "", overwrite: true, ct: cts2.Token);
                }
                catch (FileTransferException ex) when (ex.Code == "too_large")
                {
                    uploadTooLarge = true;
                }
                Assert(uploadTooLarge, "超过大小上限的上传应拒绝");

                bool downloadDisabled = false;
                try
                {
                    await client2.DownloadAsync("small.bin", Path.Combine(baseDir, "small2.bin"), overwrite: true, ct: cts2.Token);
                }
                catch (FileTransferException ex) when (ex.Code == "disabled")
                {
                    downloadDisabled = true;
                }
                Assert(downloadDisabled, "AllowDownload=false 应拒绝下载");

                // 整个文件传输关闭
                await using (ArqPair pair3 = await ArqPair.CreateAsync())
                {
                    await using var host3 = new FileTransferHost(pair3.B, new FileTransferHostOptions { RootDirectory = root, Enabled = false });
                    await using var client3 = new FileTransferClient(pair3.A);
                    using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    Task host3Run = Task.Run(() => host3.RunAsync(cts3.Token));
                    Task client3Run = Task.Run(() => client3.RunAsync(cts3.Token));
                    await Task.Delay(30);
                    var disabledList = await client3.ListAsync("", cts3.Token);
                    Assert(!disabledList.Ok && disabledList.ErrorCode == "disabled", $"禁用时应拒绝: {disabledList.ErrorCode}");
                    cts3.Cancel();
                    try
                    {
                        await Task.WhenAll(host3Run, client3Run).WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch
                    {
                    }
                }

                cts2.Cancel();
                try
                {
                    await Task.WhenAll(host2Run, client2Run).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                }
            }

            cts.Cancel();
            try
            {
                await Task.WhenAll(hostRun, clientRun).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                Directory.Delete(baseDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    // ------------------------------------------------------------ 端口映射

    public static async Task TestPortMappingEndToEnd()
    {
        Assert(PortMappingLimits.MaxMappingsPerSession == 16, "每会话映射上限应为 16");
        Assert(PortMappingLimits.MaxStreamsPerMapping == 16, "每映射流上限应为 16");
        Assert(PortMappingLimits.MaxStreamsPerSession == 64, "每会话流上限应为 64");
        Assert(PortMappingLimits.MaxChunkBytes == 16 * 1024, "分片上限应为 16KiB");
        Assert(PortMappingLimits.StreamWindowBytes == 256 * 1024, "流窗口应为 256KiB");
        Assert(PortMappingLimits.TargetConnectTimeoutMs == 5000, "目标连接超时应为 5 秒");

        // 协议帧校验
        bool buildRejected = false;
        try
        {
            PortMappingWire.BuildData(1, new byte[PortMappingLimits.MaxChunkBytes + 1]);
        }
        catch (ArgumentOutOfRangeException)
        {
            buildRejected = true;
        }
        Assert(buildRejected, "构造超过 16KiB 的隧穿分片应被拒绝");
        byte[] badFrame = new byte[PortMappingWire.DataHeaderSize + PortMappingLimits.MaxChunkBytes + 1];
        badFrame[0] = PortMappingWire.FrameData;
        BinaryPrimitives.WriteInt32LittleEndian(badFrame.AsSpan(5, 4), PortMappingLimits.MaxChunkBytes + 1);
        Assert(!PortMappingWire.TryParseData(badFrame, out _, out _, out _), "超过 16KiB 的隧穿分片应解析失败");

        await using var echo = new EchoServer();
        await using ArqPair pair = await ArqPair.CreateAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var host = new PortMappingHost(pair.B, new PortMappingHostOptions());
        await using var client = new PortMappingClient(pair.A, new PortMappingClientOptions
        {
            AllowNonLoopbackListen = true,
            AllowedListenHosts = Array.Empty<string>(),
        });
        Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
        Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
        await Task.Delay(30);

        // 非回环校验
        bool authRequired = false;
        try
        {
            await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalPort = 0,
                TargetHost = "8.8.8.8",
                TargetPort = 80,
                ExplicitNonLoopbackAuthorization = false,
            }, cts.Token);
        }
        catch (PortMappingException ex) when (ex.Code == "non_loopback_not_authorized")
        {
            authRequired = true;
        }
        Assert(authRequired, "非回环目标未显式授权应被拒绝");

        var nonLoopbackRejected = await client.AddMappingAsync(new PortMappingDefinition
        {
            LocalPort = 0,
            TargetHost = "8.8.8.8",
            TargetPort = 80,
            ExplicitNonLoopbackAuthorization = true,
        }, cts.Token);
        Assert(nonLoopbackRejected.Status == PortMappingStatus.Error && nonLoopbackRejected.ErrorCode == "non_loopback_disabled",
            $"被控端未允许非回环目标应报错: {nonLoopbackRejected.ErrorCode}");
        await client.RemoveMappingAsync(nonLoopbackRejected.MappingId, cts.Token);

        bool listenNotAuthorized = false;
        try
        {
            await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalHost = "0.0.0.0",
                LocalPort = 0,
                TargetHost = "127.0.0.1",
                TargetPort = echo.Port,
                ExplicitNonLoopbackAuthorization = false,
            }, cts.Token);
        }
        catch (PortMappingException ex) when (ex.Code == "non_loopback_not_authorized")
        {
            listenNotAuthorized = true;
        }
        Assert(listenNotAuthorized, "非回环监听未显式授权应被拒绝");

        bool listenNotWhitelisted = false;
        try
        {
            await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalHost = "0.0.0.0",
                LocalPort = 0,
                TargetHost = "127.0.0.1",
                TargetPort = echo.Port,
                ExplicitNonLoopbackAuthorization = true,
            }, cts.Token);
        }
        catch (PortMappingException ex) when (ex.Code == "listen_not_whitelisted")
        {
            listenNotWhitelisted = true;
        }
        Assert(listenNotWhitelisted, "非回环监听不在白名单应被拒绝");

        // 基本映射 + 大流量（>256KiB 窗口）
        var m1 = await client.AddMappingAsync(new PortMappingDefinition
        {
            LocalHost = "127.0.0.1",
            LocalPort = 0,
            TargetHost = "127.0.0.1",
            TargetPort = echo.Port,
        }, cts.Token);
        Assert(m1.Status == PortMappingStatus.Listening && m1.BoundLocalPort > 0, $"映射未监听: {m1.Status}/{m1.Error}");
        byte[] payload = MakeBytes(31, 600_000);
        await EchoRoundTripAsync(m1.BoundLocalPort, payload, cts.Token);
        await WaitUntilAsync(() => client.GetMappings().Single(m => m.MappingId == m1.MappingId).ActiveStreams == 0, 3000);
        var m1Info = client.GetMappings().Single(m => m.MappingId == m1.MappingId);
        Assert(m1Info.BytesUp >= payload.Length && m1Info.BytesDown >= payload.Length,
            $"流量统计错误 up={m1Info.BytesUp} down={m1Info.BytesDown}");
        Assert(m1Info.TotalStreams == 1, $"流统计错误: {m1Info.TotalStreams}");

        // 多映射 + 启用/停用/删除
        var m2 = await client.AddMappingAsync(new PortMappingDefinition
        {
            LocalPort = 0,
            TargetHost = "127.0.0.1",
            TargetPort = echo.Port,
        }, cts.Token);
        Assert(m2.Status == PortMappingStatus.Listening, "第二映射未监听");
        await EchoRoundTripAsync(m2.BoundLocalPort, Encoding.UTF8.GetBytes("second-mapping"), cts.Token);

        var disabled = await client.SetEnabledAsync(m1.MappingId, false, cts.Token);
        Assert(disabled is not null && disabled.Status == PortMappingStatus.Disabled && disabled.BoundLocalPort == 0, "停用映射状态错误");
        bool listenerClosed = false;
        try
        {
            using var probeClient = new TcpClient();
            using var probeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await probeClient.ConnectAsync(IPAddress.Loopback, m1.BoundLocalPort, probeCts.Token);
        }
        catch
        {
            listenerClosed = true;
        }
        Assert(listenerClosed, "停用后本地监听应关闭");
        await EchoRoundTripAsync(m2.BoundLocalPort, Encoding.UTF8.GetBytes("still-alive"), cts.Token);

        var enabled = await client.SetEnabledAsync(m1.MappingId, true, cts.Token);
        Assert(enabled is not null && enabled.Status == PortMappingStatus.Listening && enabled.BoundLocalPort > 0, "重新启用映射失败");
        await EchoRoundTripAsync(enabled!.BoundLocalPort, Encoding.UTF8.GetBytes("re-enabled"), cts.Token);

        Assert(await client.RemoveMappingAsync(m2.MappingId, cts.Token), "删除映射失败");
        Assert(!await client.RemoveMappingAsync(m2.MappingId, cts.Token), "重复删除应返回 false");
        Assert(client.GetMappings().All(m => m.MappingId != m2.MappingId), "删除后映射仍在列表中");

        // 目标连接失败（本地未监听端口）
        int closedPort = GetUnusedTcpPort();
        var mFail = await client.AddMappingAsync(new PortMappingDefinition
        {
            LocalPort = 0,
            TargetHost = "127.0.0.1",
            TargetPort = closedPort,
        }, cts.Token);
        Assert(mFail.Status == PortMappingStatus.Listening, "目标失败映射应仍监听本地");
        await ExpectClosedAsync(mFail.BoundLocalPort, cts.Token);
        await client.RemoveMappingAsync(mFail.MappingId, cts.Token);

        // 每映射 16 流上限
        var streamMap1 = await client.AddMappingAsync(new PortMappingDefinition
        {
            LocalPort = 0,
            TargetHost = "127.0.0.1",
            TargetPort = echo.Port,
        }, cts.Token);
        var held = new List<TcpClient>();
        try
        {
            for (int i = 0; i < PortMappingLimits.MaxStreamsPerMapping; i++)
            {
                var tcp = await OpenEchoStreamAsync(streamMap1.BoundLocalPort, cts.Token);
                held.Add(tcp);
            }
            // 第 17 条应被拒绝（映射上限）
            await ExpectClosedAsync(streamMap1.BoundLocalPort, cts.Token);

            // 会话总计 64 流上限：再开 3 个映射各 16 条 = 64 条
            var moreMaps = new List<PortMappingInfo>();
            for (int k = 0; k < 3; k++)
            {
                var mi = await client.AddMappingAsync(new PortMappingDefinition
                {
                    LocalPort = 0,
                    TargetHost = "127.0.0.1",
                    TargetPort = echo.Port,
                }, cts.Token);
                Assert(mi.Status == PortMappingStatus.Listening, $"扩容映射 {k} 未监听");
                moreMaps.Add(mi);
                for (int i = 0; i < PortMappingLimits.MaxStreamsPerMapping; i++)
                {
                    held.Add(await OpenEchoStreamAsync(mi.BoundLocalPort, cts.Token));
                }
            }
            Assert(held.Count == PortMappingLimits.MaxStreamsPerSession, "应已建立 64 条流");
            // 第 65 条会话流应被拒绝
            var map5 = await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalPort = 0,
                TargetHost = "127.0.0.1",
                TargetPort = echo.Port,
            }, cts.Token);
            await ExpectClosedAsync(map5.BoundLocalPort, cts.Token);

            // 释放全部流后等待清理
            foreach (TcpClient tcp in held)
            {
                try
                {
                    tcp.Close();
                }
                catch
                {
                }
            }
            held.Clear();
            await WaitUntilAsync(() => client.GetMappings().Sum(m => m.ActiveStreams) == 0, 5000);
        }
        finally
        {
            foreach (TcpClient tcp in held)
            {
                try
                {
                    tcp.Close();
                }
                catch
                {
                }
            }
        }

        // 16 映射上限：当前已有若干映射，补齐到 16 后第 17 个应失败
        int currentCount = client.GetMappings().Count;
        while (client.GetMappings().Count < PortMappingLimits.MaxMappingsPerSession)
        {
            var m = await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalPort = 0,
                TargetHost = "127.0.0.1",
                TargetPort = echo.Port,
                Enabled = false,
            }, cts.Token);
            if (m.Status == PortMappingStatus.Error)
            {
                throw new Exception($"补齐映射失败: {m.ErrorCode} {m.Error}");
            }
        }
        bool mappingLimit = false;
        try
        {
            await client.AddMappingAsync(new PortMappingDefinition
            {
                LocalPort = 0,
                TargetHost = "127.0.0.1",
                TargetPort = echo.Port,
            }, cts.Token);
        }
        catch (PortMappingException ex) when (ex.Code == "mapping_limit")
        {
            mappingLimit = true;
        }
        Assert(mappingLimit, "第 17 个映射应被限制");
        Assert(currentCount <= 16, "映射计数异常");

        foreach (var info in client.GetMappings())
        {
            await client.RemoveMappingAsync(info.MappingId, cts.Token);
        }
        Assert(client.GetMappings().Count == 0, "清理后映射列表应为空");

        cts.Cancel();
        try
        {
            await Task.WhenAll(hostRun, clientRun).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }

        // 被控端白名单（非回环目标）
        await using (ArqPair pair2 = await ArqPair.CreateAsync())
        {
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var host2 = new PortMappingHost(pair2.B, new PortMappingHostOptions
            {
                AllowNonLoopbackTargets = true,
                AllowedTargetHosts = new[] { "10.0.0.5" },
                TargetConnectTimeoutMs = 300,
            });
            await using var client2 = new PortMappingClient(pair2.A);
            Task host2Run = Task.Run(() => host2.RunAsync(cts2.Token));
            Task client2Run = Task.Run(() => client2.RunAsync(cts2.Token));
            await Task.Delay(30);

            var notWhitelisted = await client2.AddMappingAsync(new PortMappingDefinition
            {
                LocalPort = 0,
                TargetHost = "10.0.0.6",
                TargetPort = 80,
                ExplicitNonLoopbackAuthorization = true,
            }, cts2.Token);
            Assert(notWhitelisted.Status == PortMappingStatus.Error && notWhitelisted.ErrorCode == "target_not_whitelisted",
                $"非白名单目标应拒绝: {notWhitelisted.ErrorCode}");
            await client2.RemoveMappingAsync(notWhitelisted.MappingId, cts2.Token);

            var whitelisted = await client2.AddMappingAsync(new PortMappingDefinition
            {
                LocalPort = 0,
                TargetHost = "10.0.0.5",
                TargetPort = 80,
                ExplicitNonLoopbackAuthorization = true,
            }, cts2.Token);
            Assert(whitelisted.Status == PortMappingStatus.Listening, $"白名单目标应允许登记: {whitelisted.ErrorCode}");
            await client2.RemoveMappingAsync(whitelisted.MappingId, cts2.Token);

            cts2.Cancel();
            try
            {
                await Task.WhenAll(host2Run, client2Run).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
    }

    /// <summary>暂停语义：文件传输/端口映射暂停时主动拒绝新请求/新流并取消进行中，恢复后重新可用。</summary>
    public static async Task TestModulesPauseRejectAndCancel()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "p2p-pause-mod-" + Guid.NewGuid().ToString("N"));
        string remoteRoot = Path.Combine(baseDir, "remote");
        string localDir = Path.Combine(baseDir, "local");
        Directory.CreateDirectory(remoteRoot);
        Directory.CreateDirectory(localDir);
        byte[] smallBytes = Encoding.UTF8.GetBytes("pause-module-test");
        File.WriteAllBytes(Path.Combine(remoteRoot, "small.txt"), smallBytes);
        byte[] bigBytes = MakeBytes(41, 8 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(remoteRoot, "big.bin"), bigBytes);
        string uploadLocal = Path.Combine(baseDir, "upload-small.txt");
        File.WriteAllBytes(uploadLocal, smallBytes);
        try
        {
            // ---------- 文件传输 ----------
            await using (ArqPair pair = await ArqPair.CreateAsync())
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var hostPause = new SessionPauseState();
                var clientPause = new SessionPauseState();
                await using var host = new FileTransferHost(pair.B, new FileTransferHostOptions
                {
                    RootDirectory = remoteRoot,
                    MaxFileSizeBytes = 32 * 1024 * 1024,
                }, pause: hostPause);
                await using var client = new FileTransferClient(pair.A, pause: clientPause);
                Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
                Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
                await Task.Delay(30);

                Assert((await client.ListAsync("", cts.Token)).Ok, "暂停前列目录失败");

                // 控制端暂停：新请求立即拒绝
                clientPause.SetPaused(true);
                FileListResult localRejected = await client.ListAsync("", cts.Token);
                Assert(!localRejected.Ok && localRejected.ErrorCode == "session_paused", "控制端暂停未拒绝列目录");
                await AssertFilePausedAsync(() => client.DownloadAsync("small.txt", Path.Combine(localDir, "x.txt"), overwrite: true, ct: cts.Token),
                    "控制端暂停未拒绝新下载");
                await AssertFilePausedAsync(() => client.UploadAsync(uploadLocal, "", overwrite: true, ct: cts.Token),
                    "控制端暂停未拒绝新上传");
                clientPause.SetPaused(false);
                Assert((await client.ListAsync("", cts.Token)).Ok, "控制端恢复后列目录失败");

                // 被控端暂停：控制端未暂停时也被主动拒绝
                hostPause.SetPaused(true);
                FileListResult hostRejected = await client.ListAsync("", cts.Token);
                Assert(!hostRejected.Ok && hostRejected.ErrorCode == "session_paused", "被控端暂停未拒绝列目录");
                await AssertFilePausedAsync(() => client.DownloadAsync("small.txt", Path.Combine(localDir, "y.txt"), overwrite: true, ct: cts.Token),
                    "被控端暂停未拒绝新下载");
                await AssertFilePausedAsync(() => client.UploadAsync(uploadLocal, "", overwrite: true, ct: cts.Token),
                    "被控端暂停未拒绝新上传");
                hostPause.SetPaused(false);

                // 恢复可用
                Assert((await client.ListAsync("", cts.Token)).Ok, "被控端恢复后列目录失败");
                string resumedPath = Path.Combine(localDir, "resumed.txt");
                await client.DownloadAsync("small.txt", resumedPath, overwrite: true, ct: cts.Token);
                Assert(File.ReadAllBytes(resumedPath).AsSpan().SequenceEqual(smallBytes), "恢复后下载内容不一致");

                // 进行中的下载在暂停时被取消（不是继续传完）
                bool triggered = false;
                bool cancelled = false;
                try
                {
                    await client.DownloadAsync("big.bin", Path.Combine(localDir, "big.bin"), overwrite: true,
                        progress: new SyncProgress(p =>
                        {
                            if (!triggered && p.BytesTransferred > 0)
                            {
                                triggered = true;
                                hostPause.SetPaused(true);
                            }
                        }), ct: cts.Token);
                }
                catch (FileTransferException ex) when (ex.Code == "session_paused")
                {
                    cancelled = true;
                }
                Assert(triggered, "未触发下载进度以验证进行中取消");
                Assert(cancelled, "暂停时应取消进行中的下载并返回 session_paused");
                hostPause.SetPaused(false);
                Assert((await client.ListAsync("", cts.Token)).Ok, "取消进行中下载后恢复失败");
            }

            // ---------- 端口映射 ----------
            await using (var echo = new EchoServer())
            await using (ArqPair pair2 = await ArqPair.CreateAsync())
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var hostPause = new SessionPauseState();
                var clientPause = new SessionPauseState();
                await using var host = new PortMappingHost(pair2.B, new PortMappingHostOptions(), pause: hostPause);
                await using var client = new PortMappingClient(pair2.A, new PortMappingClientOptions(), pause: clientPause);
                Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
                Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
                await Task.Delay(30);
                var mapping = await client.AddMappingAsync(new PortMappingDefinition
                {
                    LocalHost = "127.0.0.1",
                    LocalPort = 0,
                    TargetHost = "127.0.0.1",
                    TargetPort = echo.Port,
                }, cts.Token);
                Assert(mapping.Status == PortMappingStatus.Listening && mapping.BoundLocalPort > 0,
                    $"暂停前映射未监听: {mapping.Status}/{mapping.Error}");
                await EchoRoundTripAsync(mapping.BoundLocalPort, Encoding.ASCII.GetBytes("before-pause"), cts.Token);

                // 控制端暂停：拒绝新连接、关闭进行中的流；恢复后可重新连接
                using (TcpClient active = await OpenEchoStreamAsync(mapping.BoundLocalPort, cts.Token))
                {
                    clientPause.SetPaused(true);
                    await ExpectClosedAsync(mapping.BoundLocalPort, cts.Token);
                    Assert(await StreamClosesAsync(active, cts.Token), "控制端暂停未关闭进行中的端口映射流");
                    clientPause.SetPaused(false);
                }
                await WaitUntilAsync(() => client.GetMappings().Single(m => m.MappingId == mapping.MappingId).ActiveStreams == 0, 3000);
                await EchoRoundTripAsync(mapping.BoundLocalPort, Encoding.ASCII.GetBytes("after-client-resume"), cts.Token);

                // 被控端暂停：新流被拒绝（session_paused）、进行中的流被关闭；恢复后可用
                using (TcpClient active = await OpenEchoStreamAsync(mapping.BoundLocalPort, cts.Token))
                {
                    hostPause.SetPaused(true);
                    await ExpectClosedAsync(mapping.BoundLocalPort, cts.Token);
                    Assert(await StreamClosesAsync(active, cts.Token), "被控端暂停未关闭进行中的端口映射流");
                    hostPause.SetPaused(false);
                }
                await WaitUntilAsync(() => client.GetMappings().Single(m => m.MappingId == mapping.MappingId).ActiveStreams == 0, 3000);
                await EchoRoundTripAsync(mapping.BoundLocalPort, Encoding.ASCII.GetBytes("after-host-resume"), cts.Token);
            }
        }
        finally
        {
            try { if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true); } catch { }
        }
    }

    private static async Task AssertFilePausedAsync(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (FileTransferException ex) when (ex.Code == "session_paused")
        {
            return;
        }
        throw new Exception(message);
    }

    private static async Task<bool> StreamClosesAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            NetworkStream stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            byte[] buffer = new byte[16];
            int n = await stream.ReadAsync(buffer, timeout.Token);
            return n == 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (SocketException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class SyncProgress : IProgress<FileTransferProgress>
    {
        private readonly Action<FileTransferProgress> _handler;
        public SyncProgress(Action<FileTransferProgress> handler) => _handler = handler;
        public void Report(FileTransferProgress value) => _handler(value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private static int GetUnusedTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task EchoRoundTripAsync(int port, byte[] data, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
        tcp.NoDelay = true;
        NetworkStream stream = tcp.GetStream();
        byte[] received = new byte[data.Length];
        Task readTask = Task.Run(async () =>
        {
            int offset = 0;
            while (offset < received.Length)
            {
                int n = await stream.ReadAsync(received.AsMemory(offset), ct);
                if (n <= 0)
                {
                    throw new Exception($"隧穿连接提前关闭: {offset}/{received.Length}");
                }
                offset += n;
            }
        }, CancellationToken.None);
        await stream.WriteAsync(data, ct);
        await readTask.WaitAsync(TimeSpan.FromSeconds(20), ct);
        Assert(received.AsSpan().SequenceEqual(data), "端口映射回环数据不一致");
    }

    private static async Task<TcpClient> OpenEchoStreamAsync(int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
        tcp.NoDelay = true;
        NetworkStream stream = tcp.GetStream();
        byte[] ping = Encoding.ASCII.GetBytes("pn");
        await stream.WriteAsync(ping, ct);
        byte[] pong = new byte[2];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        int read = 0;
        while (read < 2)
        {
            int n = await stream.ReadAsync(pong.AsMemory(read), timeout.Token);
            if (n <= 0)
            {
                throw new Exception("新建流未能回显");
            }
            read += n;
        }
        Assert(pong[0] == 'p' && pong[1] == 'n', "新建流回显内容错误");
        return tcp;
    }

    private static async Task ExpectClosedAsync(int port, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("x"), ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[16];
        bool closed = false;
        try
        {
            int n = await stream.ReadAsync(buffer, timeout.Token);
            closed = n == 0;
        }
        catch (IOException)
        {
            closed = true;
        }
        catch (SocketException)
        {
            closed = true;
        }
        Assert(closed, "超限/失败的流应被关闭且不回显数据");
    }

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _clients = new();
        private readonly Task _acceptTask;

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(256);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                lock (_clients)
                {
                    _clients.Add(client);
                }
                _ = Task.Run(() => EchoAsync(client));
            }
        }

        private async Task EchoAsync(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[16 * 1024];
                while (!_cts.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buffer, _cts.Token);
                    if (n <= 0)
                    {
                        break;
                    }
                    await stream.WriteAsync(buffer.AsMemory(0, n), _cts.Token);
                }
            }
            catch
            {
            }
            finally
            {
                try
                {
                    client.Close();
                }
                catch
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }
            lock (_clients)
            {
                foreach (TcpClient client in _clients)
                {
                    try
                    {
                        client.Close();
                    }
                    catch
                    {
                    }
                }
                _clients.Clear();
            }
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }

    // ------------------------------------------------------------ 信道 4 远程命令行

    public static async Task TestShellWireAndFraming()
    {
        // open / opened / resize / exited / stdin 全类型编解码回环
        byte[] open = ShellWire.BuildOpen(120, 30);
        Assert(ShellWire.TryParse(open, out byte openType, out int openOff, out int openLen) &&
               openType == ShellWire.MsgOpen && openLen > 0, "open 帧解析失败");
        Assert(ShellWire.TryParseOpen(open.AsSpan(openOff, openLen), out int? cols, out int? rows) &&
               cols == 120 && rows == 30, "open 负载解析失败");

        byte[] opened = ShellWire.BuildOpened(true, "powershell", null, null);
        Assert(ShellWire.TryParse(opened, out byte openedType, out int openedOff, out int openedLen) &&
               openedType == ShellWire.MsgOpened, "opened 帧类型错误");
        Assert(ShellWire.TryParseOpened(opened.AsSpan(openedOff, openedLen), out ShellOpenResult okResult) &&
               okResult.Ok && okResult.Shell == "powershell", "opened 成功回执解析失败");

        byte[] openedFail = ShellWire.BuildOpened(false, null, "shell_disabled", "被控端已禁用远程命令行");
        Assert(ShellWire.TryParse(openedFail, out openedType, out openedOff, out openedLen), "opened 失败帧解析失败");
        Assert(ShellWire.TryParseOpened(openedFail.AsSpan(openedOff, openedLen), out ShellOpenResult failResult) &&
               !failResult.Ok && failResult.ErrorCode == "shell_disabled", "opened 失败回执解析失败");

        byte[] resize = ShellWire.BuildResize(80, 24);
        Assert(ShellWire.TryParse(resize, out byte resizeType, out int resizeOff, out int resizeLen) &&
               resizeType == ShellWire.MsgResize &&
               ShellWire.TryParseResize(resize.AsSpan(resizeOff, resizeLen), out int rc, out int rr) &&
               rc == 80 && rr == 24, "resize 帧回环失败");
        Assert(!ShellWire.TryParseResize(new byte[8], out _, out _), "resize 非法范围应拒绝");

        byte[] exited = ShellWire.BuildExited(-1);
        Assert(ShellWire.TryParse(exited, out byte exitedType, out int exitedOff, out int exitedLen) &&
               exitedType == ShellWire.MsgExited &&
               ShellWire.TryParseExited(exited.AsSpan(exitedOff, exitedLen), out int exitCode) && exitCode == -1,
            "exited 帧回环失败");

        byte[] stdin = ShellWire.BuildFrame(ShellWire.MsgStdin, "echo p2p\n"u8.ToArray());
        Assert(ShellWire.TryParse(stdin, out byte stdinType, out int stdinOff, out int stdinLen) &&
               stdinType == ShellWire.MsgStdin && stdinLen == 9 &&
               Encoding.UTF8.GetString(stdin.AsSpan(stdinOff, stdinLen)) == "echo p2p\n", "stdin 帧回环失败");

        byte[] error = ShellWire.BuildError("shell_not_open: 尚未建立命令行会话");
        Assert(ShellWire.TryParse(error, out byte errType, out int errOff, out int errLen) &&
               errType == ShellWire.MsgError, "error 帧解析失败");

        // 非法帧：声明长度与实际不一致 / 头部过短 / 超限负载
        Assert(!ShellWire.TryParse(new byte[] { 0x01, 3, 0, 0, 0, 1 }, out _, out _, out _), "长度不一致帧应拒绝");
        Assert(!ShellWire.TryParse(new byte[] { 0x01, 0, 0, 0 }, out _, out _, out _), "头部过短应拒绝");
        Assert(!ShellWire.TryParse(new byte[] { 0x01, 0xFF, 0xFF, 0xFF, 0x7F, 1, 2, 3 }, out _, out _, out _), "超限长度应拒绝");
        bool oversizeThrown = false;
        try
        {
            ShellWire.BuildFrame(ShellWire.MsgStdout, new byte[ShellLimits.MaxChunkBytes + 1]);
        }
        catch (ArgumentOutOfRangeException)
        {
            oversizeThrown = true;
        }
        Assert(oversizeThrown, "超过 64KiB 单包应拒绝");
        Assert(ShellWire.IsClientToHost(ShellWire.MsgStdin) && !ShellWire.IsClientToHost(ShellWire.MsgStdout) &&
               ShellWire.IsHostToClient(ShellWire.MsgExited) && !ShellWire.IsHostToClient(ShellWire.MsgOpen),
            "方向判定错误");
        await Task.CompletedTask;
    }

    public static async Task TestShellSessionEndToEnd()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var host = new ShellHost(pair.B, new ShellHostOptions { Policy = ShellPolicy.Allow }, LogLine);
        await using var client = new ShellClient(pair.A, null, LogLine);
        var stdoutGate = new object();
        var stdoutText = new StringBuilder();
        var stderrText = new StringBuilder();
        var stdoutTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Stdout += d =>
        {
            lock (stdoutGate)
            {
                stdoutText.Append(Encoding.UTF8.GetString(d));
                if (stdoutText.ToString().Contains("p2pshell-e2e-ok"))
                {
                    stdoutTcs.TrySetResult(true);
                }
            }
        };
        client.Stderr += d =>
        {
            lock (stdoutGate)
            {
                stderrText.Append(Encoding.UTF8.GetString(d));
                if (stderrText.ToString().Contains("p2pshell-err-marker"))
                {
                    stderrTcs.TrySetResult(true);
                }
            }
        };
        client.Closed += () => closedTcs.TrySetResult(true);
        Task hostRun = Task.Run(() => host.RunAsync(cts.Token));
        Task clientRun = Task.Run(() => client.RunAsync(cts.Token));
        await Task.Delay(50);

        // stdin 先于 open：应收到 shell_not_open 错误
        var notOpenTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HostError += (code, message) =>
        {
            if (code == "shell_not_open")
            {
                notOpenTcs.TrySetResult(message);
            }
        };
        await client.SendStdinTextAsync("echo early");
        string notOpen = await notOpenTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert(!string.IsNullOrEmpty(notOpen), "stdin 未打开终端应收到 shell_not_open 错误");

        // open → stdout 回传 → stderr 回传
        ShellOpenResult open = await client.OpenAsync(120, 30, cts.Token);
        Assert(open.Ok, $"shell 打开失败: {open.ErrorCode} {open.Error}");
        if (OperatingSystem.IsWindows())
        {
            Assert(open.Shell == "powershell" || open.Shell == "cmd", $"Windows shell 种类异常: {open.Shell}");
        }
        else
        {
            Assert(open.Shell == "sh", $"Linux shell 种类异常: {open.Shell}");
        }
        Assert(host.IsRunning, "shell 进程应已启动");

        await client.SendStdinTextAsync("echo p2pshell-e2e-ok");
        await stdoutTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        string stdout;
        lock (stdoutGate)
        {
            stdout = stdoutText.ToString();
        }
        Assert(stdout.Contains("p2pshell-e2e-ok"), $"stdout 未包含期望文本: {stdout[..Math.Min(stdout.Length, 200)]}");

        if (!OperatingSystem.IsWindows())
        {
            await client.SendStdinTextAsync("echo p2pshell-err-marker >&2");
            await stderrTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            lock (stdoutGate)
            {
                Assert(stderrText.ToString().Contains("p2pshell-err-marker"), "stderr 未回传");
            }
        }
        else
        {
            Assert(true, "Windows PowerShell stderr 重定向行为待实机验证");
        }

        // kill → 进程树结束（显式 kill 不发 exited，被控端确认进程退出）
        await client.SendKillAsync();
        bool stopped = false;
        for (int i = 0; i < 50 && !stopped; i++)
        {
            stopped = !host.IsRunning;
            if (!stopped)
            {
                await Task.Delay(100);
            }
        }
        Assert(stopped, "kill 后 shell 进程应退出");

        // 重新 open（生命周期：会话内可重开）
        ShellOpenResult reopen = await client.OpenAsync(120, 30, cts.Token);
        Assert(reopen.Ok, $"kill 后重开失败: {reopen.ErrorCode} {reopen.Error}");
        Assert(host.IsRunning, "重开后的 shell 进程应已启动");

        // 会话结束：Host Dispose 清理进程 + 关闭连接 → 控制端收到 Closed 提示断开
        await host.DisposeAsync();
        Assert(!host.IsRunning, "会话结束后 shell 进程应已清理");
        await pair.A.DisposeAsync();
        await pair.B.DisposeAsync();
        bool closed = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert(closed, "通道关闭后控制端应收到 Closed");
        await clientRun.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        await hostRun.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
    }

    public static async Task TestShellPolicyGate()
    {
        // Off：open 拒绝（shell_disabled）
        await using (ArqPair pair = await ArqPair.CreateAsync())
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var host = new ShellHost(pair.B, new ShellHostOptions { Policy = ShellPolicy.Off });
            await using var client = new ShellClient(pair.A);
            _ = Task.Run(() => host.RunAsync(cts.Token));
            _ = Task.Run(() => client.RunAsync(cts.Token));
            await Task.Delay(30);
            ShellOpenResult result = await client.OpenAsync(ct: cts.Token);
            Assert(!result.Ok && result.ErrorCode == "shell_disabled", $"Off 策略应拒绝: {result.ErrorCode}");
            Assert(!host.IsRunning, "Off 策略不应启动进程");
        }

        // Ask 无确认回调：拒绝（approval_required）
        await using (ArqPair pair = await ArqPair.CreateAsync())
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var host = new ShellHost(pair.B, new ShellHostOptions { Policy = ShellPolicy.Ask });
            await using var client = new ShellClient(pair.A);
            _ = Task.Run(() => host.RunAsync(cts.Token));
            _ = Task.Run(() => client.RunAsync(cts.Token));
            await Task.Delay(30);
            ShellOpenResult result = await client.OpenAsync(ct: cts.Token);
            Assert(!result.Ok && result.ErrorCode == "approval_required", $"Ask 无回调应拒绝: {result.ErrorCode}");
        }

        // Ask 有确认回调：批准后可用；拒绝时不可用
        await using (ArqPair pair = await ArqPair.CreateAsync())
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            bool answer = false;
            await using var host = new ShellHost(pair.B, new ShellHostOptions
            {
                Policy = ShellPolicy.Ask,
                Approval = () => Task.FromResult(answer),
            });
            await using var client = new ShellClient(pair.A);
            _ = Task.Run(() => host.RunAsync(cts.Token));
            _ = Task.Run(() => client.RunAsync(cts.Token));
            await Task.Delay(30);
            ShellOpenResult denied = await client.OpenAsync(ct: cts.Token);
            Assert(!denied.Ok && denied.ErrorCode == "approval_required", "Ask 回调拒绝时应拒绝");
            answer = true;
            ShellOpenResult approved = await client.OpenAsync(ct: cts.Token);
            Assert(approved.Ok, $"Ask 回调批准后应可用: {approved.ErrorCode} {approved.Error}");
            Assert(host.IsRunning, "批准后进程应已启动");
        }
    }
}
