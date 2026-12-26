namespace P2PRemote.Transport;

public enum PacketType : byte
{
    Connect = 1,
    ConnectAck = 2,
    Data = 3,
    Ack = 4,
    Nack = 5,
    Ping = 6,
    Pong = 7,
    Close = 8,
}

[Flags]
public enum PacketFlags : byte
{
    None = 0,
    /// <summary>消息的第一个分片（单分片消息同时带 First|Last）。</summary>
    FirstFragment = 0x01,
    /// <summary>消息的最后一个分片。</summary>
    LastFragment = 0x02,
}

public static class TransportConstants
{
    /// <summary>小端写入后为 ASCII "PR"。</summary>
    public const ushort Magic = 0x5250;
    public const byte Version = 1;

    /// <summary>
    /// 固定包头：magic(2) ver(1) type(1) flags(1) channel(1) len(2) session(4)
    /// seq(4) ack(4) ackBits(8) crc32c(4) = 32 字节。
    /// </summary>
    public const int HeaderSize = 32;

    /// <summary>单个 UDP 数据报上限（含 32 字节包头与 12 字节 TUN 头预留？不含，纯 UDP 负载）。</summary>
    public const int MaxPacketSize = 1200;

    public const int MaxPayloadSize = MaxPacketSize - HeaderSize;

    /// <summary>单条完整消息的最大长度，防止恶意/损坏数据导致内存失控。</summary>
    public const int MaxMessageSize = 32 * 1024 * 1024;
}

/// <summary>
/// mux 信道编号（已批准信道表）：0 控制 / 1 视频 / 2 输入 / 3 剪贴板 / 4 终端 /
/// 5 文件传输 / 6 音频（保留） / 7 端口映射。
/// </summary>
public static class MuxChannelIds
{
    public const byte Control = 0;
    public const byte Video = 1;
    public const byte Input = 2;
    public const byte Clipboard = 3;
    public const byte Terminal = 4;
    public const byte FileTransfer = 5;
    public const byte Audio = 6;
    public const byte PortMapping = 7;
}
