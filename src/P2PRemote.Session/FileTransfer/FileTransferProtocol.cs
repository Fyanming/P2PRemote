using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.FileTransfer;

public sealed class FileTransferControl
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }

    [JsonPropertyName("transferId")]
    public int? TransferId { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("offset")]
    public long? Offset { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("overwrite")]
    public bool? Overwrite { get; set; }

    [JsonPropertyName("resume")]
    public bool? Resume { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("entries")]
    public List<FileTransferEntryDto>? Entries { get; set; }

    [JsonPropertyName("bytes")]
    public long? Bytes { get; set; }
}

public sealed class FileTransferEntryDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("isDir")]
    public bool IsDirectory { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("modified")]
    public long ModifiedUnixMs { get; set; }
}

public static class FileTransferControlTypes
{
    public const string List = "list";
    public const string ListResult = "list_result";
    public const string DownloadOpen = "download_open";
    public const string DownloadOpened = "download_opened";
    public const string DownloadEnd = "download_end";
    public const string UploadOpen = "upload_open";
    public const string UploadOpened = "upload_opened";
    public const string UploadCommit = "upload_commit";
    public const string UploadResult = "upload_result";
    public const string Mkdir = "mkdir";
    public const string MkdirResult = "mkdir_result";
    public const string Ack = "ack";
    public const string Cancel = "cancel";
    public const string Error = "error";
}

public static class FileTransferWire
{
    public const byte FrameControl = 1;
    public const byte FrameData = 2;
    private const int MaxChunkData = FileTransferLimits.ChunkSize;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static byte[] BuildControl(FileTransferControl control)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(control, JsonOptions);
        byte[] frame = new byte[1 + json.Length];
        frame[0] = FrameControl;
        json.CopyTo(frame, 1);
        return frame;
    }

    public static bool TryParseControl(ReadOnlySpan<byte> frame, out FileTransferControl? control)
    {
        control = null;
        if (frame.Length < 2 || frame[0] != FrameControl)
        {
            return false;
        }
        try
        {
            control = JsonSerializer.Deserialize<FileTransferControl>(frame[1..], JsonOptions);
            return control is not null && !string.IsNullOrEmpty(control.Type);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static byte[] BuildData(int transferId, long offset, ReadOnlySpan<byte> data)
    {
        if (data.Length <= 0 || data.Length > MaxChunkData)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "文件传输分片需为 1..64KiB");
        }
        byte[] frame = new byte[1 + 4 + 8 + data.Length];
        frame[0] = FrameData;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1, 4), transferId);
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(5, 8), offset);
        data.CopyTo(frame.AsSpan(13));
        return frame;
    }

    public static bool TryParseData(ReadOnlySpan<byte> frame, out int transferId, out long offset, out ReadOnlySpan<byte> data)
    {
        transferId = 0;
        offset = 0;
        data = default;
        if (frame.Length <= 13 || frame[0] != FrameData)
        {
            return false;
        }
        int dataLen = frame.Length - 13;
        if (dataLen > MaxChunkData)
        {
            return false;
        }
        transferId = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(1, 4));
        offset = BinaryPrimitives.ReadInt64LittleEndian(frame.Slice(5, 8));
        data = frame.Slice(13);
        return true;
    }
}
