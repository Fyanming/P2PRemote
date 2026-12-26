using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;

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
/// - 危险命令识别（破坏性/系统状态/账户权限/网络/执行链/持久化/脚本/编码命令）并做轻量规范化；
/// - 管理员级命令需被控端 AdminAllowed=true 且当前会话已显式开启 admin_mode；
/// - 并发上限；超时/输出上限按 Host 策略裁剪；
/// - 静态规则仅标注风险与拒绝明确高危/管理员项，每条命令最终仍由本机逐条确认把关。
/// </summary>
public sealed class ExecPolicyEngine
{
    private readonly HostSettings _settings;

    /// <summary>PowerShell 接受 -EncodedCommand 的唯一前缀缩写（NEW-02/DEF-06）；匹配所有合法前缀，避免 -encoded/-enco/-encod 绕过。</summary>
    private const string EncodedFlagAlternation =
        "e|ec|en|enc|enco|encod|encode|encoded|encodedc|encodedco|encodedcom|encodedcomm|encodedcomma|encodedcomman|encodedcommand";

    private static readonly Regex EncodedCommandPattern = new(
        @"(?i)(?:^|\s)-(?:" + EncodedFlagAlternation + @")(?:\s+|[=:])(?<b64>[A-Za-z0-9+/]{8,}={0,2})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150));

    private static readonly (string Name, Regex Pattern)[] AdminPatterns =
    [
        ("服务/注册表/系统配置", new Regex(
            @"(?ix)\b(sc(\.exe)?|reg(\.exe)?\s+(add|delete|import|save|restore|copy|load|unload)|Set-Service|New-Service|Stop-Service|Restart-Service|Suspend-Service|Resume-Service|Set-ExecutionPolicy|bcdedit|dism|netsh\s+(advfirewall|firewall|interface|int\s+ip)|Set-MpPreference|Add-MpPreference|Remove-MpPreference|Set-NetFirewallRule|New-NetFirewallRule|Disable-NetFirewallRule|Remove-NetFirewallRule|Set-NetIPInterface|New-NetIPAddress|Remove-NetIPAddress|Set-DnsClientServerAddress|schtasks|Register-ScheduledTask|Unregister-ScheduledTask|Disable-ScheduledTask|Enable-ScheduledTask|Set-ScheduledTask|Set-ItemProperty|New-ItemProperty|Remove-ItemProperty|Set-Acl|New-Item\b[^\r\n;]*(HKLM:|HKEY_LOCAL_MACHINE|HKCR:|HKEY_CLASSES_ROOT|HKU:|HKEY_USERS)|HKLM:|HKEY_LOCAL_MACHINE|HKEY_CLASSES_ROOT|HKCR:|HKU:|HKEY_USERS)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150))),
        ("账户/权限/提权", new Regex(
            @"(?ix)\b(net(\.exe)?\s+(user|localgroup|share|stop|start)|Set-LocalUser|New-LocalUser|Remove-LocalUser|Add-LocalGroupMember|Remove-LocalGroupMember|Disable-LocalUser|Enable-LocalUser|icacls|takeown|Start-Process[^\r\n;]*-Verb\s+RunAs|runas(\.exe)?|whoami\s+/priv|wmic|psexec|winrs|Enable-PSRemoting|Disable-PSRemoting|winrm)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150))),
        ("关机/重启/系统电源", new Regex(
            @"(?ix)\b(shutdown(\.exe)?|Restart-Computer|Stop-Computer|powercfg|Set-CimInstance\s+Win32_OperatingSystem)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150))),
    ];

    private static readonly (string Name, Regex Pattern)[] DangerousPatterns =
    [
        ("删除/格式化/分区", new Regex(
            @"(?ix)\b(Remove-Item|Remove-ItemProperty|ri|rm|del|erase|rd|rmdir)\b|(?ix)\b(Format-Volume|Clear-Disk|Initialize-Disk|Remove-Partition|diskpart|vssadmin\s+delete|wbadmin\s+delete|cipher\s+/w)\b|(?ix)\bformat(\.com|\.exe)?\s+[a-z]:",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150))),
        ("下载执行/编码命令/绕过执行策略", new Regex(
            @"(?ix)(\b(iex|Invoke-Expression|Invoke-WebRequest|iwr|Invoke-RestMethod|irm)\b|(?:^|\s)-(?:" + EncodedFlagAlternation + @")(?:\s+|[=:])[A-Za-z0-9+/]{8,}|DownloadString|DownloadFile|Start-BitsTransfer|certutil\s+[^\r\n;]*-urlcache|bitsadmin|mshta|regsvr32|rundll32|FromBase64String|ExecutionPolicy\s+(Bypass|Unrestricted)|\|\s*(?:iex|powershell(\.exe)?|cmd(\.exe)?|sh|bash)\b|['""]\s*\+\s*['""])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150))),
        ("脚本文件/进程终止/凭据读取/横向移动", new Regex(
            @"(?ix)(?:^|\s)-(?:f|file)\s+\S+|\.ps1\b|\b(Stop-Process|taskkill)\b|(?ix)\b(mimikatz|secretsdump|procdump|lsass|Get-StoredCredential|cmdkey\s+/list|vaultcmd|psexec|wmic\s+[^\r\n;]*process\s+call\s+create)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150))),
    ];

    public ExecPolicyEngine(HostSettings settings)
    {
        _settings = settings;
    }

    /// <summary>仅做风险分级（用于审计被拒/总开关关闭请求的风险标注，不依赖并发/管理员门控）。</summary>
    public string ClassifyRisk(string fullCommandText)
    {
        string expanded = ExpandEncodedCommandsForMatch(fullCommandText);
        foreach (var (_, pattern) in AdminPatterns)
        {
            if (pattern.IsMatch(expanded))
            {
                return Channel4RiskLevels.Admin;
            }
        }
        foreach (var (_, pattern) in DangerousPatterns)
        {
            if (pattern.IsMatch(expanded))
            {
                return Channel4RiskLevels.Dangerous;
            }
        }
        return Channel4RiskLevels.Normal;
    }

    public PolicyEvaluation Evaluate(ExecRequest request, bool sessionAdminEnabled, int runningJobs)
    {
        int defaultTimeout = _settings.DefaultTimeoutMs;
        int maxTimeout = Math.Max(1, _settings.MaxTimeoutMs);
        int maxOutput = Math.Max(1, _settings.MaxOutputBytes);
        string shell = request.Shell ?? string.Empty;
        string fullCommand = BuildFullCommandText(shell, request.Command ?? string.Empty, request.Args);

        if (request.ProtocolVersion != Channel4Protocol.ProtocolVersion)
        {
            return Deny(Channel4ErrorCodes.Unsupported, $"不支持的信道 4 协议版本: {request.ProtocolVersion}", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "unsupported");
        }
        if (string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length > 128)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "缺少或非法 jobId", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }
        if (request.IdempotencyKey is { Length: > 256 })
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "idempotencyKey 过长（最大 256）", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }
        if (shell != Channel4Protocol.ShellPowerShell && shell != Channel4Protocol.ShellCmd)
        {
            return Deny(Channel4ErrorCodes.Unsupported, $"不支持 shell: {shell}", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "unsupported_shell");
        }
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "command 不能为空", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }
        if (Encoding.UTF8.GetByteCount(fullCommand) > _settings.MaxCommandBytes)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "命令长度超过上限", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }
        if (request.Args is { Length: > 64 } || request.Args?.Any(a => a is null || a.Length > 4096) == true)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "args 非法", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }
        if (request.TimeoutMs < 0 || request.MaxOutputBytes is <= 0)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "timeoutMs/maxOutputBytes 非法", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }
        if (request.Cwd is { Length: > 1024 } || request.Cwd?.IndexOf('\0') >= 0)
        {
            return Deny(Channel4ErrorCodes.InvalidRequest, "cwd 非法", Channel4RiskLevels.Normal, request, fullCommand, 0, 0, "invalid_request");
        }

        int effectiveTimeout = request.TimeoutMs <= 0 ? defaultTimeout : Math.Min(request.TimeoutMs, maxTimeout);
        int effectiveMaxOutput = Math.Min(request.MaxOutputBytes ?? maxOutput, maxOutput);
        string risk = ClassifyRisk(fullCommand);
        string matchedRule = MatchRuleName(fullCommand, risk);
        string summary = BuildSummary(shell, fullCommand, request.Cwd);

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

    private static string MatchRuleName(string fullCommand, string risk)
    {
        if (risk == Channel4RiskLevels.Normal)
        {
            return "default";
        }
        string expanded = ExpandEncodedCommandsForMatch(fullCommand);
        var set = risk == Channel4RiskLevels.Admin ? AdminPatterns : DangerousPatterns;
        foreach (var (name, pattern) in set)
        {
            if (pattern.IsMatch(expanded))
            {
                return name;
            }
        }
        return "default";
    }

    private PolicyEvaluation Deny(string code, string message, string risk, ExecRequest request, string fullCommand, int timeout, int output, string decision) =>
        new(false, code, message, risk, BuildSummary(request.Shell ?? "", fullCommand, request.Cwd), decision, timeout, output);

    /// <summary>将 PowerShell -EncodedCommand/-e/-ec/-en 的 base64(UTF-16LE) 解码后拼入匹配文本（用于策略识别与确认提示）。</summary>
    public static string ExpandEncodedCommandsForMatch(string command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return command;
        }
        string decodedText = TryDecodeEncodedCommands(command, out bool any);
        if (!any)
        {
            return command;
        }
        return command + " ; " + decodedText;
    }

    public static string TryDecodeEncodedCommands(string command, out bool found)
    {
        found = false;
        if (string.IsNullOrEmpty(command))
        {
            return string.Empty;
        }
        var sb = new StringBuilder();
        foreach (Match match in EncodedCommandPattern.Matches(command))
        {
            string b64 = match.Groups["b64"].Value;
            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                string text;
                if (bytes.Length >= 2 && bytes.Length % 2 == 0 && bytes[1] == 0)
                {
                    text = Encoding.Unicode.GetString(bytes);
                }
                else
                {
                    text = Encoding.UTF8.GetString(bytes);
                }
                if (text.Length > 0)
                {
                    found = true;
                    sb.Append(text).Append(' ');
                }
            }
            catch (FormatException)
            {
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>按 shell 正确引用 args（DEF-15），与 Session.Channel4.CommandTextBuilder 共用实现。</summary>
    public static string BuildFullCommandText(string shell, string command, string[]? args) =>
        CommandTextBuilder.Build(shell, command, args);

    /// <summary>向后兼容旧调用（默认按 PowerShell 规则）。</summary>
    public static string BuildFullCommandText(string command, string[]? args) =>
        CommandTextBuilder.Build(Channel4Protocol.ShellPowerShell, command, args);

    private static string BuildSummary(string shell, string fullCommand, string? cwd)
    {
        // DEF-14：摘要中的控制字符转义，避免在可见性/确认界面伪造文本
        string cmd = TerminalSanitizer.SanitizeForDisplay(fullCommand);
        if (cmd.Length > 240)
        {
            cmd = cmd[..240] + "…";
        }
        string summary = string.IsNullOrEmpty(cwd)
            ? $"{shell}: {cmd}"
            : $"{shell} @ {TerminalSanitizer.SanitizeForDisplay(cwd)}: {cmd}";
        string decoded = TryDecodeEncodedCommands(fullCommand, out bool found);
        if (found)
        {
            summary += $" [解码: {TerminalSanitizer.SanitizeForDisplay(decoded)}]";
        }
        return summary;
    }
}
