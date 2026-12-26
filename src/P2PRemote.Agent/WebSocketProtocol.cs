using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace P2PRemote.Agent;

/// <summary>最小 RFC6455 WebSocket 服务端帧编解码（仅本机回环事件推送使用）。</summary>
internal static class WebSocketProtocol
{
    public const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    public const int OpcodeContinuation = 0x0;
    public const int OpcodeText = 0x1;
    public const int OpcodeBinary = 0x2;
    public const int OpcodeClose = 0x8;
    public const int OpcodePing = 0x9;
    public const int OpcodePong = 0xA;

    public static string ComputeAcceptKey(string key)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptGuid));
        return Convert.ToBase64String(hash);
    }

    public static byte[] BuildFrame(int opcode, ReadOnlySpan<byte> payload, bool fin = true)
    {
        int headerLen = 2;
        if (payload.Length >= 126 && payload.Length <= ushort.MaxValue)
        {
            headerLen += 2;
        }
        else if (payload.Length > ushort.MaxValue)
        {
            headerLen += 8;
        }
        byte[] frame = new byte[headerLen + payload.Length];
        frame[0] = (byte)((fin ? 0x80 : 0) | (opcode & 0x0F));
        if (payload.Length < 126)
        {
            frame[1] = (byte)payload.Length;
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            frame[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)payload.Length);
        }
        else
        {
            frame[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2, 8), (ulong)payload.Length);
        }
        payload.CopyTo(frame.AsSpan(headerLen));
        return frame;
    }

    public static byte[] BuildCloseFrame(int code, string? reason = null)
    {
        byte[] reasonBytes = Encoding.UTF8.GetBytes(reason ?? string.Empty);
        byte[] payload = new byte[2 + reasonBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)code);
        reasonBytes.CopyTo(payload, 2);
        return BuildFrame(OpcodeClose, payload);
    }

    public static async Task<(bool Ok, int Opcode, bool Fin, byte[] Payload)> ReadFrameAsync(Stream stream, int maxPayloadBytes, CancellationToken ct)
    {
        byte[] header = new byte[2];
        if (!await ReadExactlyOrEofAsync(stream, header, ct).ConfigureAwait(false))
        {
            return (false, 0, false, Array.Empty<byte>());
        }
        bool fin = (header[0] & 0x80) != 0;
        int opcode = header[0] & 0x0F;
        bool masked = (header[1] & 0x80) != 0;
        long length = header[1] & 0x7F;
        if (length == 126)
        {
            byte[] ext = new byte[2];
            if (!await ReadExactlyOrEofAsync(stream, ext, ct).ConfigureAwait(false))
            {
                return (false, 0, false, Array.Empty<byte>());
            }
            length = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (length == 127)
        {
            byte[] ext = new byte[8];
            if (!await ReadExactlyOrEofAsync(stream, ext, ct).ConfigureAwait(false))
            {
                return (false, 0, false, Array.Empty<byte>());
            }
            length = (long)BinaryPrimitives.ReadUInt64BigEndian(ext);
        }
        if (!masked || length < 0 || length > maxPayloadBytes)
        {
            return (false, opcode, fin, Array.Empty<byte>());
        }
        byte[] mask = new byte[4];
        if (!await ReadExactlyOrEofAsync(stream, mask, ct).ConfigureAwait(false))
        {
            return (false, 0, false, Array.Empty<byte>());
        }
        byte[] payload = new byte[(int)length];
        if (length > 0 && !await ReadExactlyOrEofAsync(stream, payload, ct).ConfigureAwait(false))
        {
            return (false, 0, false, Array.Empty<byte>());
        }
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] ^= mask[i & 3];
        }
        return (true, opcode, fin, payload);
    }

    private static async Task<bool> ReadExactlyOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }
            offset += n;
        }
        return true;
    }
}
