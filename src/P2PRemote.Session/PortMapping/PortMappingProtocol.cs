using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.PortMapping;

public sealed class PortMappingControl
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }

    [JsonPropertyName("mappingId")]
    public string? MappingId { get; set; }

    [JsonPropertyName("targetHost")]
    public string? TargetHost { get; set; }

    [JsonPropertyName("targetPort")]
    public int? TargetPort { get; set; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [JsonPropertyName("nonLoopbackAuthorized")]
    public bool? NonLoopbackAuthorized { get; set; }

    [JsonPropertyName("streamId")]
    public int? StreamId { get; set; }

    [JsonPropertyName("credit")]
    public int? Credit { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }
}

public static class PortMappingControlTypes
{
    public const string MapRegister = "map_register";
    public const string MapResult = "map_result";
    public const string MapUpdate = "map_update";
    public const string MapUnregister = "map_unregister";
    public const string StreamOpen = "stream_open";
    public const string StreamOpenResult = "stream_open_result";
    public const string StreamWindow = "stream_window";
    public const string StreamClose = "stream_close";
}

public static class PortMappingWire
{
    public const byte FrameControl = 1;
    public const byte FrameData = 2;
    public const int DataHeaderSize = 1 + 4 + 4; // type + streamId + length

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static byte[] BuildControl(PortMappingControl control)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(control, JsonOptions);
        byte[] frame = new byte[1 + json.Length];
        frame[0] = FrameControl;
        json.CopyTo(frame, 1);
        return frame;
    }

    public static bool TryParseControl(ReadOnlySpan<byte> frame, out PortMappingControl? control)
    {
        control = null;
        if (frame.Length < 2 || frame[0] != FrameControl)
        {
            return false;
        }
        try
        {
            control = JsonSerializer.Deserialize<PortMappingControl>(frame[1..], JsonOptions);
            return control is not null && !string.IsNullOrEmpty(control.Type);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static byte[] BuildData(int streamId, ReadOnlySpan<byte> data)
    {
        if (data.Length <= 0 || data.Length > PortMappingLimits.MaxChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "端口映射分片需为 1..16KiB");
        }
        byte[] frame = new byte[DataHeaderSize + data.Length];
        frame[0] = FrameData;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1, 4), streamId);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5, 4), data.Length);
        data.CopyTo(frame.AsSpan(DataHeaderSize));
        return frame;
    }

    public static bool TryParseData(ReadOnlySpan<byte> frame, out int streamId, out int dataOffset, out int dataLength)
    {
        streamId = 0;
        dataOffset = 0;
        dataLength = 0;
        if (frame.Length < DataHeaderSize + 1 || frame[0] != FrameData)
        {
            return false;
        }
        int len = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(5, 4));
        if (len <= 0 || len > PortMappingLimits.MaxChunkBytes || frame.Length != DataHeaderSize + len)
        {
            return false;
        }
        streamId = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(1, 4));
        dataOffset = DataHeaderSize;
        dataLength = len;
        return true;
    }
}
