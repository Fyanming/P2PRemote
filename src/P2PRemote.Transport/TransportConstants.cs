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
/// mux 信道编号（已冻结，D4/D12）：
/// 0 控制 / 1 视频 / 2 输入 / 3 剪贴板 / 4 Terminal-AgentExec / 5 文件传输 / 6 音频 / 7 端口映射。
/// 远程终端与 Agent 操作共用信道 4（见 P2PRemote.Session/Channel4 与 AGENT_OPERATION_ARCH.md §5）。
/// </summary>
public static class MuxChannelIds
{
    public const byte Control = 0;
    public const byte Video = 1;
    public const byte Input = 2;
    public const byte Clipboard = 3;
    /// <summary>远程终端与 Agent 操作（信道 4，冻结）。</summary>
    public const byte Terminal = 4;
    public const byte AgentExec = 4;
    public const byte FileTransfer = 5;
    public const byte Audio = 6;
    public const byte PortMapping = 7;

    public const string ClipboardName = "剪贴板";
    public const string TerminalName = "Terminal / AgentExec";
    public const string FileTransferName = "文件传输";
    public const string AudioName = "音频";
    public const string PortMappingName = "端口映射";
}
