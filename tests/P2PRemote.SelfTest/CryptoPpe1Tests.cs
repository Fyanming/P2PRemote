using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using P2PRemote.Crypto;
using P2PRemote.Transport;

namespace P2PRemote.SelfTest;

/// <summary>阶段 0/1/2 自测：信道表冻结、Ed25519/X25519 已知向量、设备身份存取、PPE1 握手与加密链路。</summary>
internal static class CryptoPpe1Tests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static Task TestFrozenChannels()
    {
        Assert(MuxChannelIds.Control == 0, "Control 必须为 0");
        Assert(MuxChannelIds.Video == 1, "Video 必须为 1");
        Assert(MuxChannelIds.Input == 2, "Input 必须为 2");
        Assert(MuxChannelIds.Clipboard == 3, "Clipboard 必须为 3（冻结 D12）");
        Assert(MuxChannelIds.Terminal == 4 && MuxChannelIds.AgentExec == 4, "Terminal/AgentExec 必须为 4（冻结 D4/D12）");
        Assert(MuxChannelIds.FileTransfer == 5, "FileTransfer 必须为 5（冻结，原 4→5）");
        Assert(MuxChannelIds.Audio == 6, "Audio 必须为 6");
        Assert(MuxChannelIds.PortMapping == 7, "PortMapping 必须为 7");
        return Task.CompletedTask;
    }

    public static Task TestEd25519Vectors()
    {
        // RFC 8032 测试向量 1（空消息）
        byte[] seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        byte[] expectedPub = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        byte[] pub = Ed25519.GetPublicKey(seed);
        Assert(pub.SequenceEqual(expectedPub), "Ed25519 公钥向量不匹配");
        byte[] sig = Ed25519.Sign(seed, ReadOnlySpan<byte>.Empty);
        byte[] expectedSig = Convert.FromHexString(
            "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
        Assert(sig.SequenceEqual(expectedSig), "Ed25519 签名向量不匹配");
        Assert(Ed25519.Verify(pub, ReadOnlySpan<byte>.Empty, sig), "Ed25519 验签失败");
        byte[] message = Encoding.UTF8.GetBytes("PPE1 transcript test");
        byte[] sig2 = Ed25519.Sign(seed, message);
        Assert(Ed25519.Verify(pub, message, sig2), "Ed25519 消息验签失败");
        sig2[0] ^= 0x01;
        Assert(!Ed25519.Verify(pub, message, sig2), "Ed25519 应拒绝被篡改签名");

        // X25519 RFC 7748 测试向量
        byte[] scalar = Convert.FromHexString("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4");
        byte[] u = Convert.FromHexString("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c");
        byte[] expected = Convert.FromHexString("c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552");
        Assert(X25519.ScalarMult(scalar, u).SequenceEqual(expected), "X25519 标量乘向量不匹配");
        var (privA, pubA) = X25519.GenerateKeyPair();
        var (privB, pubB) = X25519.GenerateKeyPair();
        Assert(X25519.SharedSecret(privA, pubB).SequenceEqual(X25519.SharedSecret(privB, pubA)), "X25519 共享密钥不一致");
        return Task.CompletedTask;
    }

    public static Task TestDeviceIdentityStore()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2prm-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "keys", "device_identity.key");
            var protector = new DelegateProtector(
                data => data.Select(b => (byte)(b ^ 0x5A)).ToArray(),
                data => data.Select(b => (byte)(b ^ 0x5A)).ToArray(),
                "xor-test");
            DeviceIdentity first = DeviceIdentityStore.LoadOrCreate(path, protector);
            DeviceIdentity second = DeviceIdentityStore.LoadOrCreate(path, protector);
            Assert(first.PublicKeyBase64Url == second.PublicKeyBase64Url, "重启后应复用同一设备身份密钥");
            Assert(first.FingerprintHex.Length == 64, "身份指纹应为 SHA-256 hex");
            Assert(File.Exists(path), "密钥文件应落盘");
            string raw = File.ReadAllText(path);
            Assert(!raw.Contains(Convert.ToBase64String(first.ExportSeed()), StringComparison.Ordinal), "私钥种子不应明文落盘");
            byte[] message = Encoding.UTF8.GetBytes("identity");
            Assert(DeviceIdentity.VerifyBase64Url(first.PublicKeyBase64Url, message, first.SignBase64Url(message)), "设备身份签验失败");
            // 损坏/篡改保护数据应加载失败
            File.WriteAllText(path, raw.Replace("\"ProtectedSeed\":\"", "\"ProtectedSeed\":\"AAAA"));
            bool threw = false;
            try
            {
                DeviceIdentityStore.Load(path, protector);
            }
            catch (Exception)
            {
                threw = true;
            }
            Assert(threw, "损坏的密钥文件应加载失败");
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
        return Task.CompletedTask;
    }

    public static async Task TestPpe1HandshakeAndEncryptedLink()
    {
        DeviceIdentity alice = DeviceIdentity.Create();
        DeviceIdentity bob = DeviceIdentity.Create();
        string session = "a1b2c3d4e5f60718293a4b5c6d7e8f90";

        var (initiatorLink, responderLink) = MemoryLink.CreatePair();
        var initParams = new Ppe1Parameters
        {
            Session = session,
            LocalDeviceId = "111111111",
            PeerDeviceId = "222222222",
            Identity = alice,
            ExpectedPeerIdentityBase64Url = bob.PublicKeyBase64Url,
            IsInitiator = true,
            TimeoutMs = 5000,
        };
        var respParams = new Ppe1Parameters
        {
            Session = session,
            LocalDeviceId = "222222222",
            PeerDeviceId = "111111111",
            Identity = bob,
            ExpectedPeerIdentityBase64Url = alice.PublicKeyBase64Url,
            IsInitiator = false,
            TimeoutMs = 5000,
        };
        Task<Ppe1Session> responderTask = Ppe1Handshake.RunResponderAsync(responderLink, respParams);
        Ppe1Session initiatorSession = await Ppe1Handshake.RunInitiatorAsync(initiatorLink, initParams);
        Ppe1Session responderSession = await responderTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(initiatorSession.PeerIdentityBase64Url == bob.PublicKeyBase64Url, "发起方对端身份应等于 Bob");
        Assert(responderSession.PeerIdentityBase64Url == alice.PublicKeyBase64Url, "接收方对端身份应等于 Alice");
        Assert(initiatorSession.PeerIdentityFingerprint == DeviceIdentity.FingerprintOf(bob.PublicKeyBase64Url), "对端指纹不一致");

        // 加密链路往返 + 抓包无明文
        var (rawC, rawS) = MemoryLink.CreatePair();
        var spy = new SpyLink(rawC);
        var encC = new EncryptedDatagramLink(spy, initiatorSession, ownsInner: false);
        var encS = new EncryptedDatagramLink(rawS, responderSession, ownsInner: false);
        byte[] secret = Encoding.UTF8.GetBytes("PR-secret-payload-should-not-appear-on-wire");
        await encC.SendAsync(secret);
        ReceivedDatagram received = await ReadWithTimeout(encS.Incoming, 2000);
        Assert(received.Data.Span.SequenceEqual(secret), "接收端解密内容不一致");
        Assert(spy.LastDatagram is not null, "应捕获线上数据报");
        byte[] wire = spy.LastDatagram!;
        Assert(wire.AsSpan(0, 4).SequenceEqual("PPE1"u8), "加密帧应以 PPE1 魔数开头");
        Assert(wire.AsSpan().IndexOf(secret) < 0, "线上不应出现明文载荷");
        Assert(Encoding.UTF8.GetString(wire).IndexOf("PR-secret", StringComparison.Ordinal) < 0, "线上不应出现明文文本");

        // 重放拒绝：重复投递同一加密帧只交付一次
        var (dupC, dupS) = MemoryLink.CreatePair();
        var dupSender = new DuplicatingLink(dupC);
        // initiator 发送（经重复投递装饰）→ responder 接收；接收端滑动重放窗口应丢弃重复帧
        var encA = new EncryptedDatagramLink(dupS, initiatorSession, ownsInner: false);
        var encRecv = new EncryptedDatagramLink(dupC, responderSession, ownsInner: false);
        await encA.SendAsync(Encoding.UTF8.GetBytes("once"));
        ReceivedDatagram firstDup = await ReadWithTimeout(encRecv.Incoming, 2000);
        Assert(Encoding.UTF8.GetString(firstDup.Data.Span) == "once", "重放测试首帧内容错误");
        bool secondDelivered = await TryRead(encRecv.Incoming, 400);
        Assert(!secondDelivered, "重复/重放帧不应被再次交付");

        // 篡改拒绝：翻转密文字节后丢弃并计数，后续正常帧仍可解密
        var (tamperC, tamperS) = MemoryLink.CreatePair();
        var tamperSender = new TamperLink(tamperC);
        var encTamperSend = new EncryptedDatagramLink(tamperSender, initiatorSession, ownsInner: false);
        var encTamperRecv = new EncryptedDatagramLink(tamperS, responderSession, ownsInner: false);
        await encTamperSend.SendAsync(Encoding.UTF8.GetBytes("tampered"));
        bool tamperedDelivered = await TryRead(encTamperRecv.Incoming, 400);
        Assert(!tamperedDelivered, "篡改帧不应被交付");
        Assert(encTamperRecv.DecryptFailures >= 1, "应记录解密失败计数");
        await encTamperSend.SendAsync(Encoding.UTF8.GetBytes("valid-after-tamper"));
        ReceivedDatagram valid = await ReadWithTimeout(encTamperRecv.Incoming, 2000);
        Assert(Encoding.UTF8.GetString(valid.Data.Span) == "valid-after-tamper", "篡改后的正常帧应可解密");

        // 冒充对端（期望身份与实际不符）→ PEER_AUTH_FAILED
        DeviceIdentity attacker = DeviceIdentity.Create();
        var (impC, impS) = MemoryLink.CreatePair();
        Ppe1Parameters badInit = new()
        {
            Session = session,
            LocalDeviceId = "111111111",
            PeerDeviceId = "222222222",
            Identity = alice,
            ExpectedPeerIdentityBase64Url = attacker.PublicKeyBase64Url, // 错误期望
            IsInitiator = true,
            TimeoutMs = 600,
        };
        Ppe1Parameters impResp = new()
        {
            Session = session,
            LocalDeviceId = "222222222",
            PeerDeviceId = "111111111",
            Identity = bob,
            ExpectedPeerIdentityBase64Url = attacker.PublicKeyBase64Url, // 冒充者视角
            IsInitiator = false,
            TimeoutMs = 600,
        };
        Task<Ppe1Session> impRespTask = Ppe1Handshake.RunResponderAsync(impS, impResp);
        bool rejected = false;
        try
        {
            await Ppe1Handshake.RunInitiatorAsync(impC, badInit);
        }
        catch (PeerAuthenticationException)
        {
            rejected = true;
        }
        try
        {
            await impRespTask;
        }
        catch
        {
        }
        Assert(rejected, "对端身份不匹配应抛 PeerAuthenticationException");

        await encC.DisposeAsync();
        await encS.DisposeAsync();
        await encTamperSend.DisposeAsync();
        await encTamperRecv.DisposeAsync();
        await encA.DisposeAsync();
        await encRecv.DisposeAsync();
        await initiatorLink.DisposeAsync();
        await responderLink.DisposeAsync();
    }

    private static async Task<ReceivedDatagram> ReadWithTimeout(ChannelReader<ReceivedDatagram> reader, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await reader.ReadAsync(cts.Token).ConfigureAwait(false);
    }

    private static async Task<bool> TryRead(ChannelReader<ReceivedDatagram> reader, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await reader.ReadAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class MemoryLink : IDatagramLink
    {
        private readonly Channel<ReceivedDatagram> _incoming = Channel.CreateUnbounded<ReceivedDatagram>();
        private readonly CancellationTokenSource _cts = new();
        private MemoryLink? _peer;

        public static (MemoryLink A, MemoryLink B) CreatePair()
        {
            var a = new MemoryLink();
            var b = new MemoryLink();
            a._peer = b;
            b._peer = a;
            return (a, b);
        }

        public EndPoint? LocalEndPoint => new IPEndPoint(IPAddress.Loopback, 0);
        public EndPoint? RemoteEndPoint { get; set; }
        public ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            _peer?._incoming.Writer.TryWrite(new ReceivedDatagram(datagram.ToArray(), RemoteEndPoint));
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SpyLink : IDatagramLink
    {
        private readonly IDatagramLink _inner;
        public SpyLink(IDatagramLink inner) => _inner = inner;
        public byte[]? LastDatagram { get; private set; }
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint { get => _inner.RemoteEndPoint; set => _inner.RemoteEndPoint = value; }
        public ChannelReader<ReceivedDatagram> Incoming => _inner.Incoming;

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            LastDatagram = datagram.ToArray();
            return _inner.SendAsync(datagram, ct);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class DuplicatingLink : IDatagramLink
    {
        private readonly IDatagramLink _inner;
        public DuplicatingLink(IDatagramLink inner) => _inner = inner;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint { get => _inner.RemoteEndPoint; set => _inner.RemoteEndPoint = value; }
        public ChannelReader<ReceivedDatagram> Incoming => _inner.Incoming;

        public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            await _inner.SendAsync(datagram, ct).ConfigureAwait(false);
            await _inner.SendAsync(datagram, ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class TamperLink : IDatagramLink
    {
        private readonly IDatagramLink _inner;
        private bool _tamperedOnce;
        public TamperLink(IDatagramLink inner) => _inner = inner;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint { get => _inner.RemoteEndPoint; set => _inner.RemoteEndPoint = value; }
        public ChannelReader<ReceivedDatagram> Incoming => _inner.Incoming;

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            byte[] copy = datagram.ToArray();
            if (!_tamperedOnce && copy.Length > 16 && copy[5] == Ppe1Frame.TypeData)
            {
                _tamperedOnce = true;
                copy[copy.Length - 1] ^= 0x01;
            }
            return _inner.SendAsync(copy, ct);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
