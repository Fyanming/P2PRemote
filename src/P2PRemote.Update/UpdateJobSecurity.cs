using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace P2PRemote.Update;

/// <summary>
/// 辅助替换进程可信任务校验：仅接受安装目录内受控 job 文件、与辅助 exe 同目录且同名的目标 exe、
/// 一次性令牌哈希匹配、父进程 PID/可执行文件校验、重启参数白名单；拒绝任意路径替换与启动。
/// </summary>
public static class UpdateJobSecurity
{
    private static readonly HashSet<string> AllowedRestartFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--agent", "--service", "--headless", "--minimized", "--config", "--log-file", "--policy",
        "--ask-answer", "--seconds", "--record-input", "--test-echo-port", "--test-clipboard-text",
        "--smoke-test", "--no-autostart", "--update-base-url", "--update-channel", "--no-update-check",
    };

    private static readonly HashSet<string> AllowedSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "agent", "agent-host", "service",
    };

    private static readonly HashSet<string> FlagValueRequired = new(StringComparer.OrdinalIgnoreCase)
    {
        "--config", "--log-file", "--policy", "--ask-answer", "--seconds",
        "--test-echo-port", "--test-clipboard-text", "--update-base-url", "--update-channel",
    };

    private static readonly HashSet<string> FlagWithOptionalValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "--smoke-test",
    };

    public static string ComputeTokenHash(string token)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string InstallDirForHelper(string helperPath)
    {
        string helper = Path.GetFullPath(helperPath);
        return Path.GetDirectoryName(helper) ?? throw new InvalidOperationException("无法解析辅助进程安装目录");
    }

    public static string JobFilePathFor(string targetExe, string jobId)
    {
        string target = Path.GetFullPath(targetExe);
        string dir = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("无法解析安装目录");
        return Path.Combine(dir, $".p2p-update-job-{jobId}.json");
    }

    public static string StagedCopyPathFor(string targetExe, string jobId)
    {
        string target = Path.GetFullPath(targetExe);
        string dir = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("无法解析安装目录");
        return Path.Combine(dir, $".p2p-update-{jobId}.staged.exe");
    }

    public static string HealthFilePathFor(string targetExe, string jobId)
    {
        string target = Path.GetFullPath(targetExe);
        string dir = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("无法解析安装目录");
        return Path.Combine(dir, $".p2p-update-health-{jobId}.txt");
    }

    public static string UpdatesResultPathFor(string targetExe) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(targetExe)) ?? throw new InvalidOperationException("无法解析安装目录"), "updates", "result.json");

    public static string UpdatesLogPathFor(string targetExe) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(targetExe)) ?? throw new InvalidOperationException("无法解析安装目录"), "updates", "helper.log");

    /// <summary>校验辅助进程命令行参数白名单；仅允许 --update-helper &lt;job&gt; --update-token &lt;token&gt;。</summary>
    public static bool TryParseHelperArgs(string[] args, out string jobFile, out string token)
    {
        jobFile = string.Empty;
        token = string.Empty;
        if (args.Length != 4)
        {
            return false;
        }
        if (!string.Equals(args[0], "--update-helper", StringComparison.Ordinal)
            || !string.Equals(args[2], "--update-token", StringComparison.Ordinal))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[3]) || args[3].Length < 32)
        {
            return false;
        }
        jobFile = args[1];
        token = args[3];
        return true;
    }

    /// <summary>读取 job 文件前先校验其路径限定在辅助进程安装目录且符合受控命名，避免任意文件读取/写拒绝日志越界。</summary>
    public static bool TryValidateJobFilePath(
        string jobFileArgument,
        string helperPath,
        out string jobFile,
        out string error)
    {
        jobFile = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(jobFileArgument) || string.IsNullOrWhiteSpace(helperPath))
        {
            error = "任务文件参数为空";
            return false;
        }
        string installDir;
        try
        {
            installDir = InstallDirForHelper(helperPath);
        }
        catch (Exception ex)
        {
            error = $"无法解析安装目录：{ex.Message}";
            return false;
        }
        string helperName = Path.GetFileName(Path.GetFullPath(helperPath));
        if (!helperName.EndsWith(".updater.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "辅助进程文件名非法（必须为 <目标名>.updater.exe）";
            return false;
        }
        string full;
        try
        {
            full = Path.GetFullPath(jobFileArgument);
        }
        catch (Exception ex)
        {
            error = $"任务文件路径非法：{ex.Message}";
            return false;
        }
        if (!IsInsideDirectory(full, installDir) || !IsValidJobFileName(Path.GetFileName(full)))
        {
            error = "更新任务文件必须位于安装目录且符合受控命名规则";
            return false;
        }
        jobFile = full;
        return true;
    }

    /// <summary>校验 job 可信性；helperPath 为当前辅助进程可执行文件路径。失败返回 false + 原因。</summary>
    public static bool TryValidate(
        UpdateJob job,
        string helperPath,
        string jobFileArgument,
        string token,
        out string error)
    {
        error = string.Empty;
        if (job is null)
        {
            error = "任务对象为空";
            return false;
        }
        if (!TryValidateJobFilePath(jobFileArgument, helperPath, out string jobFile, out error))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(job.HelperTokenSha256))
        {
            error = "缺少一次性更新令牌";
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(ComputeTokenHash(token)),
                Encoding.UTF8.GetBytes(job.HelperTokenSha256.Trim().ToLowerInvariant())))
        {
            error = "更新令牌校验失败";
            return false;
        }
        if (!IsHex32(job.JobId))
        {
            error = "任务编号非法（必须为 32 位十六进制）";
            return false;
        }
        string expectedJobFileName = $".p2p-update-job-{job.JobId.ToLowerInvariant()}.json";
        if (!string.Equals(Path.GetFileName(jobFile), expectedJobFileName, StringComparison.OrdinalIgnoreCase))
        {
            error = "任务文件名与任务编号不一致";
            return false;
        }
        string helper = Path.GetFullPath(helperPath);
        string installDir = InstallDirForHelper(helper);
        string helperName = Path.GetFileName(helper);
        const string suffix = ".updater.exe";
        if (!helperName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            error = "辅助进程文件名非法（必须为 <目标名>.updater.exe）";
            return false;
        }
        string expectedTargetName = helperName[..^suffix.Length] + ".exe";
        if (string.IsNullOrWhiteSpace(job.TargetExe))
        {
            error = "目标 exe 路径为空";
            return false;
        }
        string target = Path.GetFullPath(job.TargetExe);
        if (!string.Equals(Path.GetDirectoryName(target), installDir, PathComparison)
            || !string.Equals(Path.GetFileName(target), expectedTargetName, StringComparison.OrdinalIgnoreCase))
        {
            error = $"目标 exe 必须位于安装目录且文件名匹配：期望 {Path.Combine(installDir, expectedTargetName)}";
            return false;
        }
        if (!UpdateClient.IsSha256Hex(job.ExpectedSha256))
        {
            error = "任务缺少合法 SHA-256";
            return false;
        }
        if (string.IsNullOrWhiteSpace(job.StagedExe))
        {
            error = "待安装文件路径为空";
            return false;
        }
        string staged = Path.GetFullPath(job.StagedExe);
        string expectedStaged = StagedCopyPathFor(target, job.JobId.ToLowerInvariant());
        if (!string.Equals(staged, expectedStaged, PathComparison))
        {
            error = "待安装文件路径不在受控范围（必须为安装目录内 .p2p-update-<jobId>.staged.exe）";
            return false;
        }
        if (string.IsNullOrWhiteSpace(job.HealthToken) || job.HealthToken.Length < 8)
        {
            error = "健康确认令牌非法";
            return false;
        }
        if (string.IsNullOrWhiteSpace(job.HealthFile))
        {
            error = "健康确认文件缺失";
            return false;
        }
        string healthFile = Path.GetFullPath(job.HealthFile);
        string expectedHealth = HealthFilePathFor(target, job.JobId.ToLowerInvariant());
        if (!string.Equals(healthFile, expectedHealth, PathComparison))
        {
            error = "健康确认文件必须为安装目录内受控路径";
            return false;
        }
        if (!IsTrustedUpdatesFile(job.ResultFile, installDir, "result.json"))
        {
            error = "结果文件路径非法（必须位于安装目录 updates/result.json）";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(job.LogFile) && !IsTrustedUpdatesFile(job.LogFile, installDir, "helper.log"))
        {
            error = "日志文件路径非法（必须位于安装目录 updates/helper.log）";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(job.RestartWorkingDir))
        {
            string wd = Path.GetFullPath(job.RestartWorkingDir);
            if (!string.Equals(wd, installDir, PathComparison))
            {
                error = "重启工作目录必须为安装目录";
                return false;
            }
        }
        if (job.ParentPid <= 0 || job.ParentPid == Environment.ProcessId)
        {
            error = "父进程 PID 非法";
            return false;
        }
        if (!ValidateRestartArgs(job.RestartArgs, out string argError))
        {
            error = argError;
            return false;
        }
        return true;
    }

    /// <summary>校验父进程身份：仍存活时其可执行文件必须是被替换的目标 exe（父进程已正常退出则放行等待流程）。</summary>
    public static bool TryValidateParentProcess(UpdateJob job, out string error)
    {
        error = string.Empty;
        if (job is null || job.ParentPid <= 0 || job.ParentPid == Environment.ProcessId)
        {
            error = "父进程 PID 非法";
            return false;
        }
        if (string.IsNullOrWhiteSpace(job.TargetExe))
        {
            error = "目标 exe 路径为空";
            return false;
        }
        if (!IsProcessAlive(job.ParentPid))
        {
            return true;
        }
        string? parentPath = TryGetProcessExecutablePath(job.ParentPid);
        if (parentPath is null)
        {
            if (!IsProcessAlive(job.ParentPid))
            {
                return true;
            }
            error = "无法读取父进程可执行文件路径，拒绝不可信父进程";
            return false;
        }
        string target = Path.GetFullPath(job.TargetExe);
        string parent = Path.GetFullPath(parentPath);
        if (!string.Equals(parent, target, PathComparison))
        {
            error = $"父进程可执行文件与目标不一致：{parent} != {target}";
            return false;
        }
        return true;
    }

    public static bool ValidateRestartArgs(IReadOnlyList<string>? args, out string error)
    {
        error = string.Empty;
        if (args is null)
        {
            return true;
        }
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? string.Empty;
            if (arg.Length == 0 || arg.Length > 4096 || arg.Contains('\0'))
            {
                error = "重启参数非法";
                return false;
            }
            if (IsForbiddenArg(arg))
            {
                error = $"重启参数包含禁止项：{arg}";
                return false;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                string flag = arg;
                string? inline = null;
                int eq = arg.IndexOf('=');
                if (eq > 0)
                {
                    flag = arg[..eq];
                    inline = arg[(eq + 1)..];
                }
                if (!AllowedRestartFlags.Contains(flag))
                {
                    error = $"重启参数不在白名单：{flag}";
                    return false;
                }
                if (FlagValueRequired.Contains(flag) && inline is null)
                {
                    if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"重启参数缺少值：{flag}";
                        return false;
                    }
                    string value = args[i + 1];
                    if (flag.Equals("--update-base-url", StringComparison.OrdinalIgnoreCase)
                        && (!Uri.TryCreate(value, UriKind.Absolute, out Uri? updateUri)
                            || !string.Equals(updateUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = "重启参数 --update-base-url 必须为 HTTPS 地址";
                        return false;
                    }
                    i++;
                }
                else if (FlagWithOptionalValue.Contains(flag) && inline is null)
                {
                    if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        i++;
                    }
                }
            }
            else if (!AllowedSubcommands.Contains(arg))
            {
                // 位置参数只允许子命令白名单（host/agent/service）。
                error = $"重启位置参数不在白名单：{arg}";
                return false;
            }
        }
        return true;
    }

    private static bool IsForbiddenArg(string arg)
    {
        return arg.StartsWith("--update-helper", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("--update-token", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("--update-health-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTrustedUpdatesFile(string? path, string installDir, string expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        string full = Path.GetFullPath(path);
        string expected = Path.Combine(installDir, "updates", expectedFileName);
        return string.Equals(full, expected, PathComparison);
    }

    private static bool IsValidJobFileName(string fileName)
    {
        const string prefix = ".p2p-update-job-";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string id = fileName[prefix.Length..^".json".Length];
        return IsHex32(id);
    }

    private static bool IsHex32(string? value) =>
        value is { Length: 32 } && value.All(Uri.IsHexDigit);

    private static bool IsInsideDirectory(string path, string directory)
    {
        string dir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(path);
        return full.StartsWith(dir, PathComparison);
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetProcessExecutablePath(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                FileSystemInfo? target = File.ResolveLinkTarget($"/proc/{pid}/exe", returnFinalTarget: true);
                if (target is not null && !string.IsNullOrWhiteSpace(target.FullName))
                {
                    return target.FullName;
                }
            }
            using Process process = Process.GetProcessById(pid);
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
