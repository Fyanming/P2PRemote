using System.IO;
using System.Text.Json;
using P2PRemote.Update;

namespace P2PRemote.App.Host;

/// <summary>
/// 单文件自替换辅助进程入口：只接受可信 job（安装目录内受控命名、一次性令牌、父进程 PID/可执行文件校验、参数白名单），
/// 不自动提权。job.UiMode=true 时进入 WPF 进度窗口模式（下载 → 校验 → 替换 → 启动新版全程可视化），
/// 否则保持无 UI 后台替换。任意路径 job / 令牌不匹配 / 非法参数一律拒绝。
/// </summary>
public static class UpdateHelper
{
    public const string CommandFlag = "--update-helper";

    public static bool IsHelperInvocation(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], CommandFlag, StringComparison.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        if (!TryLoadValidatedJob(args, out UpdateJob? job, out int failCode, out string helperPath, out string loadError))
        {
            if (!string.IsNullOrEmpty(loadError))
            {
                WriteRejected(Path.GetDirectoryName(helperPath) ?? Path.GetTempPath(), loadError);
            }
            return failCode;
        }
        try
        {
            if (job.UiMode)
            {
                // UI 模式：主线程为 STA（Program.Main [STAThread]），直接跑 WPF 进度窗口。
                return UpdateHelperGui.Run(job, helperPath);
            }
            UpdateInstallResult result = SelfReplaceEngine.RunAsync(job).GetAwaiter().GetResult();
            return result.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            try
            {
                string errorLog = Path.Combine(Path.GetDirectoryName(helperPath) ?? Path.GetTempPath(), ".p2p-update-helper-error.log");
                File.AppendAllText(errorLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}");
            }
            catch
            {
            }
            return 1;
        }
    }

    /// <summary>加载并安全校验更新任务；成功返回 job 与辅助进程路径，失败返回退出码与原因。</summary>
    public static bool TryLoadValidatedJob(
        string[] args,
        out UpdateJob? job,
        out int failCode,
        out string helperPath,
        out string error)
    {
        job = null;
        failCode = 2;
        helperPath = string.Empty;
        error = string.Empty;
        if (!UpdateJobSecurity.TryParseHelperArgs(args, out string jobFileArg, out string token))
        {
            return false;
        }
        helperPath = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(helperPath))
        {
            return false;
        }
        string installDir = Path.GetDirectoryName(helperPath) ?? Path.GetTempPath();
        // 读取任务文件前先限制路径必须在安装目录且符合受控命名。
        if (!UpdateJobSecurity.TryValidateJobFilePath(jobFileArg, helperPath, out string jobFile, out string pathError))
        {
            error = pathError;
            failCode = 3;
            return false;
        }
        try
        {
            string json = File.ReadAllText(jobFile);
            job = JsonSerializer.Deserialize<UpdateJob>(json);
        }
        catch (Exception ex)
        {
            error = $"读取任务文件失败: {ex.Message}";
            failCode = 3;
            return false;
        }
        if (job is null)
        {
            error = "任务对象为空";
            failCode = 3;
            return false;
        }
        if (!UpdateJobSecurity.TryValidate(job, helperPath, jobFile, token, out error))
        {
            failCode = 3;
            return false;
        }
        if (!UpdateJobSecurity.TryValidateParentProcess(job, out string parentError))
        {
            error = parentError;
            failCode = 3;
            return false;
        }
        // 一次性消费 job 文件，避免重放。
        try
        {
            File.Delete(jobFile);
        }
        catch
        {
        }
        return true;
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
