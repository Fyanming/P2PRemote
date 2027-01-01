using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace P2PRemote.Update;

public enum UpdatePhase
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    Available = 3,
    Downloading = 4,
    Verifying = 5,
    Ready = 6,
    Installing = 7,
    Failed = 8,
}

/// <summary>服务端 GET /api/update/manifest 返回的更新清单（服务端判定灰度/强制/最低兼容版本）。</summary>
public sealed class UpdateManifest
{
    public bool Ok { get; set; } = true;
    public bool UpdateAvailable { get; set; }
    public bool GrayMiss { get; set; }
    public string Version { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long? SizeBytes { get; set; }
    public bool Force { get; set; }
    public string? MinCompatibleVersion { get; set; }
    public string? Channel { get; set; }
    public string? Platform { get; set; }
    public string? PublishedAt { get; set; }
    public string? Message { get; set; }
    public string? Reason { get; set; }
    public string? ForcedReason { get; set; }
    public string? ReleaseId { get; set; }
}

public sealed class UpdateServiceException : Exception
{
    public UpdateServiceException(string message, HttpStatusCode? statusCode = null, TimeSpan? retryAfter = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode? StatusCode { get; }
    public TimeSpan? RetryAfter { get; }
}

public sealed class UpdateVerificationException : Exception
{
    public UpdateVerificationException(string message) : base(message)
    {
    }
}

/// <summary>信任校验失败（TLS 固定不匹配、清单签名缺失/未知 key/验签失败、expires_at 过期等），一律 fail closed。</summary>
public sealed class UpdateSecurityException : Exception
{
    public UpdateSecurityException(string message) : base(message)
    {
    }
}

/// <summary>安装前钩子判定不应继续（如非强制更新但对端不支持更新暂停协议）；协调器放弃安装并恢复会话。</summary>
public sealed class UpdateInstallAbortedException : Exception
{
    public UpdateInstallAbortedException(string message) : base(message)
    {
    }
}

public sealed class UpdateInstallResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("from_version")]
    public string FromVersion { get; set; } = string.Empty;

    [JsonPropertyName("to_version")]
    public string ToVersion { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("updated_unix_ms")]
    public long UpdatedUnixMs { get; set; }

    [JsonPropertyName("rolled_back")]
    public bool RolledBack { get; set; }

    /// <summary>回滚失败：旧版本备份仍保留，禁止重启已知坏版本。</summary>
    [JsonPropertyName("rollback_failed")]
    public bool RollbackFailed { get; set; }

    [JsonPropertyName("rollback_error")]
    public string? RollbackError { get; set; }

    [JsonPropertyName("backup_path")]
    public string? BackupPath { get; set; }
}

/// <summary>辅助替换进程任务文件（从已退出父进程交给复制出来的辅助 exe）。</summary>
public sealed class UpdateJob
{
    [JsonPropertyName("target_exe")]
    public string TargetExe { get; set; } = string.Empty;

    [JsonPropertyName("staged_exe")]
    public string StagedExe { get; set; } = string.Empty;

    [JsonPropertyName("expected_sha256")]
    public string ExpectedSha256 { get; set; } = string.Empty;

    [JsonPropertyName("from_version")]
    public string FromVersion { get; set; } = string.Empty;

    [JsonPropertyName("to_version")]
    public string ToVersion { get; set; } = string.Empty;

    [JsonPropertyName("parent_pid")]
    public int ParentPid { get; set; }

    [JsonPropertyName("wait_parent_exit_ms")]
    public int WaitParentExitMs { get; set; } = 30000;

    [JsonPropertyName("restart_args")]
    public List<string> RestartArgs { get; set; } = new();

    [JsonPropertyName("restart_working_dir")]
    public string RestartWorkingDir { get; set; } = string.Empty;

    [JsonPropertyName("job_id")]
    public string JobId { get; set; } = string.Empty;

    /// <summary>一次性更新令牌的 SHA-256（令牌本身仅经辅助进程命令行传入，不落盘在 job）。</summary>
    [JsonPropertyName("helper_token_sha256")]
    public string HelperTokenSha256 { get; set; } = string.Empty;

    [JsonPropertyName("health_token")]
    public string HealthToken { get; set; } = string.Empty;

    [JsonPropertyName("health_file")]
    public string HealthFile { get; set; } = string.Empty;

    [JsonPropertyName("health_timeout_ms")]
    public int HealthTimeoutMs { get; set; } = 45000;

    [JsonPropertyName("result_file")]
    public string ResultFile { get; set; } = string.Empty;

    /// <summary>UI 模式：辅助进程显示更新进度窗口（下载 → 校验 → 替换 → 启动新版）。</summary>
    [JsonPropertyName("ui_mode")]
    public bool UiMode { get; set; }

    /// <summary>UI 模式下载源（manifest release download_url，https）；为空表示 staged 文件已就绪无需下载。</summary>
    [JsonPropertyName("download_url")]
    public string? DownloadUrl { get; set; }

    /// <summary>下载用信任配置基址（与父进程一致的自定义更新服务地址，可选）。</summary>
    [JsonPropertyName("trust_base_uri")]
    public string? TrustBaseUri { get; set; }

    /// <summary>下载文件预期大小（字节，可选，用于进度条总量）。</summary>
    [JsonPropertyName("download_size_bytes")]
    public long? DownloadSizeBytes { get; set; }

    [JsonPropertyName("log_file")]
    public string? LogFile { get; set; }
}

public static class UpdatePlatform
{
    public static string Current()
    {
        string rid = RuntimeInformation.RuntimeIdentifier;
        if (!string.IsNullOrWhiteSpace(rid))
        {
            return rid.ToLowerInvariant();
        }
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? "linux"
            : "unknown";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };
        return $"{os}-{arch}";
    }
}

public static class UpdateVersionUtil
{
    /// <summary>SemVer 版本号比较（数值段整数比较；预发布按标识符逐段比较，数字标识符按数值比较且低于字母标识符；正式版高于同版本预发布）。</summary>
    public static int Compare(string? left, string? right)
    {
        if (TryParse(left, out Version lv, out string? lpre) && TryParse(right, out Version rv, out string? rpre))
        {
            int cmp = lv.CompareTo(rv);
            if (cmp != 0)
            {
                return cmp;
            }
            // 正式版高于同版本预发布版本
            bool lPre = !string.IsNullOrEmpty(lpre);
            bool rPre = !string.IsNullOrEmpty(rpre);
            if (lPre != rPre)
            {
                return lPre ? -1 : 1;
            }
            if (!lPre)
            {
                return 0;
            }
            return ComparePrerelease(lpre!, rpre!);
        }
        return string.Compare(left ?? string.Empty, right ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static int ComparePrerelease(string left, string right)
    {
        string[] lp = left.Split('.');
        string[] rp = right.Split('.');
        int count = Math.Min(lp.Length, rp.Length);
        for (int i = 0; i < count; i++)
        {
            string a = lp[i];
            string b = rp[i];
            bool an = long.TryParse(a, out long av);
            bool bn = long.TryParse(b, out long bv);
            int cmp;
            if (an && bn)
            {
                cmp = av.CompareTo(bv);
            }
            else if (an != bn)
            {
                // SemVer：数字标识符低于字母标识符
                cmp = an ? -1 : 1;
            }
            else
            {
                cmp = string.Compare(a, b, StringComparison.Ordinal);
            }
            if (cmp != 0)
            {
                return cmp;
            }
        }
        return lp.Length.CompareTo(rp.Length);
    }

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;

    public static bool IsValid(string? text) => TryParse(text, out _, out _);

    private static bool TryParse(string? text, out Version version, out string? prerelease)
    {
        version = new Version(0, 0);
        prerelease = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string value = text.Trim().TrimStart('v', 'V');
        int plus = value.IndexOf('+');
        if (plus >= 0)
        {
            value = value[..plus];
        }
        int dash = value.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..];
            value = value[..dash];
        }
        string[] parts = value.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }
        int[] nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int n) || n < 0)
            {
                return false;
            }
            nums[i] = n;
        }
        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }
}
