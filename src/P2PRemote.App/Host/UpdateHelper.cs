using System.IO;
using System.Text.Json;
using P2PRemote.Update;

namespace P2PRemote.App.Host;

/// <summary>
/// 单文件自替换辅助进程入口：由复制出来的当前 exe 以 --update-helper &lt;job.json&gt; 启动。
/// 不联网、不启动 WPF、不显示控制台窗口、不自动提权。
/// </summary>
public static class UpdateHelper
{
    public const string CommandFlag = "--update-helper";

    public static bool IsHelperInvocation(string[] args) =>
        args.Length >= 2 && string.Equals(args[0], CommandFlag, StringComparison.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        string? jobFile = args.Length >= 2 ? args[1] : null;
        if (string.IsNullOrWhiteSpace(jobFile))
        {
            return 2;
        }
        try
        {
            string json = File.ReadAllText(jobFile);
            UpdateJob? job = JsonSerializer.Deserialize<UpdateJob>(json);
            if (job is null)
            {
                return 2;
            }
            UpdateInstallResult result = SelfReplaceEngine.RunAsync(job).GetAwaiter().GetResult();
            return result.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(jobFile))
                {
                    File.AppendAllText(jobFile + ".error.log", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}");
                }
            }
            catch
            {
            }
            return 1;
        }
    }
}
