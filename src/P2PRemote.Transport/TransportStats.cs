namespace P2PRemote.Transport;

public sealed record TransportStatsSnapshot
{
    public long PacketsSent { get; init; }
    public long PacketsReceived { get; init; }
    public long BytesSent { get; init; }
    public long BytesReceived { get; init; }
    public long Retransmits { get; init; }
    public long FastRetransmits { get; init; }
    public long Timeouts { get; init; }
    public long NacksSent { get; init; }
    public long NacksReceived { get; init; }
    public long DuplicatePackets { get; init; }
    public long OutOfOrderPackets { get; init; }
    public long InvalidPackets { get; init; }
    public long MessagesSent { get; init; }
    public long MessagesReceived { get; init; }
    public long AcksSent { get; init; }
    public double RttMs { get; init; }
    public double RtoMs { get; init; }
    public double Cwnd { get; init; }
    public int InFlight { get; init; }
    public bool Connected { get; init; }
}

/// <summary>线程安全的传输计数器（Interlocked 更新）。</summary>
internal sealed class TransportCounters
{
    private long _packetsSent, _packetsReceived, _bytesSent, _bytesReceived;
    private long _retransmits, _fastRetransmits, _timeouts, _nacksSent, _nacksReceived;
    private long _duplicates, _outOfOrder, _invalid, _messagesSent, _messagesReceived, _acksSent;

    public void PacketSent(int bytes) { Interlocked.Increment(ref _packetsSent); Interlocked.Add(ref _bytesSent, bytes); }
    public void PacketReceived(int bytes) { Interlocked.Increment(ref _packetsReceived); Interlocked.Add(ref _bytesReceived, bytes); }
    public void Retransmit(bool fast) { Interlocked.Increment(ref _retransmits); if (fast) Interlocked.Increment(ref _fastRetransmits); }
    public void Timeout() => Interlocked.Increment(ref _timeouts);
    public void NackSent() => Interlocked.Increment(ref _nacksSent);
    public void NackReceived() => Interlocked.Increment(ref _nacksReceived);
    public void Duplicate() => Interlocked.Increment(ref _duplicates);
    public void OutOfOrder() => Interlocked.Increment(ref _outOfOrder);
    public void Invalid() => Interlocked.Increment(ref _invalid);
    public void MessageSent() => Interlocked.Increment(ref _messagesSent);
    public void MessageReceived() => Interlocked.Increment(ref _messagesReceived);
    public void AckSent() => Interlocked.Increment(ref _acksSent);

    public TransportStatsSnapshot Snapshot(double rttMs, double rtoMs, double cwnd, int inFlight, bool connected) => new()
    {
        PacketsSent = Interlocked.Read(ref _packetsSent),
        PacketsReceived = Interlocked.Read(ref _packetsReceived),
        BytesSent = Interlocked.Read(ref _bytesSent),
        BytesReceived = Interlocked.Read(ref _bytesReceived),
        Retransmits = Interlocked.Read(ref _retransmits),
        FastRetransmits = Interlocked.Read(ref _fastRetransmits),
        Timeouts = Interlocked.Read(ref _timeouts),
        NacksSent = Interlocked.Read(ref _nacksSent),
        NacksReceived = Interlocked.Read(ref _nacksReceived),
        DuplicatePackets = Interlocked.Read(ref _duplicates),
        OutOfOrderPackets = Interlocked.Read(ref _outOfOrder),
        InvalidPackets = Interlocked.Read(ref _invalid),
        MessagesSent = Interlocked.Read(ref _messagesSent),
        MessagesReceived = Interlocked.Read(ref _messagesReceived),
        AcksSent = Interlocked.Read(ref _acksSent),
        RttMs = rttMs,
        RtoMs = rtoMs,
        Cwnd = cwnd,
        InFlight = inFlight,
        Connected = connected,
    };
}
