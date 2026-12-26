using System.Buffers.Binary;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using P2PRemote.Transport;

namespace P2PRemote.Crypto;

/// <summary>
/// PPE1 帧头：magic "PPE1"(4) | ver(1) | type(1) | flags(1) | len(2 BE) = 9 字节。
/// type: 1=ClientHello, 2=ServerHello, 3=ClientAuth, 4=Data。
/// Data 帧负载：counter(8 BE) || ciphertext || tag(16)。
/// 说明（契约歧义澄清）：架构文档 §6.5 定义了 nonce 含 counter 与滑动重放窗口，但未明确 counter 在帧内的位置；
/// 本实现把 counter 明文放在 Data 负载最前 8 字节（AAD 仍为 9 字节帧头，nonce 绑定 counter），
/// 从而支持 UDP 乱序与 128 位滑动重放窗口；见 AGENT_OPERATION_PROTOCOL_NOTES（提交说明与 README）。
/// </summary>
public static class Ppe1Frame
{
    public const int HeaderSize = 9;
    public const int DataCounterSize = 8;
    public const int TagSize = 16;
    public const byte Version = 1;
    public const byte TypeClientHello = 1;
    public const byte TypeServerHello = 2;
    public const byte TypeClientAuth = 3;
    public const byte TypeData = 4;
    public const int MaxPayloadSize = ushort.MaxValue;

    public static byte[] BuildFrame(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadSize)
        {
            throw new ArgumentException("PPE1 帧负载超过 65535 字节", nameof(payload));
        }
        byte[] frame = new byte[HeaderSize + payload.Length];
        frame[0] = (byte)'P';
        frame[1] = (byte)'P';
        frame[2] = (byte)'E';
        frame[3] = (byte)'1';
        frame[4] = Version;
        frame[5] = type;
        frame[6] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7, 2), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    public static bool TryParse(ReadOnlySpan<byte> datagram, out byte type, out byte[] payload)
    {
        type = 0;
        payload = Array.Empty<byte>();
        if (datagram.Length < HeaderSize)
        {
            return false;
        }
        if (datagram[0] != (byte)'P' || datagram[1] != (byte)'P' || datagram[2] != (byte)'E' || datagram[3] != (byte)'1')
        {
            return false;
        }
        if (datagram[4] != Version || datagram[6] != 0)
        {
            return false;
        }
        int len = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(7, 2));
        if (datagram.Length != HeaderSize + len)
        {
            return false;
        }
        type = datagram[5];
        payload = datagram.Slice(HeaderSize, len).ToArray();
        return true;
    }
}

public sealed class Ppe1Parameters
{
    public required string Session { get; init; }
    public required string LocalDeviceId { get; init; }
    public required string PeerDeviceId { get; init; }
    public required DeviceIdentity Identity { get; init; }

    /// <summary>Punch 签名的对端身份公钥（base64url）；握手时对端必须与此一致。</summary>
    public required string ExpectedPeerIdentityBase64Url { get; init; }

    public bool IsInitiator { get; init; }
    public int TimeoutMs { get; init; } = 5000;
}

/// <summary>握手完成后的会话密钥材料（仅存在于内存，连接关闭即弃用）。</summary>
public sealed class Ppe1Session : IDisposable
{
    public Ppe1Session(bool isInitiator, byte[] c2sKey, byte[] s2cKey, byte[] transcriptHash, string peerIdentityBase64Url)
    {
        IsInitiator = isInitiator;
        C2SKey = c2sKey;
        S2CKey = s2cKey;
        TranscriptHash = transcriptHash;
        PeerIdentityBase64Url = peerIdentityBase64Url;
        PeerIdentityFingerprint = DeviceIdentity.FingerprintOf(peerIdentityBase64Url);
    }

    public bool IsInitiator { get; }
    internal byte[] C2SKey { get; }
    internal byte[] S2CKey { get; }
    public byte[] TranscriptHash { get; }
    public string PeerIdentityBase64Url { get; }
    public string PeerIdentityFingerprint { get; }

    internal byte[] SendKey => IsInitiator ? C2SKey : S2CKey;
    internal byte[] ReceiveKey => IsInitiator ? S2CKey : C2SKey;

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        CryptographicOperations.ZeroMemory(C2SKey);
        CryptographicOperations.ZeroMemory(S2CKey);
    }
    internal byte SendDirection => IsInitiator ? (byte)0 : (byte)1;
    internal byte ReceiveDirection => IsInitiator ? (byte)1 : (byte)0;
}

public static class Ppe1Handshake
{
    public const string SuiteAes256Gcm = "AES-256-GCM";
    private const int RetransmitIntervalMs = 200;
    private const int NonceSize = 16;

    private sealed class ClientHelloMessage
    {
        [JsonPropertyName("sessionTag")] public string SessionTag { get; set; } = string.Empty;
        [JsonPropertyName("initiatorId")] public string InitiatorId { get; set; } = string.Empty;
        [JsonPropertyName("ephX25519_pub")] public string EphPub { get; set; } = string.Empty;
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
        [JsonPropertyName("suites")] public string[] Suites { get; set; } = [SuiteAes256Gcm];
    }

    private sealed class ServerHelloMessage
    {
        [JsonPropertyName("responderId")] public string ResponderId { get; set; } = string.Empty;
        [JsonPropertyName("ephX25519_pub")] public string EphPub { get; set; } = string.Empty;
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
        [JsonPropertyName("identityPub")] public string IdentityPub { get; set; } = string.Empty;
        [JsonPropertyName("sig")] public string Sig { get; set; } = string.Empty;
        [JsonPropertyName("suite")] public string Suite { get; set; } = SuiteAes256Gcm;
    }

    private sealed class ClientAuthMessage
    {
        [JsonPropertyName("identityPub")] public string IdentityPub { get; set; } = string.Empty;
        [JsonPropertyName("sig")] public string Sig { get; set; } = string.Empty;
    }

    /// <summary>计算 transcript 字符串（§6.4）：PPE1|v1|session|initiatorId|responderId|initiatorIdentity|responderIdentity|ephC|ephS|nonceC|nonceS。</summary>
    public static string BuildTranscript(
        string session,
        string initiatorId,
        string responderId,
        string initiatorIdentity,
        string responderIdentity,
        string ephC,
        string ephS,
        string nonceC,
        string nonceS)
        => $"PPE1|v1|{session}|{initiatorId}|{responderId}|{initiatorIdentity}|{responderIdentity}|{ephC}|{ephS}|{nonceC}|{nonceS}";

    private static byte[] TranscriptHash(string transcript) => SHA256.HashData(Encoding.UTF8.GetBytes(transcript));

    private static (byte[] C2S, byte[] S2C) DeriveKeys(string session, byte[] sharedSecret, byte[] transcriptHash)
    {
        byte[] salt = SHA256.HashData(Encoding.UTF8.GetBytes(session));
        byte[] infoPrefix = Encoding.UTF8.GetBytes("PPE1|v1|");
        byte[] info = new byte[infoPrefix.Length + transcriptHash.Length];
        infoPrefix.CopyTo(info, 0);
        transcriptHash.CopyTo(info, infoPrefix.Length);
        byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 64, salt, info);
        return (okm[..32], okm[32..64]);
    }

    public static async Task<Ppe1Session> RunInitiatorAsync(IDatagramLink link, Ppe1Parameters p, CancellationToken ct = default)
    {
        if (!p.IsInitiator)
        {
            throw new ArgumentException("RunInitiatorAsync 需要 IsInitiator=true", nameof(p));
        }
        ValidateExpectedPeerIdentity(p.ExpectedPeerIdentityBase64Url);
        var (ephPriv, ephPub) = X25519.GenerateKeyPair();
        byte[] nonceC = RandomNumberGenerator.GetBytes(NonceSize);
        string ephCPub = Base64Url.Encode(ephPub);
        string nonceCB64 = Base64Url.Encode(nonceC);

        var hello = new ClientHelloMessage
        {
            SessionTag = p.Session,
            InitiatorId = p.LocalDeviceId,
            EphPub = ephCPub,
            Nonce = nonceCB64,
            Suites = [SuiteAes256Gcm],
        };
        byte[] helloFrame = Ppe1Frame.BuildFrame(Ppe1Frame.TypeClientHello, JsonSerializer.SerializeToUtf8Bytes(hello));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(p.TimeoutMs);
        try
        {
            ServerHelloMessage? serverHello = null;
            while (!timeoutCts.IsCancellationRequested)
            {
                await link.SendAsync(helloFrame, timeoutCts.Token).ConfigureAwait(false);
                byte[]? frame = await TryReadFrameAsync(link, RetransmitIntervalMs, timeoutCts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    continue;
                }
                if (!Ppe1Frame.TryParse(frame, out byte type, out byte[] payload) || type != Ppe1Frame.TypeServerHello)
                {
                    continue;
                }
                ServerHelloMessage? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize<ServerHelloMessage>(payload);
                }
                catch (JsonException ex)
                {
                    throw new PeerAuthenticationException("PPE1 ServerHello 格式无效", ex);
                }
                if (parsed is null)
                {
                    continue;
                }
                serverHello = parsed;
                break;
            }
            if (serverHello is null)
            {
                throw new PeerAuthenticationException("PPE1 握手超时：未收到 ServerHello");
            }

            if (!string.Equals(serverHello.ResponderId, p.PeerDeviceId, StringComparison.Ordinal))
            {
                throw new PeerAuthenticationException("PPE1 ServerHello responderId 与 Punch 下发的对端设备不一致");
            }
            if (!string.Equals(serverHello.Suite, SuiteAes256Gcm, StringComparison.Ordinal))
            {
                throw new PeerAuthenticationException("PPE1 不支持的加密套件");
            }
            if (!Base64Url.TryDecode(serverHello.EphPub, out byte[] ephS) || ephS.Length != X25519.KeySize ||
                !Base64Url.TryDecode(serverHello.Nonce, out byte[] nonceS) || nonceS.Length == 0)
            {
                throw new PeerAuthenticationException("PPE1 ServerHello 临时密钥/nonce 无效");
            }
            if (!string.Equals(serverHello.IdentityPub, p.ExpectedPeerIdentityBase64Url, StringComparison.Ordinal))
            {
                throw new PeerAuthenticationException("PPE1 对端身份公钥与 Punch 签名身份不一致");
            }

            string transcript = BuildTranscript(
                p.Session,
                p.LocalDeviceId,
                p.PeerDeviceId,
                p.Identity.PublicKeyBase64Url,
                p.ExpectedPeerIdentityBase64Url,
                ephCPub,
                serverHello.EphPub,
                nonceCB64,
                serverHello.Nonce);
            byte[] transcriptHash = TranscriptHash(transcript);
            if (!DeviceIdentity.VerifyBase64Url(serverHello.IdentityPub, transcriptHash, serverHello.Sig))
            {
                throw new PeerAuthenticationException("PPE1 ServerHello 签名校验失败");
            }

            byte[] shared = X25519.SharedSecret(ephPriv, ephS);
            if (shared.All(b => b == 0))
            {
                throw new PeerAuthenticationException("PPE1 X25519 共享密钥为全零（低阶点攻击），已拒绝");
            }
            var (c2s, s2c) = DeriveKeys(p.Session, shared, transcriptHash);
            CryptographicOperations.ZeroMemory(ephPriv);
            CryptographicOperations.ZeroMemory(shared);

            var clientAuth = new ClientAuthMessage
            {
                IdentityPub = p.Identity.PublicKeyBase64Url,
                Sig = p.Identity.SignBase64Url(transcriptHash),
            };
            byte[] authFrame = Ppe1Frame.BuildFrame(Ppe1Frame.TypeClientAuth, JsonSerializer.SerializeToUtf8Bytes(clientAuth));
            // ClientAuth 无单独确认帧：先连发 3 次，再在后台每 200ms 重发最多 8 次（约 1.6s），降低弱网丢包导致 responder 未收到概率。
            for (int i = 0; i < 3; i++)
            {
                await link.SendAsync(authFrame, ct).ConfigureAwait(false);
            }
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 8; i++)
                {
                    try
                    {
                        await Task.Delay(200).ConfigureAwait(false);
                        await link.SendAsync(authFrame, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }
                }
            });
            return new Ppe1Session(true, c2s, s2c, transcriptHash, p.ExpectedPeerIdentityBase64Url);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PeerAuthenticationException("PPE1 握手超时");
        }
    }

    public static async Task<Ppe1Session> RunResponderAsync(IDatagramLink link, Ppe1Parameters p, CancellationToken ct = default)
    {
        if (p.IsInitiator)
        {
            throw new ArgumentException("RunResponderAsync 需要 IsInitiator=false", nameof(p));
        }
        ValidateExpectedPeerIdentity(p.ExpectedPeerIdentityBase64Url);
        var (ephPriv, ephPub) = X25519.GenerateKeyPair();
        byte[] nonceS = RandomNumberGenerator.GetBytes(NonceSize);
        string ephSPub = Base64Url.Encode(ephPub);
        string nonceSB64 = Base64Url.Encode(nonceS);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(p.TimeoutMs);
        try
        {
            string? ephC = null;
            string? nonceC = null;
            byte[]? serverHelloFrame = null;
            byte[]? transcriptHash = null;
            byte[]? c2s = null;
            byte[]? s2c = null;

            while (!timeoutCts.IsCancellationRequested)
            {
                byte[]? frame = await TryReadFrameAsync(link, 250, timeoutCts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    continue;
                }
                if (!Ppe1Frame.TryParse(frame, out byte type, out byte[] payload))
                {
                    continue;
                }
                if (type == Ppe1Frame.TypeClientHello)
                {
                    ClientHelloMessage? hello;
                    try
                    {
                        hello = JsonSerializer.Deserialize<ClientHelloMessage>(payload);
                    }
                    catch (JsonException ex)
                    {
                        throw new PeerAuthenticationException("PPE1 ClientHello 格式无效", ex);
                    }
                    if (hello is null)
                    {
                        continue;
                    }
                    if (!string.Equals(hello.SessionTag, p.Session, StringComparison.Ordinal))
                    {
                        throw new PeerAuthenticationException("PPE1 ClientHello session 不匹配");
                    }
                    if (!string.Equals(hello.InitiatorId, p.PeerDeviceId, StringComparison.Ordinal))
                    {
                        throw new PeerAuthenticationException("PPE1 ClientHello initiatorId 与 Punch 下发对端不一致");
                    }
                    if (!Base64Url.TryDecode(hello.EphPub, out byte[] ephCBytes) || ephCBytes.Length != X25519.KeySize ||
                        !Base64Url.TryDecode(hello.Nonce, out byte[] nonceCBytes) || nonceCBytes.Length == 0)
                    {
                        throw new PeerAuthenticationException("PPE1 ClientHello 临时密钥/nonce 无效");
                    }
                    if (hello.Suites is null || !hello.Suites.Contains(SuiteAes256Gcm, StringComparer.Ordinal))
                    {
                        throw new PeerAuthenticationException("PPE1 对端不支持 AES-256-GCM");
                    }
                    if (serverHelloFrame is not null &&
                        (!string.Equals(ephC, hello.EphPub, StringComparison.Ordinal) ||
                         !string.Equals(nonceC, hello.Nonce, StringComparison.Ordinal)))
                    {
                        // 已协商首帧后拒绝更换 eph/nonce（防 DoS/重置 transcript），仅幂等重发缓存 ServerHello
                        await link.SendAsync(serverHelloFrame, timeoutCts.Token).ConfigureAwait(false);
                        continue;
                    }
                    if (serverHelloFrame is null)
                    {
                        ephC = hello.EphPub;
                        nonceC = hello.Nonce;
                        string transcript = BuildTranscript(
                            p.Session,
                            p.PeerDeviceId,
                            p.LocalDeviceId,
                            p.ExpectedPeerIdentityBase64Url,
                            p.Identity.PublicKeyBase64Url,
                            ephC,
                            ephSPub,
                            nonceC,
                            nonceSB64);
                        transcriptHash = TranscriptHash(transcript);
                        var serverHello = new ServerHelloMessage
                        {
                            ResponderId = p.LocalDeviceId,
                            EphPub = ephSPub,
                            Nonce = nonceSB64,
                            IdentityPub = p.Identity.PublicKeyBase64Url,
                            Sig = p.Identity.SignBase64Url(transcriptHash),
                            Suite = SuiteAes256Gcm,
                        };
                        serverHelloFrame = Ppe1Frame.BuildFrame(Ppe1Frame.TypeServerHello, JsonSerializer.SerializeToUtf8Bytes(serverHello));
                        byte[] shared = X25519.SharedSecret(ephPriv, ephCBytes);
                        if (shared.All(b => b == 0))
                        {
                            throw new PeerAuthenticationException("PPE1 X25519 共享密钥为全零（低阶点攻击），已拒绝");
                        }
                        (c2s, s2c) = DeriveKeys(p.Session, shared, transcriptHash);
                        CryptographicOperations.ZeroMemory(shared);
                    }
                    // 对同 session 重复 ClientHello 幂等重发 ServerHello。
                    await link.SendAsync(serverHelloFrame, timeoutCts.Token).ConfigureAwait(false);
                    continue;
                }
                if (type == Ppe1Frame.TypeClientAuth)
                {
                    if (transcriptHash is null)
                    {
                        continue;
                    }
                    ClientAuthMessage? auth;
                    try
                    {
                        auth = JsonSerializer.Deserialize<ClientAuthMessage>(payload);
                    }
                    catch (JsonException ex)
                    {
                        throw new PeerAuthenticationException("PPE1 ClientAuth 格式无效", ex);
                    }
                    if (auth is null)
                    {
                        continue;
                    }
                    if (!string.Equals(auth.IdentityPub, p.ExpectedPeerIdentityBase64Url, StringComparison.Ordinal))
                    {
                        throw new PeerAuthenticationException("PPE1 ClientAuth 身份公钥与 Punch 签名身份不一致");
                    }
                    if (!DeviceIdentity.VerifyBase64Url(auth.IdentityPub, transcriptHash, auth.Sig))
                    {
                        throw new PeerAuthenticationException("PPE1 ClientAuth 签名校验失败");
                    }
                    CryptographicOperations.ZeroMemory(ephPriv);
                    return new Ppe1Session(false, c2s!, s2c!, transcriptHash, p.ExpectedPeerIdentityBase64Url);
                }
            }
            throw new PeerAuthenticationException("PPE1 握手超时：未收到有效 ClientAuth");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PeerAuthenticationException("PPE1 握手超时");
        }
    }

    private static void ValidateExpectedPeerIdentity(string expected)
    {
        if (!Base64Url.TryDecode(expected, out byte[] pub) || pub.Length != Ed25519.PublicKeySize)
        {
            throw new PeerAuthenticationException("Punch 下发的对端身份公钥无效");
        }
    }

    private static async Task<byte[]?> TryReadFrameAsync(IDatagramLink link, int timeoutMs, CancellationToken ct)
    {
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(timeoutMs);
        try
        {
            var dg = await link.Incoming.ReadAsync(pollCts.Token).ConfigureAwait(false);
            return dg.Data.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ChannelClosedException)
        {
            throw new PeerAuthenticationException("链路已关闭，PPE1 握手中止");
        }
    }
}

/// <summary>128 位滑动重放窗口（计数器单调递增，允许窗口内乱序）。</summary>
public sealed class ReplayWindow
{
    private readonly object _gate = new();
    private bool _hasValue;
    private ulong _max;
    private UInt128 _bitmap;

    public bool IsAcceptable(ulong counter)
    {
        lock (_gate)
        {
            if (!_hasValue || counter > _max)
            {
                return true;
            }
            ulong diff = _max - counter;
            if (diff >= 128)
            {
                return false;
            }
            UInt128 bit = UInt128.One << (int)diff;
            return (_bitmap & bit) == 0;
        }
    }

    public void Mark(ulong counter)
    {
        lock (_gate)
        {
            if (!_hasValue)
            {
                _hasValue = true;
                _max = counter;
                _bitmap = UInt128.One;
                return;
            }
            if (counter > _max)
            {
                ulong shift = counter - _max;
                _bitmap = shift >= 128 ? UInt128.Zero : (_bitmap << (int)shift);
                _bitmap |= UInt128.One;
                _max = counter;
            }
            else
            {
                ulong diff = _max - counter;
                if (diff < 128)
                {
                    _bitmap |= UInt128.One << (int)diff;
                }
            }
        }
    }
}

/// <summary>
/// 加密数据报链路（PPE1 AEAD）：包装直连或中继链路，在 ARQ 之下提供机密性/完整性/重放保护。
/// 装饰顺序：直连 UdpDatagramLink → EncryptedDatagramLink → ArqConnection；
///          中继 UdpDatagramLink → RelayDatagramLink → EncryptedDatagramLink → ArqConnection。
/// </summary>
public sealed class EncryptedDatagramLink : IDatagramLink
{
    private const int MaxDecryptFailures = 8;
    private const int MaxReplayDrops = 4096;

    private readonly IDatagramLink _inner;
    private readonly Ppe1Session _session;
    private readonly bool _ownsInner;
    private readonly AesGcm _sendCipher;
    private readonly AesGcm _receiveCipher;
    private readonly Channel<ReceivedDatagram> _incoming = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private readonly ReplayWindow _replay = new();
    private long _sendCounter;
    private int _decryptFailures;
    private int _consecutiveFailures;
    private int _replayDrops;
    private int _disposed;

    public bool Faulted { get; private set; }

    public EncryptedDatagramLink(IDatagramLink inner, Ppe1Session session, bool ownsInner = true)
    {
        _inner = inner;
        _session = session;
        _ownsInner = ownsInner;
        _sendCipher = new AesGcm(session.SendKey, 16);
        _receiveCipher = new AesGcm(session.ReceiveKey, 16);
        _pumpTask = Task.Run(PumpAsync);
    }

    public long DecryptFailures => Volatile.Read(ref _decryptFailures);

    public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

    public EndPoint? RemoteEndPoint
    {
        get => _inner.RemoteEndPoint;
        set => _inner.RemoteEndPoint = value;
    }

    public ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

    public Ppe1Session Session => _session;

    public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        ulong counter = (ulong)Interlocked.Increment(ref _sendCounter) - 1;
        byte[] frame = EncryptData(datagram.Span, counter);
        return _inner.SendAsync(frame, ct);
    }

    private byte[] EncryptData(ReadOnlySpan<byte> plaintext, ulong counter)
    {
        int payloadLen = Ppe1Frame.DataCounterSize + plaintext.Length + Ppe1Frame.TagSize;
        if (payloadLen > Ppe1Frame.MaxPayloadSize)
        {
            throw new ArgumentException("加密帧超过 PPE1 最大负载");
        }
        byte[] header = new byte[Ppe1Frame.HeaderSize];
        header[0] = (byte)'P';
        header[1] = (byte)'P';
        header[2] = (byte)'E';
        header[3] = (byte)'1';
        header[4] = Ppe1Frame.Version;
        header[5] = Ppe1Frame.TypeData;
        header[6] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(7, 2), (ushort)payloadLen);

        byte[] frame = new byte[Ppe1Frame.HeaderSize + payloadLen];
        header.CopyTo(frame, 0);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(Ppe1Frame.HeaderSize, 8), counter);
        Span<byte> ciphertext = frame.AsSpan(Ppe1Frame.HeaderSize + 8, plaintext.Length);
        Span<byte> tag = frame.AsSpan(Ppe1Frame.HeaderSize + 8 + plaintext.Length, 16);
        byte[] nonce = BuildNonce(_session.SendDirection, counter);
        _sendCipher.Encrypt(nonce, plaintext, ciphertext, tag, header);
        return frame;
    }

    private static byte[] BuildNonce(byte direction, ulong counter)
    {
        byte[] nonce = new byte[12];
        nonce[0] = direction;
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(1, 8), counter);
        return nonce;
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var dg in _inner.Incoming.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                var data = dg.Data.Span;
                if (!Ppe1Frame.TryParse(data, out byte type, out byte[] payload) || type != Ppe1Frame.TypeData)
                {
                    continue;
                }
                if (payload.Length < Ppe1Frame.DataCounterSize + Ppe1Frame.TagSize)
                {
                    if (RecordDecryptFailure())
                    {
                        break;
                    }
                    continue;
                }
                ulong counter = BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(0, 8));
                if (!_replay.IsAcceptable(counter))
                {
                    // 重放/过旧：丢弃并计数（防止无限重放刷 CPU，达到上限断开）
                    Interlocked.Increment(ref _replayDrops);
                    if (Volatile.Read(ref _replayDrops) >= MaxReplayDrops)
                    {
                        Faulted = true;
                        break;
                    }
                    continue;
                }
                int cipherLen = payload.Length - Ppe1Frame.DataCounterSize - Ppe1Frame.TagSize;
                byte[] plaintext = new byte[cipherLen];
                byte[] header = data[..Ppe1Frame.HeaderSize].ToArray();
                byte[] nonce = BuildNonce(_session.ReceiveDirection, counter);
                bool ok;
                try
                {
                    _receiveCipher.Decrypt(
                        nonce,
                        payload.AsSpan(8, cipherLen),
                        payload.AsSpan(8 + cipherLen, 16),
                        plaintext,
                        header);
                    ok = true;
                }
                catch (CryptographicException)
                {
                    ok = false;
                }
                if (!ok)
                {
                    if (RecordDecryptFailure())
                    {
                        break;
                    }
                    continue;
                }
                Volatile.Write(ref _consecutiveFailures, 0);
                Interlocked.Exchange(ref _replayDrops, 0);
                _replay.Mark(counter);
                _incoming.Writer.TryWrite(new ReceivedDatagram(plaintext, dg.Source));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _incoming.Writer.TryComplete();
        }
    }

    private bool RecordDecryptFailure()
    {
        Interlocked.Increment(ref _decryptFailures);
        int consecutive = Interlocked.Increment(ref _consecutiveFailures);
        if (consecutive >= MaxDecryptFailures)
        {
            Faulted = true;
            return true;
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        try
        {
            await _pumpTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        if (_ownsInner)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        _incoming.Writer.TryComplete();
        _sendCipher.Dispose();
        _receiveCipher.Dispose();
        _session.Dispose();
        _cts.Dispose();
    }
}
