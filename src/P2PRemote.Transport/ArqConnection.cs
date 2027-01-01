using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace P2PRemote.Transport;

public class TransportException : Exception
{
    public TransportException(string message) : base(message) { }
    public TransportException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ConnectionClosedException : TransportException
{
    public ConnectionClosedException(string message = "连接已关闭") : base(message) { }
}

/// <summary>
/// M1 传输内核：基于 UDP 的 ARQ 可靠传输 + 多路复用信道。
///
/// 设计要点：
/// - 每信道独立序号空间（channel + seq），因此信道 1（视频）丢包重传不会阻塞信道 0（控制）/2（输入）。
/// - 每个 Data 包都携带 32 字节包头 + 32 位 CRC32C；接收端立即回 ACK（累计确认 + 64 位 SACK 位图），
///   发现空洞立即回 NACK；发送端收到 NACK 立即重传，并辅以 RTO 超时重传、3 次缺失报告快速重传。
/// - 单连接共享拥塞窗口 cwnd（慢启动/AIMD），带令牌桶 pacing；大消息分片（<= 1168 字节）后按序重组。
/// - 握手：主动端发 Connect（选 sessionId），被动端回 ConnectAck；双向重传应对丢包。
/// </summary>
public sealed class ArqConnection : IAsyncDisposable
{
    private enum ConnState { Connecting, Connected, Closed, Faulted }

    private sealed class OutPacket
    {
        public uint Seq;
        public required byte[] Packet;
        public long FirstSentUs;
        public long LastSentUs;
        public int Transmissions;
        public bool NeedsRetransmit;
        public int MissingAckReports;
    }

    private sealed class SendChannel
    {
        public required byte Id;
        public uint NextSeq;
        public readonly Dictionary<uint, OutPacket> InFlight = new();
        public readonly Queue<OutPacket> Ready = new();
        public int Unacked => InFlight.Count + Ready.Count;
    }

    private readonly record struct ReceivedFragment(PacketFlags Flags, byte[] Payload);

    private sealed class RecvChannel
    {
        public required byte Id;
        public uint ExpectedSeq;
        public readonly SortedDictionary<uint, ReceivedFragment> OutOfOrder = new();
        public MemoryStream? Message;
        public long LastNackUs;
        public readonly Channel<byte[]> Messages = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    }

    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;

    private readonly IDatagramLink _link;
    private readonly TransportOptions _options;
    private readonly bool _initiator;
    private readonly object _gate = new();
    private readonly Dictionary<byte, SendChannel> _sendChannels = new();
    private readonly Dictionary<byte, RecvChannel> _recvChannels = new();
    private readonly Dictionary<byte, MuxChannel> _muxChannels = new();
    private readonly Dictionary<byte, SemaphoreSlim> _sendGates = new();
    private readonly TransportCounters _counters = new();
    private readonly TaskCompletionSource _connectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AsyncSignal _windowSignal = new();
    private readonly SemaphoreSlim _pumpWake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();

    private Task? _receiveTask;
    private Task? _pumpTask;
    private volatile ConnState _state = ConnState.Connecting;
    private uint _sessionId;
    private long _lastReceiveUs;
    private long _nextPingUs;
    private uint _pingSeq;
    private int _inFlightTotal;
    private double _cwnd;
    private double _ssthresh;
    private long _srttUs;
    private long _rttvarUs;
    private long _rtoUs;
    private double _pacerTokens;
    private long _lastPacerUs;
    private int _disposed;

    private ArqConnection(IDatagramLink link, TransportOptions options, bool initiator)
    {
        _link = link;
        _options = options;
        _initiator = initiator;
        _cwnd = options.InitialCwnd;
        _ssthresh = options.InitialSsthresh;
        _rtoUs = options.InitialRtoUs;
        _pacerTokens = Math.Min(options.MaxBurstPackets, 64);
        _lastPacerUs = NowUs();
    }

    public static async Task<ArqConnection> ConnectAsync(IDatagramLink link, TransportOptions? options = null, CancellationToken ct = default)
    {
        var conn = new ArqConnection(link, options ?? new TransportOptions(), initiator: true);
        try
        {
            await conn.StartInitiatorAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<ArqConnection> AcceptAsync(IDatagramLink link, TransportOptions? options = null, CancellationToken ct = default)
    {
        var conn = new ArqConnection(link, options ?? new TransportOptions(), initiator: false);
        try
        {
            await conn.StartAcceptorAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public bool IsConnected => _state == ConnState.Connected;

    public uint SessionId
    {
        get { lock (_gate) return _sessionId; }
    }

    public TransportStatsSnapshot Stats
    {
        get
        {
            lock (_gate)
            {
                return _counters.Snapshot(_srttUs / 1000.0, _rtoUs / 1000.0, _cwnd, _inFlightTotal, _state == ConnState.Connected);
            }
        }
    }

    /// <summary>获取指定 mux 信道（同一 id 返回同一实例）。</summary>
    public MuxChannel GetChannel(byte channelId)
    {
        lock (_gate)
        {
            if (!_muxChannels.TryGetValue(channelId, out var ch))
            {
                ch = new MuxChannel(this, channelId);
                _muxChannels[channelId] = ch;
            }
            return ch;
        }
    }

    private static long NowUs() => (long)(Stopwatch.GetTimestamp() * TicksToUs);

    private async Task StartInitiatorAsync(CancellationToken ct)
    {
        if (_link.RemoteEndPoint is null)
        {
            throw new InvalidOperationException("主动连接需要预先知道对端地址");
        }

        byte[] connectPacket;
        lock (_gate)
        {
            _sessionId = NextSessionId();
            _lastReceiveUs = NowUs();
            _nextPingUs = _lastReceiveUs + _options.PingIntervalMs * 1000L;
            connectPacket = BuildConnectPacketLocked();
        }

        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        long deadlineUs = NowUs() + _options.ConnectTimeoutMs * 1000L;
        while (true)
        {
            if (_connectedTcs.Task.IsCompleted)
            {
                break;
            }
            await SendRawAsync(connectPacket, linked.Token).ConfigureAwait(false);

            var delay = Task.Delay(Math.Max(1, _options.ConnectRetryIntervalUs / 1000), linked.Token);
            var winner = await Task.WhenAny(_connectedTcs.Task, delay).ConfigureAwait(false);
            if (winner == _connectedTcs.Task)
            {
                break;
            }
            if (NowUs() >= deadlineUs)
            {
                throw new TimeoutException($"连接握手超时（{_options.ConnectTimeoutMs} ms）");
            }
        }

        await _connectedTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        StartPump();
    }

    private async Task StartAcceptorAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _lastReceiveUs = NowUs();
            _nextPingUs = _lastReceiveUs + _options.PingIntervalMs * 1000L;
        }
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        timeoutCts.CancelAfter(_options.ConnectTimeoutMs);
        try
        {
            await _connectedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"等待对端连接超时（{_options.ConnectTimeoutMs} ms）");
        }
        StartPump();
    }

    private void StartPump()
    {
        lock (_gate)
        {
            if (_pumpTask is not null || _state != ConnState.Connected)
            {
                return;
            }
            _pumpTask = Task.Run(() => PumpLoopAsync(_cts.Token));
        }
    }

    private byte[] BuildConnectPacketLocked()
    {
        Span<byte> nonce = stackalloc byte[8];
        RandomNumberGenerator.Fill(nonce);
        return PacketCodec.BuildPacket(new PacketHeader { Type = PacketType.Connect, SessionId = _sessionId }, nonce);
    }

    private byte[] BuildConnectAckPacketLocked()
    {
        Span<byte> nonce = stackalloc byte[8];
        RandomNumberGenerator.Fill(nonce);
        return PacketCodec.BuildPacket(new PacketHeader { Type = PacketType.ConnectAck, SessionId = _sessionId }, nonce);
    }

    private static uint NextSessionId()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (id != 0)
            {
                return id;
            }
        }
    }

    private void SetConnectedLocked()
    {
        if (_state != ConnState.Connecting)
        {
            return;
        }
        _state = ConnState.Connected;
        _lastReceiveUs = NowUs();
        _nextPingUs = _lastReceiveUs + _options.PingIntervalMs * 1000L;
        _connectedTcs.TrySetResult();
    }

    private void WakePump()
    {
        try
        {
            if (_pumpWake.CurrentCount == 0)
            {
                _pumpWake.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    // ---------------------------------------------------------------- 发送 API

    public async ValueTask SendMessageAsync(byte channel, ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        if (message.Length > TransportConstants.MaxMessageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(message), $"消息长度 {message.Length} 超过上限 {TransportConstants.MaxMessageSize}");
        }

        // 同一信道上并发调用 SendMessageAsync 时，分片必须整条消息连续入队，否则
        // 多个消息的 First/Last/序号交错会导致接收端重组损坏。按信道串行化整条消息。
        SemaphoreSlim sendGate;
        lock (_gate)
        {
            if (!_sendGates.TryGetValue(channel, out sendGate!))
            {
                sendGate = new SemaphoreSlim(1, 1);
                _sendGates[channel] = sendGate;
            }
        }
        await sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int offset = 0;
            bool first = true;
            while (true)
            {
                bool isLast = offset + Math.Min(TransportConstants.MaxPayloadSize, message.Length - offset) >= message.Length;
                bool enqueued = false;
                long version;

                while (!enqueued)
                {
                    version = _windowSignal.Version;
                    lock (_gate)
                    {
                        ThrowIfNotConnectedLocked();
                        var sc = GetOrCreateSendChannelLocked(channel);
                        if (sc.Unacked < _options.MaxUnackedPerChannel)
                        {
                            int fragLen = Math.Min(TransportConstants.MaxPayloadSize, message.Length - offset);
                            bool last = offset + fragLen >= message.Length;
                            var flags = PacketFlags.None;
                            if (first) flags |= PacketFlags.FirstFragment;
                            if (last) flags |= PacketFlags.LastFragment;

                            uint seq = sc.NextSeq++;
                            byte[] packet = PacketCodec.BuildDataPacket(_sessionId, channel, seq, flags, message.Span.Slice(offset, fragLen));
                            sc.Ready.Enqueue(new OutPacket { Seq = seq, Packet = packet });
                            enqueued = true;

                            offset += fragLen;
                            first = false;
                            if (last)
                            {
                                _counters.MessageSent();
                            }
                        }
                    }

                    if (!enqueued)
                    {
                        await WaitForWindowAsync(version, ct).ConfigureAwait(false);
                    }
                }

                WakePump();
                if (isLast)
                {
                    break;
                }
            }
        }
        finally
        {
            sendGate.Release();
        }
    }

    private async ValueTask WaitForWindowAsync(long version, CancellationToken ct)
    {
        Task wait = _windowSignal.WaitAsync(version);
        if (!wait.IsCompleted)
        {
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await Task.Yield();
        }
    }

    public async ValueTask<byte[]?> ReceiveMessageAsync(byte channel, CancellationToken ct = default)
    {
        RecvChannel rc;
        lock (_gate)
        {
            rc = GetOrCreateRecvChannelLocked(channel);
        }
        try
        {
            return await rc.Messages.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public bool TryReceiveMessage(byte channel, out byte[] message)
    {
        RecvChannel rc;
        lock (_gate)
        {
            rc = GetOrCreateRecvChannelLocked(channel);
        }
        return rc.Messages.Reader.TryRead(out message!);
    }

    private void ThrowIfNotConnectedLocked()
    {
        if (_state == ConnState.Connected)
        {
            return;
        }
        if (_state == ConnState.Closed)
        {
            throw new ConnectionClosedException();
        }
        if (_state == ConnState.Faulted)
        {
            throw new ConnectionClosedException("连接已因错误断开");
        }
        throw new TransportException("连接尚未建立");
    }

    private SendChannel GetOrCreateSendChannelLocked(byte id)
    {
        if (!_sendChannels.TryGetValue(id, out var sc))
        {
            sc = new SendChannel { Id = id };
            _sendChannels[id] = sc;
        }
        return sc;
    }

    private RecvChannel GetOrCreateRecvChannelLocked(byte id)
    {
        if (!_recvChannels.TryGetValue(id, out var rc))
        {
            rc = new RecvChannel { Id = id };
            _recvChannels[id] = rc;
        }
        return rc;
    }

    // ---------------------------------------------------------------- 接收循环

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var dg in _link.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await HandleDatagramAsync(dg, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Fault(ex);
        }
    }

    private async ValueTask HandleDatagramAsync(ReceivedDatagram dg, CancellationToken ct)
    {
        if (!PacketCodec.TryParse(dg.Data.Span, out var header, out var payload))
        {
            _counters.Invalid();
            return;
        }
        _counters.PacketReceived(dg.Data.Length);

        List<byte[]>? replies = null;
        bool wake = false;
        bool cancelAfter = false;

        lock (_gate)
        {
            long now = NowUs();
            if (_state == ConnState.Closed || _state == ConnState.Faulted)
            {
                return;
            }

            switch (header.Type)
            {
                case PacketType.Connect:
                    if (_initiator)
                    {
                        break;
                    }
                    if (_state == ConnState.Connecting)
                    {
                        _sessionId = header.SessionId;
                        if (_link.RemoteEndPoint is null && dg.Source is not null)
                        {
                            _link.RemoteEndPoint = dg.Source;
                        }
                        _lastReceiveUs = now;
                        replies ??= new List<byte[]>();
                        replies.Add(BuildConnectAckPacketLocked());
                        SetConnectedLocked();
                        wake = true;
                    }
                    else if (_state == ConnState.Connected && header.SessionId == _sessionId)
                    {
                        // ConnectAck 可能丢失，收到重复 Connect 时重发。
                        replies ??= new List<byte[]>();
                        replies.Add(BuildConnectAckPacketLocked());
                    }
                    break;

                case PacketType.ConnectAck:
                    if (!_initiator || _state != ConnState.Connecting || header.SessionId != _sessionId)
                    {
                        break;
                    }
                    if (_link.RemoteEndPoint is null && dg.Source is not null)
                    {
                        _link.RemoteEndPoint = dg.Source;
                    }
                    _lastReceiveUs = now;
                    SetConnectedLocked();
                    wake = true;
                    break;

                default:
                    if (_state != ConnState.Connected || header.SessionId != _sessionId)
                    {
                        break;
                    }
                    _lastReceiveUs = now;

                    switch (header.Type)
                    {
                        case PacketType.Data:
                            HandleDataLocked(header, payload, now, ref replies);
                            break;
                        case PacketType.Ack:
                            HandleAckLocked(header, now, ref wake);
                            break;
                        case PacketType.Nack:
                            HandleNackLocked(header, now, ref wake);
                            break;
                        case PacketType.Ping:
                            HandlePingLocked(header, payload, now, ref replies);
                            break;
                        case PacketType.Pong:
                            HandlePongLocked(payload, now);
                            break;
                        case PacketType.Close:
                            MarkClosedLocked(faulted: false, exception: null);
                            cancelAfter = true;
                            break;
                    }
                    break;
            }
        }

        if (replies is not null)
        {
            foreach (var packet in replies)
            {
                await SendRawAsync(packet, ct).ConfigureAwait(false);
            }
        }

        if (wake)
        {
            _windowSignal.Pulse();
            WakePump();
        }
        if (cancelAfter)
        {
            _windowSignal.Pulse();
            WakePump();
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void HandleDataLocked(PacketHeader header, ReadOnlySpan<byte> payload, long now, ref List<byte[]>? replies)
    {
        var rc = GetOrCreateRecvChannelLocked(header.Channel);
        uint seq = header.Seq;

        if (seq < rc.ExpectedSeq)
        {
            _counters.Duplicate();
            replies ??= new List<byte[]>();
            replies.Add(BuildAckPacketLocked(rc));
            return;
        }

        if (seq >= rc.ExpectedSeq + (uint)_options.MaxOutOfOrderPackets)
        {
            // 超前太多，丢弃并不缓存，让对端超时重传。
            replies ??= new List<byte[]>();
            replies.Add(BuildAckPacketLocked(rc));
            return;
        }

        if (rc.OutOfOrder.ContainsKey(seq))
        {
            _counters.Duplicate();
            replies ??= new List<byte[]>();
            replies.Add(BuildAckPacketLocked(rc));
            return;
        }

        replies ??= new List<byte[]>();

        if (seq != rc.ExpectedSeq)
        {
            rc.OutOfOrder[seq] = new ReceivedFragment(header.Flags, payload.ToArray());
            _counters.OutOfOrder();
            if (now - rc.LastNackUs >= 10_000)
            {
                rc.LastNackUs = now;
                replies.Add(BuildNackPacketLocked(header.Channel, rc.ExpectedSeq));
                _counters.NackSent();
            }
        }
        else
        {
            ProcessFragmentLocked(rc, header.Flags, payload);
            rc.ExpectedSeq++;
            while (rc.OutOfOrder.Remove(rc.ExpectedSeq, out var frag))
            {
                ProcessFragmentLocked(rc, frag.Flags, frag.Payload);
                rc.ExpectedSeq++;
            }
        }

        replies.Add(BuildAckPacketLocked(rc));
    }

    private void ProcessFragmentLocked(RecvChannel rc, PacketFlags flags, ReadOnlySpan<byte> payload)
    {
        if ((flags & PacketFlags.FirstFragment) != 0)
        {
            rc.Message?.Dispose();
            rc.Message = new MemoryStream(Math.Max(payload.Length * 2, 4096));
        }
        rc.Message ??= new MemoryStream(Math.Max(payload.Length * 2, 4096));

        if (rc.Message.Length + payload.Length > TransportConstants.MaxMessageSize)
        {
            rc.Message.Dispose();
            rc.Message = null;
            return;
        }
        rc.Message.Write(payload);
        if ((flags & PacketFlags.LastFragment) != 0)
        {
            byte[] message = rc.Message.ToArray();
            rc.Message.Dispose();
            rc.Message = null;
            if (rc.Messages.Writer.TryWrite(message))
            {
                _counters.MessageReceived();
            }
        }
    }

    private byte[] BuildAckPacketLocked(RecvChannel rc)
    {
        uint ack = rc.ExpectedSeq - 1; // 至少收到过 seq 0 才会回 ACK
        ulong bits = 0;
        foreach (var kv in rc.OutOfOrder)
        {
            uint seq = kv.Key;
            if (seq <= ack)
            {
                continue;
            }
            uint index = seq - ack - 1; // ack+1 对应 bit0
            if (index >= 64)
            {
                break;
            }
            bits |= 1UL << (int)index;
        }
        return PacketCodec.BuildPacket(new PacketHeader
        {
            Type = PacketType.Ack,
            Channel = rc.Id,
            SessionId = _sessionId,
            Ack = ack,
            AckBits = bits,
        }, ReadOnlySpan<byte>.Empty);
    }

    private byte[] BuildNackPacketLocked(byte channel, uint missingSeq)
    {
        return PacketCodec.BuildPacket(new PacketHeader
        {
            Type = PacketType.Nack,
            Channel = channel,
            SessionId = _sessionId,
            Seq = missingSeq,
        }, ReadOnlySpan<byte>.Empty);
    }

    private void HandleAckLocked(PacketHeader header, long now, ref bool wake)
    {
        if (!_sendChannels.TryGetValue(header.Channel, out var sc))
        {
            return;
        }

        uint ack = header.Ack;
        ulong bits = header.AckBits;

        List<OutPacket>? newlyAcked = null;
        foreach (var kv in sc.InFlight)
        {
            uint seq = kv.Key;
            bool acked;
            if (seq <= ack)
            {
                acked = true;
            }
            else
            {
                uint index = seq - ack - 1;
                acked = index < 64 && ((bits >> (int)index) & 1UL) != 0;
            }
            if (acked)
            {
                (newlyAcked ??= new List<OutPacket>()).Add(kv.Value);
            }
        }

        if (newlyAcked is not null)
        {
            OutPacket? rttSamplePacket = null;
            foreach (var p in newlyAcked)
            {
                sc.InFlight.Remove(p.Seq);
                _inFlightTotal--;
                if (p.Transmissions == 1 && (rttSamplePacket is null || p.Seq > rttSamplePacket.Seq))
                {
                    rttSamplePacket = p;
                }
            }

            if (rttSamplePacket is not null)
            {
                UpdateRttLocked(now - rttSamplePacket.FirstSentUs);
            }

            int count = newlyAcked.Count;
            if (_cwnd < _ssthresh)
            {
                _cwnd = Math.Min(_options.MaxCwnd, _cwnd + count);
            }
            else
            {
                _cwnd = Math.Min(_options.MaxCwnd, _cwnd + Math.Max(1.0, count / _cwnd));
            }
            wake = true;
        }

        // 若 ACK 位图显示 ack 之后有更高序号已收到，则中间的未确认包可推断为空洞；
        // 连续 3 次缺失报告触发快速重传（防止 NACK 丢失）。仅统计最高 SACK 之前的包，避免误伤尚在途的包。
        uint highestAcked = ack;
        for (int i = 0; i < 64; i++)
        {
            if (((bits >> i) & 1UL) != 0)
            {
                uint seq = ack + 1 + (uint)i;
                if (seq > highestAcked)
                {
                    highestAcked = seq;
                }
            }
        }
        foreach (var kv in sc.InFlight)
        {
            if (kv.Key <= ack || kv.Key > highestAcked)
            {
                continue;
            }
            var p = kv.Value;
            if (p.NeedsRetransmit)
            {
                continue;
            }
            p.MissingAckReports++;
            if (p.MissingAckReports >= 3 && now - p.LastSentUs >= _options.MinRetransmitIntervalUs)
            {
                p.NeedsRetransmit = true;
                wake = true;
            }
        }
    }

    private void HandleNackLocked(PacketHeader header, long now, ref bool wake)
    {
        _counters.NackReceived();
        if (!_sendChannels.TryGetValue(header.Channel, out var sc))
        {
            return;
        }
        if (sc.InFlight.TryGetValue(header.Seq, out var p))
        {
            if (!p.NeedsRetransmit && now - p.LastSentUs >= _options.MinRetransmitIntervalUs)
            {
                p.NeedsRetransmit = true;
                wake = true;
            }
        }
    }

    private void HandlePingLocked(PacketHeader header, ReadOnlySpan<byte> payload, long now, ref List<byte[]>? replies)
    {
        if (payload.Length == 8)
        {
            long sentUs = BinaryPrimitives.ReadInt64LittleEndian(payload);
            long rtt = now - sentUs;
            if (rtt >= 0 && rtt <= 5_000_000)
            {
                UpdateRttLocked(rtt);
            }
        }
        replies ??= new List<byte[]>();
        replies.Add(PacketCodec.BuildPacket(new PacketHeader
        {
            Type = PacketType.Pong,
            SessionId = _sessionId,
            Seq = header.Seq,
        }, payload));
    }

    private void HandlePongLocked(ReadOnlySpan<byte> payload, long now)
    {
        if (payload.Length == 8)
        {
            long sentUs = BinaryPrimitives.ReadInt64LittleEndian(payload);
            long rtt = now - sentUs;
            if (rtt >= 0 && rtt <= 5_000_000)
            {
                UpdateRttLocked(rtt);
            }
        }
    }

    private void UpdateRttLocked(long sampleUs)
    {
        if (sampleUs < 0)
        {
            return;
        }
        if (sampleUs < 1)
        {
            sampleUs = 1;
        }
        if (_srttUs == 0)
        {
            _srttUs = sampleUs;
            _rttvarUs = Math.Max(1, sampleUs / 2);
        }
        else
        {
            _rttvarUs = (long)(0.75 * _rttvarUs + 0.25 * Math.Abs(_srttUs - sampleUs));
            _srttUs = (long)(0.875 * _srttUs + 0.125 * sampleUs);
        }
        _rtoUs = Math.Clamp(_srttUs + 4 * _rttvarUs, _options.MinRtoUs, _options.MaxRtoUs);
    }

    // ---------------------------------------------------------------- 发送泵（重传 / 新包 / pacing / ping）

    private async Task PumpLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (nextDeadlineUs, immediate) = Drain();
                if (immediate)
                {
                    await Task.Yield();
                    continue;
                }
                long now = NowUs();
                int timeoutMs;
                if (nextDeadlineUs == long.MaxValue)
                {
                    timeoutMs = 1000;
                }
                else
                {
                    timeoutMs = (int)Math.Clamp((nextDeadlineUs - now + 999) / 1000, 1, 1000);
                }
                await _pumpWake.WaitAsync(timeoutMs, ct).ConfigureAwait(false);
                while (_pumpWake.Wait(0))
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Fault(ex);
        }
    }

    private (long nextDeadlineUs, bool immediate) Drain()
    {
        List<byte[]>? outgoing = null;
        long earliest = long.MaxValue;
        bool immediate = false;
        bool idleTimeout = false;

        lock (_gate)
        {
            if (_state != ConnState.Connected)
            {
                return (long.MaxValue, false);
            }

            long now = NowUs();
            int budget = _options.MaxBurstPackets;

            // 信道按优先级调度：输入/控制最优先，避免视频/文件传输的大流量
            // 在拥塞窗口满载时让鼠标事件排队秒级延迟（操作不流畅的主因）。
            // 重传与新分片共用同一排序。
            List<SendChannel>? ordered = null;
            if (_sendChannels.Count > 1)
            {
                ordered = [.. _sendChannels.Values];
                ordered.Sort(static (a, b) => ChannelPriority(a.Id).CompareTo(ChannelPriority(b.Id)));
            }

            // 1) 超时 / NACK 重传
            bool cwndReduced = false;
            foreach (var sc in ordered ?? _sendChannels.Values.ToList())
            {
                foreach (var p in sc.InFlight.Values)
                {
                    if (p.NeedsRetransmit)
                    {
                        long readyAt = p.LastSentUs + _options.MinRetransmitIntervalUs;
                        if (now >= readyAt)
                        {
                            if (budget > 0)
                            {
                                p.NeedsRetransmit = false;
                                p.MissingAckReports = 0;
                                p.LastSentUs = now;
                                p.Transmissions++;
                                (outgoing ??= new List<byte[]>()).Add(p.Packet);
                                _counters.Retransmit(fast: true);
                                _counters.PacketSent(p.Packet.Length);
                                budget--;
                            }
                            else
                            {
                                earliest = Math.Min(earliest, now + 1000);
                            }
                        }
                        else
                        {
                            earliest = Math.Min(earliest, readyAt);
                        }
                        continue;
                    }

                    long rto = RtoForLocked(p);
                    long due = p.LastSentUs + rto;
                    if (now >= due)
                    {
                        if (budget > 0)
                        {
                            p.LastSentUs = now;
                            p.Transmissions++;
                            (outgoing ??= new List<byte[]>()).Add(p.Packet);
                            _counters.Retransmit(fast: false);
                            _counters.Timeout();
                            _counters.PacketSent(p.Packet.Length);
                            if (!cwndReduced)
                            {
                                _ssthresh = Math.Max(_options.MinCwnd, _cwnd / 2);
                                _cwnd = Math.Max(_options.MinCwnd, _cwnd / 2);
                                cwndReduced = true;
                            }
                            budget--;
                        }
                        else
                        {
                            earliest = Math.Min(earliest, now + 1000);
                        }
                    }
                    else
                    {
                        earliest = Math.Min(earliest, due);
                    }
                }
            }

            // 2) pacing 令牌桶
            double ratePps = _srttUs > 0
                ? Math.Clamp(_cwnd * 1_000_000.0 / Math.Max(_srttUs, 500), 1000.0, 50_000.0)
                : 20_000.0;
            long elapsedUs = Math.Max(0, now - _lastPacerUs);
            _lastPacerUs = now;
            int maxBurst = Math.Min(_options.MaxBurstPackets, 64);
            _pacerTokens = Math.Min(maxBurst, _pacerTokens + elapsedUs * ratePps / 1_000_000.0);

            // 3) 新分片发送（按信道优先级：输入 > 控制 > 视频 > 其他）
            foreach (var sc in ordered ?? _sendChannels.Values.ToList())
            {
                while (sc.Ready.Count > 0)
                {
                    if (_inFlightTotal >= (int)_cwnd)
                    {
                        // 等 ACK 释放窗口（ACK 会唤醒泵）
                        break;
                    }
                    if (budget <= 0)
                    {
                        immediate = true;
                        break;
                    }
                    if (_pacerTokens < 1.0)
                    {
                        long waitUs = (long)((1.0 - _pacerTokens) / ratePps * 1_000_000.0);
                        earliest = Math.Min(earliest, now + Math.Max(waitUs, 100));
                        break;
                    }
                    var p = sc.Ready.Dequeue();
                    p.FirstSentUs = now;
                    p.LastSentUs = now;
                    p.Transmissions = 1;
                    p.NeedsRetransmit = false;
                    p.MissingAckReports = 0;
                    sc.InFlight[p.Seq] = p;
                    _inFlightTotal++;
                    (outgoing ??= new List<byte[]>()).Add(p.Packet);
                    _counters.PacketSent(p.Packet.Length);
                    budget--;
                    _pacerTokens -= 1.0;
                }
            }

            // 4) Ping 与空闲超时
            if (now >= _nextPingUs)
            {
                _nextPingUs = now + _options.PingIntervalMs * 1000L;
                Span<byte> ts = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(ts, now);
                (outgoing ??= new List<byte[]>()).Add(PacketCodec.BuildPacket(new PacketHeader
                {
                    Type = PacketType.Ping,
                    SessionId = _sessionId,
                    Seq = _pingSeq++,
                }, ts));
                _counters.PacketSent(TransportConstants.HeaderSize + 8);
            }
            earliest = Math.Min(earliest, _nextPingUs);

            long idleDeadline = _lastReceiveUs + _options.IdleTimeoutMs * 1000L;
            if (now >= idleDeadline)
            {
                idleTimeout = true;
            }
            else
            {
                earliest = Math.Min(earliest, idleDeadline);
            }
        }

        if (idleTimeout)
        {
            Fault(new TimeoutException("对端空闲超时"));
            return (long.MaxValue, false);
        }

        if (outgoing is not null)
        {
            // 在锁外发送；SendAsync 失败由重传兜底。
            foreach (var packet in outgoing)
            {
                _ = SendRawAsync(packet, _cts.Token);
            }
        }
        return (earliest, immediate);
    }

    /// <summary>信道发送优先级：输入 0 / 控制 1 最优先，视频 10，其余大流量信道最后。</summary>
    private static int ChannelPriority(byte id) => id switch
    {
        MuxChannelIds.Input => 0,
        MuxChannelIds.Control => 1,
        MuxChannelIds.Video => 10,
        _ => 20 + id,
    };

    private long RtoForLocked(OutPacket p)
    {
        int shift = Math.Clamp(p.Transmissions - 1, 0, 4);
        long rto = _rtoUs << shift;
        return Math.Min(_options.MaxRtoUs, Math.Max(_options.MinRtoUs, rto));
    }

    private async ValueTask SendRawAsync(byte[] packet, CancellationToken ct)
    {
        try
        {
            await _link.SendAsync(packet, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    // ---------------------------------------------------------------- 关闭 / 错误

    private void MarkClosedLocked(bool faulted, Exception? exception)
    {
        if (_state == ConnState.Closed || _state == ConnState.Faulted)
        {
            return;
        }
        _state = faulted ? ConnState.Faulted : ConnState.Closed;
        if (faulted && exception is not null)
        {
            _connectedTcs.TrySetException(exception);
        }
        else
        {
            _connectedTcs.TrySetException(new ConnectionClosedException());
        }
        foreach (var rc in _recvChannels.Values)
        {
            if (faulted && exception is not null)
            {
                rc.Messages.Writer.TryComplete(exception);
            }
            else
            {
                rc.Messages.Writer.TryComplete();
            }
        }
        _windowSignal.Pulse();
    }

    private void Fault(Exception ex)
    {
        lock (_gate)
        {
            MarkClosedLocked(faulted: true, exception: ex);
        }
        WakePump();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        bool wasConnected;
        uint sessionId;
        lock (_gate)
        {
            wasConnected = _state == ConnState.Connected;
            sessionId = _sessionId;
        }

        if (wasConnected)
        {
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    byte[] closePacket = PacketCodec.BuildPacket(new PacketHeader
                    {
                        Type = PacketType.Close,
                        SessionId = sessionId,
                    }, ReadOnlySpan<byte>.Empty);
                    await SendRawAsync(closePacket, CancellationToken.None).ConfigureAwait(false);
                    await Task.Delay(10).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        lock (_gate)
        {
            MarkClosedLocked(faulted: false, exception: null);
        }
        WakePump();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (_pumpTask is not null)
        {
            try
            {
                await _pumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        try
        {
            await _link.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        _pumpWake.Dispose();
        _cts.Dispose();
    }
}
