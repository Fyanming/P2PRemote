using System.Buffers.Binary;
using System.Text;

namespace P2PRemote.Session.Clipboard;

internal static class ClipboardWire
{
    // 公共头：magic(2) 'C''L' + version(1) + type(1) + flags(1) + clipboardId(16) = 21 字节
    public const byte Magic0 = (byte)'C';
    public const byte Magic1 = (byte)'L';
    public const byte Version = 1;
    public const int HeaderSize = 21;

    public const byte TypeOffer = 1;
    public const byte TypeChunk = 2;
    public const byte TypeAck = 3;
    public const byte TypeComplete = 4;
    public const byte TypeCancel = 5;

    public const byte AckAccepted = 0;
    public const byte AckDuplicate = 1;
    public const byte AckRejected = 2;

    public const byte CompleteOk = 0;
    public const byte CompleteHashMismatch = 1;
    public const byte CompleteTimeout = 2;

    public const byte FlagSensitive = 0x01;

    public static byte[] BuildHeader(byte type, Guid clipboardId, byte flags = 0)
    {
        byte[] buffer = new byte[HeaderSize];
        buffer[0] = Magic0;
        buffer[1] = Magic1;
        buffer[2] = Version;
        buffer[3] = type;
        buffer[4] = flags;
        clipboardId.TryWriteBytes(buffer.AsSpan(5, 16));
        return buffer;
    }

    public static bool TryParseHeader(ReadOnlySpan<byte> message, out byte type, out byte flags, out Guid clipboardId)
    {
        type = 0;
        flags = 0;
        clipboardId = Guid.Empty;
        if (message.Length < HeaderSize || message[0] != Magic0 || message[1] != Magic1 || message[2] != Version)
        {
            return false;
        }
        type = message[3];
        flags = message[4];
        clipboardId = new Guid(message.Slice(5, 16));
        return true;
    }

    public static byte[] BuildOffer(Guid clipboardId, string sourceDeviceId, ClipboardPayload payload, byte[] sha256)
    {
        byte[] sourceBytes = Encoding.UTF8.GetBytes(sourceDeviceId);
        if (sourceBytes.Length > ClipboardLimits.MaxSourceDeviceIdChars)
        {
            throw new ArgumentException("sourceDeviceId 过长", nameof(sourceDeviceId));
        }
        int totalLength = payload.Data.Length;
        int chunkCount = Math.Max(1, (totalLength + ClipboardLimits.ChunkSize - 1) / ClipboardLimits.ChunkSize);
        byte flags = payload.IsSensitive ? FlagSensitive : (byte)0;
        byte[] header = BuildHeader(TypeOffer, clipboardId, flags);
        using var ms = new MemoryStream(HeaderSize + 64 + sourceBytes.Length);
        ms.Write(header);
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(tmp, (ushort)sourceBytes.Length);
        ms.Write(tmp[..2]);
        ms.Write(sourceBytes);
        ms.WriteByte((byte)payload.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(tmp, totalLength);
        ms.Write(tmp[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(tmp, ClipboardLimits.ChunkSize);
        ms.Write(tmp[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(tmp, chunkCount);
        ms.Write(tmp[..4]);
        ms.Write(sha256);
        BinaryPrimitives.WriteInt32LittleEndian(tmp, payload.Width);
        ms.Write(tmp[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(tmp, payload.Height);
        ms.Write(tmp[..4]);
        return ms.ToArray();
    }

    public sealed record ParsedOffer(
        Guid ClipboardId,
        string SourceDeviceId,
        ClipboardContentKind Kind,
        int TotalLength,
        int ChunkSize,
        int ChunkCount,
        byte[] Sha256,
        int Width,
        int Height,
        bool IsSensitive);

    public static bool TryParseOffer(ReadOnlySpan<byte> message, out ParsedOffer? offer)
    {
        offer = null;
        if (!TryParseHeader(message, out byte type, out byte flags, out Guid clipboardId) || type != TypeOffer)
        {
            return false;
        }
        int offset = HeaderSize;
        if (message.Length < offset + 2)
        {
            return false;
        }
        int sourceLen = BinaryPrimitives.ReadUInt16LittleEndian(message.Slice(offset, 2));
        offset += 2;
        if (sourceLen <= 0 || sourceLen > ClipboardLimits.MaxSourceDeviceIdChars || message.Length < offset + sourceLen + 1 + 12 + 32 + 8)
        {
            return false;
        }
        string source = Encoding.UTF8.GetString(message.Slice(offset, sourceLen));
        offset += sourceLen;
        byte kind = message[offset++];
        int totalLength = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(offset, 4));
        offset += 4;
        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(offset, 4));
        offset += 4;
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(offset, 4));
        offset += 4;
        byte[] sha = message.Slice(offset, 32).ToArray();
        offset += 32;
        int width = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(offset, 4));
        offset += 4;
        int height = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(offset, 4));
        offset += 4;
        if (offset != message.Length)
        {
            return false;
        }
        if (kind is not ((byte)ClipboardContentKind.Text) and not ((byte)ClipboardContentKind.Png))
        {
            return false;
        }
        if (totalLength <= 0 || chunkSize <= 0 || chunkSize > ClipboardLimits.ChunkSize || chunkCount <= 0)
        {
            return false;
        }
        int expectedChunks = (totalLength + chunkSize - 1) / chunkSize;
        if (expectedChunks != chunkCount)
        {
            return false;
        }
        offer = new ParsedOffer(
            clipboardId,
            source,
            (ClipboardContentKind)kind,
            totalLength,
            chunkSize,
            chunkCount,
            sha,
            width,
            height,
            (flags & FlagSensitive) != 0);
        return true;
    }

    public static byte[] BuildChunk(Guid clipboardId, int chunkIndex, ReadOnlySpan<byte> data)
    {
        if (data.Length > ClipboardLimits.ChunkSize)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "分片超过 64KiB");
        }
        byte[] buffer = new byte[HeaderSize + 4 + data.Length];
        BuildHeader(TypeChunk, clipboardId).CopyTo(buffer, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(HeaderSize, 4), chunkIndex);
        data.CopyTo(buffer.AsSpan(HeaderSize + 4));
        return buffer;
    }

    public static bool TryParseChunk(ReadOnlySpan<byte> message, out Guid clipboardId, out int chunkIndex, out ReadOnlySpan<byte> data)
    {
        clipboardId = Guid.Empty;
        chunkIndex = 0;
        data = default;
        if (!TryParseHeader(message, out byte type, out _, out clipboardId) || type != TypeChunk)
        {
            return false;
        }
        if (message.Length < HeaderSize + 4)
        {
            return false;
        }
        int dataLen = message.Length - HeaderSize - 4;
        if (dataLen <= 0 || dataLen > ClipboardLimits.ChunkSize)
        {
            return false;
        }
        chunkIndex = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(HeaderSize, 4));
        data = message.Slice(HeaderSize + 4);
        return true;
    }

    public static byte[] BuildAck(Guid clipboardId, byte status, string? reason = null)
    {
        byte[] reasonBytes = string.IsNullOrEmpty(reason) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(reason);
        if (reasonBytes.Length > 512)
        {
            reasonBytes = reasonBytes[..512];
        }
        byte[] buffer = new byte[HeaderSize + 1 + 2 + reasonBytes.Length];
        BuildHeader(TypeAck, clipboardId).CopyTo(buffer, 0);
        buffer[HeaderSize] = status;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(HeaderSize + 1, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(buffer, HeaderSize + 3);
        return buffer;
    }

    public static bool TryParseAck(ReadOnlySpan<byte> message, out Guid clipboardId, out byte status, out string reason)
    {
        clipboardId = Guid.Empty;
        status = 0;
        reason = string.Empty;
        if (!TryParseHeader(message, out byte type, out _, out clipboardId) || type != TypeAck)
        {
            return false;
        }
        if (message.Length < HeaderSize + 3)
        {
            return false;
        }
        status = message[HeaderSize];
        int len = BinaryPrimitives.ReadUInt16LittleEndian(message.Slice(HeaderSize + 1, 2));
        if (message.Length != HeaderSize + 3 + len)
        {
            return false;
        }
        reason = len == 0 ? string.Empty : Encoding.UTF8.GetString(message.Slice(HeaderSize + 3, len));
        return true;
    }

    public static byte[] BuildComplete(Guid clipboardId, byte status)
    {
        byte[] buffer = new byte[HeaderSize + 1];
        BuildHeader(TypeComplete, clipboardId).CopyTo(buffer, 0);
        buffer[HeaderSize] = status;
        return buffer;
    }

    public static bool TryParseComplete(ReadOnlySpan<byte> message, out Guid clipboardId, out byte status)
    {
        clipboardId = Guid.Empty;
        status = 0;
        if (!TryParseHeader(message, out byte type, out _, out clipboardId) || type != TypeComplete)
        {
            return false;
        }
        if (message.Length != HeaderSize + 1)
        {
            return false;
        }
        status = message[HeaderSize];
        return true;
    }

    public static byte[] BuildCancel(Guid clipboardId)
    {
        return BuildHeader(TypeCancel, clipboardId);
    }
}
