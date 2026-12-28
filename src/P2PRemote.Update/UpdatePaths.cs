using System.Text.Json;

namespace P2PRemote.Update;

/// <summary>更新相关本地路径布局（数据目录下的 updates/）。</summary>
public sealed class UpdatePaths
{
    public UpdatePaths(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("数据目录不能为空", nameof(dataDirectory));
        }
        DataDirectory = Path.GetFullPath(dataDirectory);
        UpdatesDirectory = Path.Combine(DataDirectory, "updates");
        StagingDirectory = Path.Combine(UpdatesDirectory, "staging");
        JobsDirectory = Path.Combine(UpdatesDirectory, "jobs");
        InstallIdFile = Path.Combine(DataDirectory, "install_id");
        ResultFile = Path.Combine(UpdatesDirectory, "result.json");
        LogFile = Path.Combine(UpdatesDirectory, "helper.log");
    }

    public string DataDirectory { get; }
    public string UpdatesDirectory { get; }
    public string StagingDirectory { get; }
    public string JobsDirectory { get; }
    public string InstallIdFile { get; }
    public string ResultFile { get; }
    public string LogFile { get; }

    public string StagedExePath(string version) =>
        Path.Combine(StagingDirectory, Sanitize(version), "P2PRemote.App.exe");

    public string HelperExePath => Path.Combine(UpdatesDirectory, "P2PRemote.App.updater.exe");

    public string JobFilePath(string jobId) => Path.Combine(JobsDirectory, $"job-{jobId}.json");

    private static string Sanitize(string value)
    {
        char[] chars = value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    /// <summary>匿名安装标识（不关联账号/设备），首次生成后持久化。</summary>
    public string LoadOrCreateInstallId(out bool created)
    {
        created = false;
        try
        {
            if (File.Exists(InstallIdFile))
            {
                string existing = File.ReadAllText(InstallIdFile).Trim();
                if (existing.Length is >= 8 and <= 128)
                {
                    return existing;
                }
            }
        }
        catch
        {
        }
        Directory.CreateDirectory(DataDirectory);
        string id = Guid.NewGuid().ToString("D").ToLowerInvariant();
        try
        {
            File.WriteAllText(InstallIdFile, id);
        }
        catch
        {
        }
        created = true;
        return id;
    }

    public UpdateInstallResult? TryReadInstallResult()
    {
        try
        {
            if (!File.Exists(ResultFile))
            {
                return null;
            }
            string json = File.ReadAllText(ResultFile);
            return JsonSerializer.Deserialize<UpdateInstallResult>(json);
        }
        catch
        {
            return null;
        }
    }

    public void WriteInstallResult(UpdateInstallResult result)
    {
        try
        {
            Directory.CreateDirectory(UpdatesDirectory);
            string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
            string tmp = ResultFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ResultFile, overwrite: true);
        }
        catch
        {
        }
    }

    public void DeleteInstallResult()
    {
        try
        {
            if (File.Exists(ResultFile))
            {
                File.Delete(ResultFile);
            }
        }
        catch
        {
        }
    }
}
