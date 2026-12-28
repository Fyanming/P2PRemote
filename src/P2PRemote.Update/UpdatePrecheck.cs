namespace P2PRemote.Update;

public sealed class UpdatePrecheckException : Exception
{
    public UpdatePrecheckException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>下载/安装前预检：安装目录可写（探测文件写入后删除）与同卷可用空间 ≥ 更新包 + 64MiB。</summary>
public static class UpdateInstallPrecheck
{
    public const long ReserveBytes = 64L * 1024 * 1024;

    public static void Check(
        string targetExe,
        long? packageSizeBytes,
        Func<string, long>? freeSpaceProvider = null,
        bool checkWritable = true)
    {
        string target = Path.GetFullPath(targetExe);
        string dir = Path.GetDirectoryName(target) ?? throw new UpdatePrecheckException("install_dir_not_writable", "无法解析安装目录，安装目录不可写");
        if (checkWritable)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, $".p2p-write-probe-{Guid.NewGuid():N}");
                File.WriteAllBytes(probe, new byte[] { 1, 2, 3 });
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new UpdatePrecheckException("install_dir_not_writable", $"安装目录不可写：{dir}（{ex.Message}）");
            }
        }
        long required = (packageSizeBytes is > 0 ? packageSizeBytes.Value : 0) + ReserveBytes;
        long available;
        try
        {
            if (freeSpaceProvider is not null)
            {
                available = freeSpaceProvider(dir);
            }
            else
            {
                string? root = Path.GetPathRoot(dir);
                if (string.IsNullOrEmpty(root))
                {
                    return;
                }
                available = new DriveInfo(root).AvailableFreeSpace;
            }
        }
        catch
        {
            return;
        }
        if (available < required)
        {
            throw new UpdatePrecheckException(
                "disk_full",
                $"磁盘空间不足：需要 {required / 1024.0 / 1024.0:F1} MiB（含 64 MiB 预留），可用 {available / 1024.0 / 1024.0:F1} MiB");
        }
    }
}
