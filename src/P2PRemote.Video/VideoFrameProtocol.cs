using System.Buffers.Binary;
using P2PRemote.Transport;

namespace P2PRemote.Video;

/// <summary>
/// 视频帧在 mux 信道 1 上的消息格式：
/// magic(2) version(1) codec(1) flags(1) headerSize(1) width(2) height(2)
/// sequence(4) ptsUs(8) payloadLength(4) reserved(2) = 28 字节 + H.264 Annex-B / 合成负载。
/// 一条消息即一帧，不跨消息分帧；大帧由 ARQ 层按 MTU 分片可靠传输。
/// </summary>
public static class VideoFrameProtocol
{
    public const int HeaderSize = 28;
    private const ushort Magic = 0x4656; // "VF" little-endian
    private const byte Version = 1;
    private const int MaxDimension = 16384;
    private const int MaxPayload = 32 * 1024 * 1024;

    public static byte[] Serialize(EncodedVideoFrame frame)
    {
        if (frame.Payload.Length > MaxPayload)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "视频帧负载过大");
        }
        var buffer = new byte[HeaderSize + frame.Payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, Magic);
        buffer[2] = Version;
        buffer[3] = (byte)frame.Codec;
        buffer[4] = (byte)frame.Flags;
        buffer[5] = HeaderSize;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6), (ushort)frame.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), (ushort)frame.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(10), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(14), frame.PtsUs);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(22), (uint)frame.Payload.Length);
        frame.Payload.CopyTo(buffer, HeaderSize);
        return buffer;
    }

    public static EncodedVideoFrame Deserialize(ReadOnlySpan<byte> message)
    {
        if (!TryDeserialize(message, out var frame, out var error))
        {
            throw new InvalidDataException(error);
        }
        return frame!;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> message, out EncodedVideoFrame? frame, out string error)
    {
        frame = null;
        error = string.Empty;
        if (message.Length < HeaderSize)
        {
            error = $"视频帧长度不足: {message.Length}";
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(message) != Magic || message[2] != Version)
        {
            error = "视频帧魔数/版本不匹配";
            return false;
        }
        if (message[5] != HeaderSize)
        {
            error = $"不支持的视频帧头长度: {message[5]}";
            return false;
        }
        var codec = (VideoCodec)message[3];
        var flags = (VideoFrameFlags)message[4];
        int width = BinaryPrimitives.ReadUInt16LittleEndian(message[6..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(message[8..]);
        uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(message[10..]);
        long ptsUs = BinaryPrimitives.ReadInt64LittleEndian(message[14..]);
        uint payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(message[22..]);
        if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension)
        {
            error = $"非法分辨率: {width}x{height}";
            return false;
        }
        if (payloadLength > MaxPayload || message.Length != HeaderSize + payloadLength)
        {
            error = $"负载长度不匹配: header={payloadLength}, actual={message.Length - HeaderSize}";
            return false;
        }
        frame = new EncodedVideoFrame
        {
            Codec = codec,
            Flags = flags,
            Width = width,
            Height = height,
            Sequence = sequence,
            PtsUs = ptsUs,
            Payload = message.Slice(HeaderSize, (int)payloadLength).ToArray(),
        };
        return true;
    }

    /// <summary>统计用 CRC（合成编解码校验原始帧）。</summary>
    public static uint ComputeCrc(ReadOnlySpan<byte> data) => Crc32C.Compute(data);
}
