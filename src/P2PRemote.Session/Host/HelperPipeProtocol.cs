using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

/// <summary>服务 ↔ 桌面助手本地 IPC 帧类型（见 docs/specs/autostart-architecture.md 6.3）。</summary>
public enum HelperMessageType : ushort
{
    HelperHello = 1,
    ServiceHelloAck = 2,
    Heartbeat = 3,
    DesktopState = 4,
    SessionConfig = 5,
    VideoStart = 6,
    VideoReady = 7,
    VideoStop = 8,
    VideoFrame = 9,
    VideoKeyframe = 10,
    VideoCredit = 11,
    InputEvent = 12,
    InputRelease = 13,
    DisplayRequest = 14,
    DisplayResult = 15,
    ClipboardOffer = 16,
    ClipboardApply = 17,
    ClipboardAck = 18,
    StatusSnapshot = 19,
    Shutdown = 20,
    Error = 21,
}

[Flags]
public enum HelperPipeFlags : ushort
{
    None = 0,
    Response = 0x0001,
    Error = 0x0002,
    KeyFrame = 0x0004,
}

public sealed class HelperPipeFrame
{
    public HelperMessageType Type { get; init; }
    public HelperPipeFlags Flags { get; init; }
    public uint Generation { get; init; }
    public ulong RequestId { get; init; }
    public ulong Sequence { get; init; }
    public byte[] Payload { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// 36 字节小端帧头 + 负载：
/// magic "PPHI"(4) version(2) type(2) flags(2) reserved(2) generation(4) requestId(8) sequence(8) payloadLength(4)。
/// 纯协议实现放在 Session 工程，便于跨平台单测；Windows 管道读写在 App/Autostart。
/// </summary>
public static class HelperPipeProtocol
{
    public const int HeaderSize = 36;
    public const int MaxPayloadLength = 16 * 1024 * 1024;
    public const ushort CurrentVersion = 1;
    public static ReadOnlySpan<byte> Magic => "PPHI"u8;

    public static byte[] Encode(HelperPipeFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Payload.Length > MaxPayloadLength)
        {
            throw new InvalidDataException($"IPC 负载超过上限: {frame.Payload.Length} > {MaxPayloadLength}");
        }
        byte[] buffer = new byte[HeaderSize + frame.Payload.Length];
        EncodeHeader(frame, buffer.AsSpan(0, HeaderSize));
        frame.Payload.CopyTo(buffer, HeaderSize);
        return buffer;
    }

    public static void EncodeHeader(HelperPipeFrame frame, Span<byte> header)
    {
        if (header.Length < HeaderSize)
        {
            throw new ArgumentException("帧头缓冲区不足", nameof(header));
        }
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4, 2), CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), (ushort)frame.Type);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(8, 2), (ushort)frame.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(10, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12, 4), frame.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(16, 8), frame.RequestId);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(24, 8), frame.Sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(32, 4), (uint)frame.Payload.Length);
    }

    public static bool TryDecodeHeader(ReadOnlySpan<byte> header, out HelperMessageType type, out HelperPipeFlags flags,
        out uint generation, out ulong requestId, out ulong sequence, out int payloadLength, out string? error)
    {
        type = default;
        flags = default;
        generation = 0;
        requestId = 0;
        sequence = 0;
        payloadLength = 0;
        error = null;
        if (header.Length < HeaderSize)
        {
            error = "帧头不足 36 字节";
            return false;
        }
        if (!header[..4].SequenceEqual(Magic))
        {
            error = "帧魔数不匹配";
            return false;
        }
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4, 2));
        if (version != CurrentVersion)
        {
            error = $"IPC 协议版本不匹配: {version}";
            return false;
        }
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(10, 2));
        if (reserved != 0)
        {
            error = $"保留字段必须为 0: {reserved}";
            return false;
        }
        type = (HelperMessageType)BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2));
        flags = (HelperPipeFlags)BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(8, 2));
        generation = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
        requestId = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(16, 8));
        sequence = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(24, 8));
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(32, 4));
        if (length > MaxPayloadLength)
        {
            error = $"IPC 负载超限: {length}";
            return false;
        }
        payloadLength = (int)length;
        return true;
    }

    public static async Task WriteFrameAsync(Stream stream, HelperPipeFrame frame, SemaphoreSlim? writeLock, CancellationToken ct = default)
    {
        byte[] bytes = Encode(frame);
        if (writeLock is not null)
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock?.Release();
        }
    }

    public static async Task<HelperPipeFrame?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] header = new byte[HeaderSize];
        int headerRead = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }
        if (headerRead < HeaderSize)
        {
            throw new InvalidDataException("IPC 连接在帧头中途关闭");
        }
        if (!TryDecodeHeader(header, out HelperMessageType type, out HelperPipeFlags flags, out uint generation,
                out ulong requestId, out ulong sequence, out int payloadLength, out string? error))
        {
            throw new InvalidDataException(error ?? "IPC 帧头非法");
        }
        byte[] payload = payloadLength == 0 ? Array.Empty<byte>() : new byte[payloadLength];
        if (payloadLength > 0)
        {
            int read = await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
            if (read < payloadLength)
            {
                throw new InvalidDataException("IPC 连接在负载中途关闭");
            }
        }
        return new HelperPipeFrame
        {
            Type = type,
            Flags = flags,
            Generation = generation,
            RequestId = requestId,
            Sequence = sequence,
            Payload = payload,
        };
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] EncodeJson<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    public static T? DecodeJson<T>(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            return default;
        }
        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }
}

public static class HelperPipeNames
{
    public const string HelperPrefix = "P2PRemote.Helper.";
    public const string ServiceControlPrefix = "P2PRemote.ServiceControl.";

    public static string Helper(string instanceHash, uint generation) => $"{HelperPrefix}{instanceHash}.{generation}";
    public static string ServiceControl(string instanceHash) => $"{ServiceControlPrefix}{instanceHash}";
}

// ===== JSON 载荷 DTO =====

public sealed class HelperHelloPayload
{
    public int IpcVersion { get; set; } = HelperPipeProtocol.CurrentVersion;
    public string AppVersion { get; set; } = string.Empty;
    public int SessionId { get; set; }
    public uint Generation { get; set; }
    public string PipeNonce { get; set; } = string.Empty;
    public string? DesktopName { get; set; }
    public string TokenUser { get; set; } = "SYSTEM";
    public string[] Capabilities { get; set; } = Array.Empty<string>();
}

public sealed class HelperOptionsPayload
{
    public int Fps { get; set; } = 60;
    public long BitrateBps { get; set; } = 20_000_000;
    public int KeyFrameInterval { get; set; } = 120;
    public bool PreferHardware { get; set; } = true;
}

public sealed class ServiceHelloAckPayload
{
    public int IpcVersion { get; set; } = HelperPipeProtocol.CurrentVersion;
    public uint Generation { get; set; }
    public HelperOptionsPayload Options { get; set; } = new();
    public string DisplayJournalPath { get; set; } = string.Empty;
    public bool InputEnabled { get; set; } = true;
    public bool ClipboardEnabled { get; set; } = true;
}

public sealed class SessionConfigPayload
{
    public HelperOptionsPayload? Options { get; set; }
    public bool DisplayRefresh { get; set; }
    public bool? SessionActive { get; set; }
    public bool? InputEnabled { get; set; }
    public bool? ClipboardEnabled { get; set; }
}

public sealed class HeartbeatPayload
{
    public long TimestampMs { get; set; }
}

public sealed class DesktopStatePayload
{
    public string State { get; set; } = "no_desktop";
    public string? Reason { get; set; }
    public string DesktopKind { get; set; } = "none";
    public string? DesktopName { get; set; }
    public bool SecureDesktop { get; set; }
    public string CaptureSource { get; set; } = "none";
    public DisplayState? Display { get; set; }
    public bool InputAvailable { get; set; }
    public bool ClipboardAvailable { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    /// <summary>同一助手世代内的桌面世代号：输入桌面切换/编码器重建/分辨率变化递增，用于服务检测 active→active 变化与丢失中间态。</summary>
    public long DesktopGeneration { get; set; }
    public string? Codec { get; set; }
    public bool Hardware { get; set; }
    public string? Encoder { get; set; }
    public string? FallbackReason { get; set; }
}

public sealed class VideoStartPayload
{
    public int SessionId { get; set; }
    public uint Generation { get; set; }
    public HelperOptionsPayload Options { get; set; } = new();
}

public sealed class VideoReadyPayload
{
    public uint Generation { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public string Codec { get; set; } = "H264";
    public string Encoder { get; set; } = string.Empty;
    public bool Hardware { get; set; }
    public string? FallbackReason { get; set; }
    public string CaptureSource { get; set; } = "none";
    public string DesktopKind { get; set; } = "none";
}

public sealed class VideoStopPayload
{
    public string? Reason { get; set; }
}

public sealed class VideoCreditPayload
{
    public int Frames { get; set; }
    public int Bytes { get; set; }
}

public sealed class DisplayRequestPayload
{
    public string RequestId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? RefreshHz { get; set; }
    public int? ScalePercent { get; set; }
    public bool? Enabled { get; set; }
    public bool? MonitorOff { get; set; }
    /// <summary>set_monitor 目标显示器序号（list_monitors 顺序）。</summary>
    public int? MonitorIndex { get; set; }
}

public sealed class DisplayResultPayload
{
    public string RequestId { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public DisplayState? Display { get; set; }
    /// <summary>list_monitors 回执：被控端显示器列表。</summary>
    public DisplayMonitor[]? Monitors { get; set; }
}

public sealed class ClipboardAckPayload
{
    public string RequestId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Reason { get; set; }
}

public sealed class StatusSnapshotPayload
{
    public string CaptureSource { get; set; } = "none";
    public string DesktopKind { get; set; } = "none";
    public uint Generation { get; set; }
    public bool InputAvailable { get; set; }
    public bool ClipboardAvailable { get; set; }
    public string? LastError { get; set; }
}

public sealed class ShutdownPayload
{
    public string? Reason { get; set; }
}

public sealed class ErrorPayload
{
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool Fatal { get; set; }
}

// ===== 二进制载荷 =====

/// <summary>video_frame 载荷：seq u64, ptsUs i64, flags u16, codec u8, reserved u8, width u32, height u32, bytes。</summary>
public static class HelperVideoFramePayload
{
    public const int HeaderSize = 28;

    public static byte[] Encode(EncodedVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        byte[] buffer = new byte[HeaderSize + frame.Payload.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(0, 8), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8, 8), frame.PtsUs);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(16, 2), (ushort)frame.Flags);
        buffer[18] = (byte)frame.Codec;
        buffer[19] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20, 4), (uint)frame.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24, 4), (uint)frame.Height);
        frame.Payload.CopyTo(buffer, HeaderSize);
        return buffer;
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out EncodedVideoFrame? frame, out string? error)
    {
        frame = null;
        error = null;
        if (payload.Length < HeaderSize)
        {
            error = "video_frame 载荷不足";
            return false;
        }
        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
        long pts = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(8, 8));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(16, 2));
        byte codec = payload[18];
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(20, 4));
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(24, 4));
        if (codec == 0 || width == 0 || height == 0 || width > 16384 || height > 16384)
        {
            error = $"video_frame 元数据非法 codec={codec} {width}x{height}";
            return false;
        }
        byte[] data = payload[HeaderSize..].ToArray();
        frame = new EncodedVideoFrame
        {
            Sequence = (uint)seq,
            PtsUs = pts,
            Flags = (VideoFrameFlags)(flags & (ushort)0xFF),
            Codec = (VideoCodec)codec,
            Width = (int)width,
            Height = (int)height,
            Payload = data,
        };
        return true;
    }
}

/// <summary>clipboard_offer / clipboard_apply 载荷：kind(1) flags(1) totalLength(4) sha256(32) data。</summary>
public static class HelperClipboardPayload
{
    public const int HeaderSize = 38;
    public const byte FlagSensitive = 0x01;

    public static byte[] Encode(ClipboardPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Data.Length > ClipboardLimits.MaxPngBytes)
        {
            throw new InvalidDataException("剪贴板载荷超过 IPC 限制");
        }
        byte[] buffer = new byte[HeaderSize + payload.Data.Length];
        buffer[0] = (byte)payload.Kind;
        buffer[1] = payload.IsSensitive ? FlagSensitive : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(2, 4), payload.Data.Length);
        byte[] hash = SHA256.HashData(payload.Data);
        hash.CopyTo(buffer, 6);
        payload.Data.CopyTo(buffer, HeaderSize);
        return buffer;
    }

    public static bool TryDecode(ReadOnlySpan<byte> buffer, out ClipboardPayload? payload, out string? error)
    {
        payload = null;
        error = null;
        if (buffer.Length < HeaderSize)
        {
            error = "剪贴板 IPC 载荷不足";
            return false;
        }
        byte kind = buffer[0];
        bool sensitive = (buffer[1] & FlagSensitive) != 0;
        int totalLength = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(2, 4));
        if (totalLength < 0 || totalLength > ClipboardLimits.MaxPngBytes || HeaderSize + totalLength != buffer.Length)
        {
            error = "剪贴板 IPC 长度非法";
            return false;
        }
        ReadOnlySpan<byte> data = buffer.Slice(HeaderSize, totalLength);
        byte[] expected = SHA256.HashData(data);
        if (!expected.AsSpan().SequenceEqual(buffer.Slice(6, 32)))
        {
            error = "剪贴板 IPC 哈希不匹配";
            return false;
        }
        byte[] copy = data.ToArray();
        if (kind == (byte)ClipboardContentKind.Text)
        {
            if (copy.Length > ClipboardLimits.MaxTextBytes)
            {
                error = "剪贴板文本超过 1MiB";
                return false;
            }
            payload = new ClipboardPayload { Kind = ClipboardContentKind.Text, Data = copy, IsSensitive = sensitive };
            return true;
        }
        if (kind == (byte)ClipboardContentKind.Png)
        {
            var png = new ClipboardPayload { Kind = ClipboardContentKind.Png, Data = copy, IsSensitive = sensitive };
            if (!ClipboardValidation.TryValidate(png, out string validationError, out int width, out int height))
            {
                error = $"剪贴板 PNG 校验失败: {validationError}";
                return false;
            }
            payload = new ClipboardPayload { Kind = ClipboardContentKind.Png, Data = copy, IsSensitive = sensitive, Width = width, Height = height };
            return true;
        }
        error = $"未知剪贴板类型: {kind}";
        return false;
    }
}
