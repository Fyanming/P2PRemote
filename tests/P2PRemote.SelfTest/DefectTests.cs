using System.Net;
using System.Text;
using P2PRemote.Crypto;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;
using P2PRemote.Transport;

namespace P2PRemote.SelfTest;

/// <summary>缺陷报告回归自测：统一脱敏、确认展示净化、参数转义、PPE1 阈值/flags、UDP 来源过滤、链路所有权释放。</summary>
internal static class DefectTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static Task TestRedactionUnified()
    {
        (string Input, string[] Secrets)[] cases =
        [
            ("curl -H \"Authorization: Bearer eyJabc.def-123\" https://x", ["eyJabc.def-123", "Bearer"]),
            ("curl -H 'Authorization: Basic dXNlcjpwYXNz' https://x", ["dXNlcjpwYXNz"]),
            ("cmdkey /add:host /user:u /pass:SuperSecret1", ["SuperSecret1"]),
            ("tool -Password \"p@ss word\" -Token abc123", ["p@ss word", "abc123"]),
            ("password=foo token: bar", ["foo", "bar"]),
            ("ConvertTo-SecureString 'MySecret' -AsPlainText -Force", ["MySecret"]),
            ("$env:API_TOKEN = \"tok-123\"; echo $env:API_TOKEN", ["tok-123"]),
            ("password SpaceSecret", ["SpaceSecret"]),
            ("mytool -p P@ssw0rd", ["P@ssw0rd"]),
            ("curl -H \"Authorization: Bearer raw-token-xyz\"", ["raw-token-xyz"]),
            ("echo Bearer standalone-token-999", ["standalone-token-999"]),
        ];
        foreach (var (input, secrets) in cases)
        {
            string redacted = SensitiveDataRedactor.Redact(input);
            foreach (string secret in secrets)
            {
                Assert(!redacted.Contains(secret, StringComparison.Ordinal),
                    $"脱敏失败: {input} => {redacted} 仍含 {secret}");
            }
        }
        string harmless = SensitiveDataRedactor.Redact("exec_requested idempotencyKey=abc123");
        Assert(harmless.Contains("idempotencyKey=abc123", StringComparison.Ordinal), $"idempotencyKey 不应被脱敏: {harmless}");
        object? obj = SensitiveDataRedactor.RedactObject(new Dictionary<string, object?>
        {
            ["password"] = "secret",
            ["idempotencyKey"] = "k-1",
            ["nested"] = new Dictionary<string, object?> { ["token"] = "t-1" },
            ["args"] = new[] { "Authorization: Bearer zzz-token" },
        });
        string json = System.Text.Json.JsonSerializer.Serialize(obj);
        Assert(!json.Contains("secret", StringComparison.Ordinal) && !json.Contains("t-1", StringComparison.Ordinal) &&
               !json.Contains("zzz-token", StringComparison.Ordinal) && json.Contains("k-1", StringComparison.Ordinal),
            $"对象脱敏失败: {json}");
        return Task.CompletedTask;
    }

    public static Task TestTerminalSanitizerAndCommandBuilder()
    {
        string sanitized = TerminalSanitizer.SanitizeForDisplay("a\nb\x1b[31mred\tpassword=keep");
        Assert(!sanitized.Contains('\n') && !sanitized.Contains('\x1b') && !sanitized.Contains('\t'),
            $"控制字符未转义: {sanitized}");
        Assert(sanitized.Contains("\\n") && sanitized.Contains("\\x1b") && sanitized.Contains("password=keep"),
            $"确认展示应转义但保留完整命令文本: {sanitized}");

        string ps = CommandTextBuilder.Build("powershell", "Write-Output", ["$env:USERNAME", "it's", "a b"]);
        Assert(ps == "Write-Output '$env:USERNAME' 'it''s' 'a b'", $"PowerShell 参数转义错误: {ps}");
        string cmd = CommandTextBuilder.Build("cmd", "echo", ["a\"b", "100%", "x&y"]);
        Assert(cmd == "echo \"a\"\"b\" \"100%%\" \"x&y\"", $"cmd 参数转义错误: {cmd}");
        return Task.CompletedTask;
    }

    public static async Task TestPpe1FaultThresholdFlagsAndOwnership()
    {
        // flags != 0 帧应被 TryParse 拒绝
        byte[] badFlags = Ppe1Frame.BuildFrame(Ppe1Frame.TypeData, new byte[4]);
        badFlags[6] = 1;
        Assert(!Ppe1Frame.TryParse(badFlags, out _, out _), "PPE1 flags!=0 应解析失败");

        DeviceIdentity a = DeviceIdentity.Create();
        DeviceIdentity b = DeviceIdentity.Create();
        string sessionId = "0123456789abcdef0123456789abcdef";
        var (linkA, linkB) = PairLink.CreatePair();
        var pA = new Ppe1Parameters { Session = sessionId, LocalDeviceId = "111111111", PeerDeviceId = "222222222", Identity = a, ExpectedPeerIdentityBase64Url = b.PublicKeyBase64Url, IsInitiator = true, TimeoutMs = 3000 };
        var pB = new Ppe1Parameters { Session = sessionId, LocalDeviceId = "222222222", PeerDeviceId = "111111111", Identity = b, ExpectedPeerIdentityBase64Url = a.PublicKeyBase64Url, IsInitiator = false, TimeoutMs = 3000 };
        Task<Ppe1Session> responderTask = Ppe1Handshake.RunResponderAsync(linkB, pB);
        Ppe1Session initiator = await Ppe1Handshake.RunInitiatorAsync(linkA, pA);
        Ppe1Session responder = await responderTask.WaitAsync(TimeSpan.FromSeconds(3));

        // 连续 8 次解密失败 → 链路标记 Faulted 并关闭 Incoming；之后合法帧不再交付
        var (badC, badS) = PairLink.CreatePair();
        var alwaysTamper = new FlipDataLink(badC);
        var sender = new EncryptedDatagramLink(alwaysTamper, initiator, ownsInner: false);
        var receiver = new EncryptedDatagramLink(badS, responder, ownsInner: false);
        for (int i = 0; i < 8; i++)
        {
            await sender.SendAsync(Encoding.UTF8.GetBytes("bad-frame-" + i + "-" + new string('x', 40)));
        }
        await Task.Delay(300);
        Assert(receiver.Faulted, "连续解密失败达到阈值应标记 Faulted");
        Assert(receiver.DecryptFailures >= 8, $"解密失败计数不足: {receiver.DecryptFailures}");
        bool receivedAfterFault = false;
        try
        {
            using var cts = new CancellationTokenSource(200);
            await receiver.Incoming.ReadAsync(cts.Token);
            receivedAfterFault = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
        }
        Assert(!receivedAfterFault, "faulted 链路不应继续交付数据");
        await sender.DisposeAsync();
        await receiver.DisposeAsync();

        // ownsInner=true 时 Dispose 必须释放底层链路（DEF-07）
        var inner = new TrackingLink();
        var session = new Ppe1Session(true, new byte[32], new byte[32], new byte[32], b.PublicKeyBase64Url);
        var owned = new EncryptedDatagramLink(inner, session, ownsInner: true);
        await owned.DisposeAsync();
        Assert(inner.Disposed, "EncryptedDatagramLink(ownsInner:true) Dispose 应释放底层链路");
        Assert(inner.DisposeCount == 1, $"底层链路重复释放: {inner.DisposeCount}");

        initiator.Dispose();
        responder.Dispose();
    }

    public static async Task TestUdpSourceFilter()
    {
        var a = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        var b = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        var c = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        try
        {
            var epA = (IPEndPoint)a.LocalEndPoint!;
            var epB = (IPEndPoint)b.LocalEndPoint!;
            a.RemoteEndPoint = epB;
            a.FilterByRemoteEndPoint = true;
            b.RemoteEndPoint = epA;
            c.RemoteEndPoint = epA;
            await c.SendAsync(Encoding.UTF8.GetBytes("spoof"));
            await b.SendAsync(Encoding.UTF8.GetBytes("legit"));
            using var cts = new CancellationTokenSource(2000);
            var received = await a.Incoming.ReadAsync(cts.Token);
            Assert(Encoding.UTF8.GetString(received.Data.Span) == "legit",
                $"UDP 来源过滤失败，收到: {Encoding.UTF8.GetString(received.Data.Span)}");
            bool gotSpoof = false;
            using var cts2 = new CancellationTokenSource(300);
            try
            {
                var second = await a.Incoming.ReadAsync(cts2.Token);
                gotSpoof = Encoding.UTF8.GetString(second.Data.Span) == "spoof";
            }
            catch (OperationCanceledException)
            {
            }
            Assert(!gotSpoof, "来自非期望来源地址的 UDP 数据报应被丢弃");
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
            await c.DisposeAsync();
        }
    }

    private sealed class PairLink : IDatagramLink
    {
        private readonly System.Threading.Channels.Channel<ReceivedDatagram> _incoming = System.Threading.Channels.Channel.CreateUnbounded<ReceivedDatagram>();
        private PairLink? _peer;

        public static (PairLink A, PairLink B) CreatePair()
        {
            var a = new PairLink();
            var b = new PairLink();
            a._peer = b;
            b._peer = a;
            return (a, b);
        }

        public EndPoint? LocalEndPoint => new IPEndPoint(IPAddress.Loopback, 0);
        public EndPoint? RemoteEndPoint { get; set; }
        public System.Threading.Channels.ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            _peer?._incoming.Writer.TryWrite(new ReceivedDatagram(datagram.ToArray(), RemoteEndPoint));
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FlipDataLink : IDatagramLink
    {
        private readonly IDatagramLink _inner;
        public FlipDataLink(IDatagramLink inner) => _inner = inner;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint { get => _inner.RemoteEndPoint; set => _inner.RemoteEndPoint = value; }
        public System.Threading.Channels.ChannelReader<ReceivedDatagram> Incoming => _inner.Incoming;

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            byte[] copy = datagram.ToArray();
            if (copy.Length > Ppe1Frame.HeaderSize + 30 && copy[5] == Ppe1Frame.TypeData)
            {
                copy[copy.Length - 1] ^= 0x01;
            }
            return _inner.SendAsync(copy, ct);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class TrackingLink : IDatagramLink
    {
        private readonly System.Threading.Channels.Channel<ReceivedDatagram> _incoming = System.Threading.Channels.Channel.CreateUnbounded<ReceivedDatagram>();
        public bool Disposed { get; private set; }
        public int DisposeCount { get; private set; }
        public EndPoint? LocalEndPoint => new IPEndPoint(IPAddress.Loopback, 0);
        public EndPoint? RemoteEndPoint { get; set; }
        public System.Threading.Channels.ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;
        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            Disposed = true;
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
