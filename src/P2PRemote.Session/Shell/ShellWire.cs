using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Shell;

/// <summary>
/// 远程命令行（mux 信道 4）消息类型与分帧。
/// 每条消息：type(1) + payloadLength(i32 LE) + payload(0..64 KiB)；ARQ 负责可靠有序分片/重组。
/// 控制端 → 被控端：0x01 stdin、0x02 resize、0x03 kill、0x04 open(JSON)、0x05 close。
/// 被控端 → 控制端：0x10 stdout、0x11 stderr、0x12 exited(code)、0x13 opened(JSON)、0x14 error(UTF-8)。
/// </summary>
public static class ShellWire
{
    // 控制端 → 被控端
    public const byte MsgStdin = 0x01;
    public const byte MsgResize = 0x02;
    public const byte MsgKill = 0x03;
    public const byte MsgOpen = 0x04;
    public const byte MsgClose = 0x05;

    // 被控端 → 控制端
    public const byte MsgStdout = 0x10;
    public const byte MsgStderr = 0x11;
    public const byte MsgExited = 0x12;
    public const byte MsgOpened = 0x13;
    public const byte MsgError = 0x14;

    private const int HeaderSize = 5; // type(1) + payloadLength(4)

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static bool IsClientToHost(byte type) => type is MsgStdin or MsgResize or MsgKill or MsgOpen or MsgClose;

    public static bool IsHostToClient(byte type) => type is MsgStdout or MsgStderr or MsgExited or MsgOpened or MsgError;

    /// <summary>打包一条消息；payload 允许为空。</summary>
    public static byte[] BuildFrame(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ShellLimits.MaxChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "信道 4 单条消息负载不得超过 64 KiB");
        }
        byte[] frame = new byte[HeaderSize + payload.Length];
        frame[0] = type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    /// <summary>解析消息头；长度字段与实际长度必须一致，非法返回 false。</summary>
    public static bool TryParse(ReadOnlySpan<byte> frame, out byte type, out int payloadOffset, out int payloadLength)
    {
        type = 0;
        payloadOffset = 0;
        payloadLength = 0;
        if (frame.Length < HeaderSize)
        {
            return false;
        }
        type = frame[0];
        int len = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(1, 4));
        if (len < 0 || len > ShellLimits.MaxChunkBytes || frame.Length != HeaderSize + len)
        {
            return false;
        }
        payloadOffset = HeaderSize;
        payloadLength = len;
        return true;
    }

    // ===== 0x04 open：{"cols":120,"rows":30}（可选） =====

    private sealed class OpenPayload
    {
        [JsonPropertyName("cols")]
        public int? Cols { get; set; }

        [JsonPropertyName("rows")]
        public int? Rows { get; set; }
    }

    public static byte[] BuildOpen(int? cols, int? rows)
    {
        var payload = new OpenPayload { Cols = cols, Rows = rows };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return BuildFrame(MsgOpen, json);
    }

    public static bool TryParseOpen(ReadOnlySpan<byte> payload, out int? cols, out int? rows)
    {
        cols = null;
        rows = null;
        try
        {
            OpenPayload? parsed = JsonSerializer.Deserialize<OpenPayload>(payload, JsonOptions);
            if (parsed is null)
            {
                return false;
            }
            cols = parsed.Cols;
            rows = parsed.Rows;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ===== 0x13 opened：{"ok":true,"shell":"powershell","errorCode":null,"error":null} =====

    private sealed class OpenedPayload
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("shell")]
        public string? Shell { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    public static byte[] BuildOpened(bool ok, string? shell, string? errorCode, string? error)
    {
        var payload = new OpenedPayload { Ok = ok, Shell = shell, ErrorCode = errorCode, Error = error };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return BuildFrame(MsgOpened, json);
    }

    public static bool TryParseOpened(ReadOnlySpan<byte> payload, out ShellOpenResult result)
    {
        result = new ShellOpenResult { Ok = false, ErrorCode = "protocol_error", Error = "opened 帧解析失败" };
        try
        {
            OpenedPayload? parsed = JsonSerializer.Deserialize<OpenedPayload>(payload, JsonOptions);
            if (parsed is null)
            {
                return false;
            }
            result = new ShellOpenResult { Ok = parsed.Ok, Shell = parsed.Shell, ErrorCode = parsed.ErrorCode, Error = parsed.Error };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ===== 0x02 resize：cols(i32 LE) + rows(i32 LE) =====

    public static byte[] BuildResize(int cols, int rows)
    {
        byte[] payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), cols);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), rows);
        return BuildFrame(MsgResize, payload);
    }

    public static bool TryParseResize(ReadOnlySpan<byte> payload, out int cols, out int rows)
    {
        cols = 0;
        rows = 0;
        if (payload.Length != 8)
        {
            return false;
        }
        cols = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        rows = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        return cols is >= ShellLimits.MinCols and <= ShellLimits.MaxCols &&
               rows is >= ShellLimits.MinRows and <= ShellLimits.MaxRows;
    }

    // ===== 0x12 exited：exitCode(i32 LE) =====

    public static byte[] BuildExited(int exitCode)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), exitCode);
        return BuildFrame(MsgExited, payload);
    }

    public static bool TryParseExited(ReadOnlySpan<byte> payload, out int exitCode)
    {
        exitCode = 0;
        if (payload.Length != 4)
        {
            return false;
        }
        exitCode = BinaryPrimitives.ReadInt32LittleEndian(payload);
        return true;
    }

    // ===== 0x14 error：UTF-8 文本 =====

    public static byte[] BuildError(string message)
    {
        return BuildFrame(MsgError, Encoding.UTF8.GetBytes(message));
    }

    public static string ParseError(ReadOnlySpan<byte> payload) => Encoding.UTF8.GetString(payload);
}
