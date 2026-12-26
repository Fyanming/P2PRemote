using System.Buffers.Binary;

namespace P2PRemote.Transport;

public readonly struct PacketHeader
{
    public PacketType Type { get; init; }
    public PacketFlags Flags { get; init; }
    public byte Channel { get; init; }
    public ushort PayloadLength { get; init; }
    public uint SessionId { get; init; }
    public uint Seq { get; init; }
    /// <summary>
    /// 对 Data 包：本端已连续收到的最大序号（累计确认，即 NextExpected - 1）。
    /// 对 Ack 包：接收端已连续收到的最大序号；AckBits 的 bit i 表示 seq = Ack + 1 + i 已收到（最多 64 个）。
    /// 对 Nack 包：Seq 字段表示缺失序号。
    /// </summary>
    public uint Ack { get; init; }
    public ulong AckBits { get; init; }
}

public static class PacketCodec
{
    public static void WriteHeader(Span<byte> buffer, in PacketHeader header, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > TransportConstants.MaxPayloadSize)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"分片负载 {payload.Length} 超过上限 {TransportConstants.MaxPayloadSize}");
        }
        if (buffer.Length < TransportConstants.HeaderSize + payload.Length)
        {
            throw new ArgumentException("缓冲区过小", nameof(buffer));
        }

        BinaryPrimitives.WriteUInt16LittleEndian(buffer, TransportConstants.Magic);
        buffer[2] = TransportConstants.Version;
        buffer[3] = (byte)header.Type;
        buffer[4] = (byte)header.Flags;
        buffer[5] = header.Channel;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[6..], (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[8..], header.SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[12..], header.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[16..], header.Ack);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[20..], header.AckBits);

        payload.CopyTo(buffer[TransportConstants.HeaderSize..]);

        uint crc = Crc32C.CreateState();
        Crc32C.Update(ref crc, buffer[..28]);
        Crc32C.Update(ref crc, payload);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[28..], Crc32C.Finish(crc));
    }

    public static bool TryParse(ReadOnlySpan<byte> datagram, out PacketHeader header, out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;

        if (datagram.Length < TransportConstants.HeaderSize)
        {
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(datagram) != TransportConstants.Magic ||
            datagram[2] != TransportConstants.Version)
        {
            return false;
        }

        ushort payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(datagram[6..]);
        if (payloadLength > TransportConstants.MaxPayloadSize ||
            datagram.Length != TransportConstants.HeaderSize + payloadLength)
        {
            return false;
        }

        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(datagram[28..]);
        uint crc = Crc32C.CreateState();
        Crc32C.Update(ref crc, datagram[..28]);
        Crc32C.Update(ref crc, datagram.Slice(TransportConstants.HeaderSize, payloadLength));
        if (Crc32C.Finish(crc) != storedCrc)
        {
            return false;
        }

        header = new PacketHeader
        {
            Type = (PacketType)datagram[3],
            Flags = (PacketFlags)datagram[4],
            Channel = datagram[5],
            PayloadLength = payloadLength,
            SessionId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[8..]),
            Seq = BinaryPrimitives.ReadUInt32LittleEndian(datagram[12..]),
            Ack = BinaryPrimitives.ReadUInt32LittleEndian(datagram[16..]),
            AckBits = BinaryPrimitives.ReadUInt64LittleEndian(datagram[20..]),
        };
        payload = datagram.Slice(TransportConstants.HeaderSize, payloadLength);
        return true;
    }

    public static byte[] BuildPacket(in PacketHeader header, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[TransportConstants.HeaderSize + payload.Length];
        WriteHeader(packet, header, payload);
        return packet;
    }

    public static byte[] BuildDataPacket(uint sessionId, byte channel, uint seq, PacketFlags flags, ReadOnlySpan<byte> payload)
    {
        var header = new PacketHeader
        {
            Type = PacketType.Data,
            Flags = flags,
            Channel = channel,
            PayloadLength = (ushort)payload.Length,
            SessionId = sessionId,
            Seq = seq,
        };
        return BuildPacket(header, payload);
    }
}
