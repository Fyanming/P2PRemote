namespace P2PRemote.Transport;

public sealed class TransportOptions
{
    /// <summary>握手阶段 CONNECT 重发间隔（微秒）。</summary>
    public int ConnectRetryIntervalUs { get; init; } = 50_000;
    public int ConnectTimeoutMs { get; init; } = 10_000;

    /// <summary>初始拥塞窗口（分片包数量）。</summary>
    public double InitialCwnd { get; init; } = 64;
    public double MinCwnd { get; init; } = 16;
    public double MaxCwnd { get; init; } = 2048;
    public double InitialSsthresh { get; init; } = 512;

    /// <summary>每个信道允许排队的未确认分片包上限（背压阈值）。</summary>
    public int MaxUnackedPerChannel { get; init; } = 2048;

    /// <summary>RTO 参数（微秒）。</summary>
    public long InitialRtoUs { get; init; } = 80_000;
    public long MinRtoUs { get; init; } = 20_000;
    public long MaxRtoUs { get; init; } = 1_000_000;

    /// <summary>收到 NACK 后允许再次重传的最小间隔，避免重传风暴。</summary>
    public long MinRetransmitIntervalUs { get; init; } = 2_000;

    /// <summary>一次唤醒最多发送的新分片数，避免 UDP 突发打满链路缓冲。</summary>
    public int MaxBurstPackets { get; init; } = 256;

    public int PingIntervalMs { get; init; } = 5_000;
    public int IdleTimeoutMs { get; init; } = 30_000;

    public int SocketReceiveBufferBytes { get; init; } = 4 * 1024 * 1024;
    public int SocketSendBufferBytes { get; init; } = 1 * 1024 * 1024;

    /// <summary>单信道乱序缓存上限（超过则丢弃新到的超前分片，让其重传）。</summary>
    public int MaxOutOfOrderPackets { get; init; } = 4096;
}
