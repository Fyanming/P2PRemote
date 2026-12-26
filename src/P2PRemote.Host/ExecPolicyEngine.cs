using System.Text;
using System.Text.RegularExpressions;
using P2PRemote.Session.Channel4;

namespace P2PRemote.Host;

/// <summary>策略判定结果（Host 权威，不信任控制端自报字段）。</summary>
public sealed record PolicyEvaluation(
    bool Allow,
    string? DenyCode,
    string? DenyMessage,
    string RiskLevel,
    string Summary,
    string PolicyDecision,
    int EffectiveTimeoutMs,
    int EffectiveMaxOutputBytes);

/// <summary>
/// 被控端作业策略引擎（§7.1 L3 / §7.2）：
/// - 危险命令识别（破坏性/系统状态/账户权限/网络/执行链/持久化）；
/// - 管理员级命令需被控端 AdminAllowed=true 且当前会话已显式开启 admin_mode；
/// - 并发上限；超时/输出上限按 Host 策略裁剪；
/// - 规则只标注风险等级与拒绝明确高危/管理员项；每条命令最终仍由本机逐条确认把关。
/// </summary>
public sealed class ExecPolicyEngine
{
    private readonly HostSettings _settings;

    private static readonly (string Name, Regex Pattern)[] AdminPatterns =
    [
        ("服务/注册表/系统配置", new Regex(
            @"(?ix)\b(sc(\.exe)?|reg(\.exe)?\s+(add|delete|import)|Set-Service|New-Service|Set-ExecutionPolicy|bcdedit|dism|netsh\s+advfirewall|Set-MpPreference|Add-MpPreference|Set-NetFirewallRule|New-NetFirewallRule|Disable-NetFirewallRule|Set-NetIPInterface|New-NetIPAddress|Set-DnsClientServerAddress|schtasks|Register-ScheduledTask|Set-ItemProperty|New-ItemProperty|Remove-ItemProperty|HKLM:|HKEY_LOCAL_MACHINE)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("账户/权限/提权", new Regex(
            @"(?ix)\b(net(\.exe)?\s+(user|localgroup|share|stop|start)|Set-LocalUser|New-LocalUser|Add-LocalGroupMember|Remove-LocalGroupMember|icacls|takeown|Start-Process.*-Verb\s+RunAs|runas(\.exe)?|whoami\s+/priv|wmic|psexec|winrs|Enable-PSRemoting|winrm)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("关机/重启/系统电源", new Regex(
            @"(?ix)\b(shutdown(\.exe)?|Restart-Computer|Stop-Computer|powercfg|Set-CimInstance\s+Win32_OperatingSystem)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    private static readonly (string Name, Regex Pattern)[] DangerousPatterns =
    [
        ("破坏性删除/格式化", new Regex(
            @"(?ix)\b(Format-Volume|Clear-Disk|Initialize-Disk|Remove-Partition|diskpart|vssadmin\s+delete|wbadmin\s+delete|cipher\s+/w)\b|(?ix)\b(del|erase)\s+/[fsq]|\b(rd|rmdir)\s+/s|\brm\s+-[rf]{1,2}\s+/\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("递归强制删除", new Regex(
            @"(?ix)\bRemove-Item\b[^\r\n]*(-Recurse[^\r\n]*-Force|-Force[^\r\n]*-Recurse)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("下载执行/编码命令/绕过执行策略", new Regex(
            @"(?ix)(\b(iex|Invoke-Expression)\b|-EncodedCommand|\s-enc\s|DownloadString|DownloadFile|Invoke-WebRequest|Start-BitsTransfer|certutil\s+.*-urlcache|bitsadmin|mshta|regsvr32|rundll32|FromBase64String|ExecutionPolicy\s+Bypass)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("凭据读取/横向移动", new Regex(
            @"(?ix)\b(mimikatz|secretsdump|procdump|lsass|Get-StoredCredential|cmdkey\s+/list|vaultcmd|psexec|wmic\s+.*process\s+call\s+create)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    public ExecPolicyEngine(HostSettings settings)
    {
        _settings = settings;
    }

    public PolicyEvaluation Evaluate(ExecRequest request, bool sessionAdminEnabled, int runningJobs)
    {
        int defaultTimeout = _settings.DefaultTimeoutMs;
        int maxTimeout = Math.Max(1, _settings.MaxTimeoutMs);
        int maxOutput = Math.Max(1, _settings.MaxOutputBytes);

        if (request.ProtocolVersion != Channel4Protocol.ProtocolVersion)
        {
            return Deny(Channel4ErrorCodes.Unsupported, $"不支持的信道 4 协议版本: {request.ProtocolVersion}", Channel4RiskLevels.Normal, request, 0, 0, "unsupported");
        }
        if (string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length > 128)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "缺少或非法 jobId", Channel4RiskLevels.Normal, request, 0, 0, "invalid_request");
        }
        string shell = request.Shell ?? string.Empty;
        if (shell != Channel4Protocol.ShellPowerShell && shell != Channel4Protocol.ShellCmd)
        {
            return Deny(Channel4ErrorCodes.Unsupported, $"不支持 shell: {shell}", Channel4RiskLevels.Normal, request, 0, 0, "unsupported_shell");
        }
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "command 不能为空", Channel4RiskLevels.Normal, request, 0, 0, "invalid_request");
        }
        string joined = BuildFullCommandText(request.Command, request.Args);
        if (Encoding.UTF8.GetByteCount(joined) > _settings.MaxCommandBytes)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "命令长度超过上限", Channel4RiskLevels.Normal, request, 0, 0, "invalid_request");
        }
        if (request.Args is { Length: > 64 } || request.Args?.Any(a => a is null || a.Length > 4096) == true)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "args 非法", Channel4RiskLevels.Normal, request, 0, 0, "invalid_request");
        }
        if (request.TimeoutMs < 0 || request.MaxOutputBytes is <= 0)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "timeoutMs/maxOutputBytes 非法", Channel4RiskLevels.Normal, request, 0, 0, "invalid_request");
        }
        if (request.Cwd is { Length: > 1024 } || request.Cwd?.IndexOf('\0') >= 0)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "cwd 非法", Channel4RiskLevels.Normal, request, 0, 0, "invalid_request");
        }

        int effectiveTimeout = request.TimeoutMs <= 0 ? defaultTimeout : Math.Min(request.TimeoutMs, maxTimeout);
        int effectiveMaxOutput = Math.Min(request.MaxOutputBytes ?? maxOutput, maxOutput);
        string summary = BuildSummary(shell, joined, request.Cwd);

        // 1) 明确高危/管理员命令
        string risk = Channel4RiskLevels.Normal;
        string matchedRule = "default";
        foreach (var (name, pattern) in AdminPatterns)
        {
            if (pattern.IsMatch(joined))
            {
                risk = Channel4RiskLevels.Admin;
                matchedRule = name;
                break;
            }
        }
        if (risk == Channel4RiskLevels.Normal)
        {
            foreach (var (name, pattern) in DangerousPatterns)
            {
                if (pattern.IsMatch(joined))
                {
                    risk = Channel4RiskLevels.Dangerous;
                    matchedRule = name;
                    break;
                }
            }
        }

        if (risk == Channel4RiskLevels.Admin)
        {
            if (!_settings.AdminAllowed)
            {
                return new PolicyEvaluation(false, Channel4ErrorCodes.AdminRequired, "被控端未允许管理员操作", risk, summary, "denied_admin_disabled", effectiveTimeout, effectiveMaxOutput);
            }
            if (!sessionAdminEnabled)
            {
                return new PolicyEvaluation(false, Channel4ErrorCodes.AdminRequired, "需要当前会话开启管理员模式", risk, summary, "denied_admin_mode_off", effectiveTimeout, effectiveMaxOutput);
            }
        }

        // 2) Host 并发上限（每会话串行由控制端队列保证；此处为被控端最终防线）
        int maxConcurrent = Math.Max(1, _settings.MaxConcurrentJobs);
        if (runningJobs >= maxConcurrent)
        {
            return new PolicyEvaluation(false, Channel4ErrorCodes.Busy, "被控端作业并发已满", risk, summary, "denied_busy", effectiveTimeout, effectiveMaxOutput);
        }

        return new PolicyEvaluation(
            Allow: true,
            DenyCode: null,
            DenyMessage: null,
            RiskLevel: risk,
            Summary: summary,
            PolicyDecision: risk == Channel4RiskLevels.Admin ? $"allow_admin_requires_confirm({matchedRule})" : $"allow_requires_confirm({matchedRule})",
            EffectiveTimeoutMs: effectiveTimeout,
            EffectiveMaxOutputBytes: effectiveMaxOutput);
    }

    private PolicyEvaluation Deny(string code, string message, string risk, ExecRequest request, int timeout, int output, string decision) =>
        new(false, code, message, risk, BuildSummary(request.Shell ?? "", BuildFullCommandText(request.Command ?? "", request.Args), request.Cwd), decision, timeout, output);

    public static string BuildFullCommandText(string command, string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return command;
        }
        return command + " " + string.Join(' ', args.Select(QuoteArgIfNeeded));
    }

    private static string QuoteArgIfNeeded(string arg)
    {
        if (arg.Length == 0)
        {
            return "\"\"";
        }
        bool needsQuote = arg.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or ';' or '&' or '|' or '<' or '>' or '(' or ')' or '$' or '`');
        if (!needsQuote)
        {
            return arg;
        }
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }

    private static string BuildSummary(string shell, string fullCommand, string? cwd)
    {
        string cmd = fullCommand.Length > 160 ? fullCommand[..160] + "…" : fullCommand;
        return string.IsNullOrEmpty(cwd) ? $"{shell}: {cmd}" : $"{shell} @ {cwd}: {cmd}";
    }
}
