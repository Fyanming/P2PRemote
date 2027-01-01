namespace P2PRemote.Session.FileTransfer;

public enum FileTransferDirection
{
    Upload,
    Download,
}

public static class FileTransferLimits
{
    public const int ChunkSize = 64 * 1024; // 64 KiB
    public const long TransferWindowBytes = 2 * 1024 * 1024; // 2 MiB
    public const long DefaultMaxFileSizeBytes = 4L * 1024 * 1024 * 1024; // 4 GiB
    public const int DefaultMaxListingEntries = 10_000;
    public const int DefaultMaxConcurrentTransfers = 4;
    public const int MaxPathDepth = 32;
    public const int MaxFileNameBytes = 255;
    public const string PartSuffix = ".p2premote-part";
    /// <summary>控制请求（list/mkdir/download_open/upload_open）发送+等待响应的总超时。</summary>
    public const int RequestTimeoutSeconds = 20;
}

public sealed class FileTransferHostOptions
{
    public bool Enabled { get; init; } = true;
    /// <summary>被控端允许访问的根目录；所有相对路径都限制在该目录内（防目录穿越/符号链接逃逸）。</summary>
    public string RootDirectory { get; init; } = string.Empty;
    public bool AllowDownload { get; init; } = true;
    public bool AllowUpload { get; init; } = true;
    public bool AllowMkdir { get; init; } = true;
    public long MaxFileSizeBytes { get; init; } = FileTransferLimits.DefaultMaxFileSizeBytes;
    public int MaxListingEntries { get; init; } = FileTransferLimits.DefaultMaxListingEntries;
    public int MaxConcurrentTransfers { get; init; } = FileTransferLimits.DefaultMaxConcurrentTransfers;
    public int MaxPathDepth { get; init; } = FileTransferLimits.MaxPathDepth;
}

public sealed record FileTransferEntry(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long Size,
    long ModifiedUnixMs);

public sealed record FileListResult(
    bool Ok,
    string Path,
    IReadOnlyList<FileTransferEntry> Entries,
    string? Error = null,
    string? ErrorCode = null);

public readonly record struct FileTransferProgress(
    FileTransferDirection Direction,
    string Path,
    long BytesTransferred,
    long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp(BytesTransferred * 100.0 / TotalBytes, 0, 100) : 0;
}

public sealed class FileTransferException : Exception
{
    public FileTransferException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

public static class FileTransferPaths
{
    /// <summary>把目录和文件名组合成协议使用的 '/' 相对路径。</summary>
    public static string Combine(string? directory, string name)
    {
        string dir = (directory ?? string.Empty).Replace('\\', '/').Trim('/');
        string cleanName = name.Replace('\\', '/').Trim('/');
        return dir.Length == 0 ? cleanName : $"{dir}/{cleanName}";
    }

    public static string Parent(string path)
    {
        string normalized = (path ?? string.Empty).Replace('\\', '/').Trim('/');
        int slash = normalized.LastIndexOf('/');
        return slash <= 0 ? string.Empty : normalized[..slash];
    }

    public static string FileName(string path)
    {
        string normalized = (path ?? string.Empty).Replace('\\', '/').Trim('/');
        int slash = normalized.LastIndexOf('/');
        return slash < 0 ? normalized : normalized[(slash + 1)..];
    }
}
