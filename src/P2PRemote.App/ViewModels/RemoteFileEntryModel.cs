namespace P2PRemote.App.ViewModels;

public sealed class RemoteFileEntryModel
{
    public required string Name { get; init; }
    public required string RelativePath { get; init; }
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public long ModifiedUnixMs { get; init; }

    public string KindText => IsDirectory ? "目录" : "文件";
    public string SizeText => IsDirectory ? "—" : FormatSize(Size);
    public string ModifiedText => ModifiedUnixMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(ModifiedUnixMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "—";

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        double kb = bytes / 1024.0;
        if (kb < 1024)
        {
            return $"{kb:F1} KB";
        }
        double mb = kb / 1024.0;
        if (mb < 1024)
        {
            return $"{mb:F1} MB";
        }
        return $"{mb / 1024.0:F2} GB";
    }
}

public sealed class PortMappingRow
{
    public required string MappingId { get; init; }
    public required bool Enabled { get; init; }
    public required string LocalText { get; init; }
    public required string TargetText { get; init; }
    public required string StatusText { get; init; }
    public required string StatsText { get; init; }
    public required string ErrorText { get; init; }
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public string ToggleText => Enabled ? "停用" : "启用";
}
