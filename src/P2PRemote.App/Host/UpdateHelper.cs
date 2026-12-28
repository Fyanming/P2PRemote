using System.IO;
using System.Text.Json;
using P2PRemote.Update;

namespace P2PRemote.App.Host;

/// <summary>
/// 单文件自替换辅助进程入口：只接受可信 job（安装目录内受控命名、一次性令牌、父进程 PID/可执行文件校验、参数白名单），
/// 不联网、不启动 WPF、不显示控制台窗口、不自动提权。任意路径 job / 令牌不匹配 / 非法参数一律拒绝。
/// </summary>
public static class UpdateHelper
{
    public const string CommandFlag = "--update-helper";

    public static bool IsHelperInvocation(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], CommandFlag, StringComparison.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        if (!UpdateJobSecurity.TryParseHelperArgs(args, out string jobFileArg, out string token))
        {
            return 2;
        }
        string helperPath = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(helperPath))
        {
            return 2;
        }
        string installDir = Path.GetDirectoryName(helperPath) ?? Path.GetTempPath();
        // 读取任务文件前先限制路径必须在安装目录且符合受控命名。
        if (!UpdateJobSecurity.TryValidateJobFilePath(jobFileArg, helperPath, out string jobFile, out string pathError))
        {
            WriteRejected(installDir, pathError);
            return 3;
        }
        UpdateJob? job;
        try
        {
            string json = File.ReadAllText(jobFile);
            job = JsonSerializer.Deserialize<UpdateJob>(json);
        }
        catch (Exception ex)
        {
            WriteRejected(installDir, $"读取任务文件失败: {ex.Message}");
            return 3;
        }
        if (job is null)
        {
            WriteRejected(installDir, "任务对象为空");
            return 3;
        }
        if (!UpdateJobSecurity.TryValidate(job, helperPath, jobFile, token, out string error))
        {
            WriteRejected(installDir, error);
            return 3;
        }
        if (!UpdateJobSecurity.TryValidateParentProcess(job, out string parentError))
        {
            WriteRejected(installDir, parentError);
            return 3;
        }
        // 一次性消费 job 文件，避免重放。
        try
        {
            File.Delete(jobFile);
        }
        catch
        {
        }
        try
        {
            UpdateInstallResult result = SelfReplaceEngine.RunAsync(job).GetAwaiter().GetResult();
            return result.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            try
            {
                string errorLog = Path.Combine(installDir, ".p2p-update-helper-error.log");
                File.AppendAllText(errorLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}");
            }
            catch
            {
            }
            return 1;
        }
    }

    private static void WriteRejected(string installDir, string reason)
    {
        try
        {
            string rejectedLog = Path.Combine(installDir, ".p2p-update-rejected.log");
            File.AppendAllText(rejectedLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 拒绝不可信更新任务: {reason}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
