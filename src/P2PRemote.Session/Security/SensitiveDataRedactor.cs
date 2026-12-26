using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace P2PRemote.Session.Security;

/// <summary>
/// 统一敏感数据脱敏（Host 审计 / Controller 审计 / 细节字段共用，避免规则漂移）。
/// 规则顺序：环境变量赋值 → Authorization 头（含 Bearer/Basic 整体替换）→ key=value/key:value →
/// 命令行开关 → ConvertTo-SecureString → 独立 Bearer/Basic → 空格分隔的口令关键字。
/// </summary>
public static class SensitiveDataRedactor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex EnvSecretPattern = new(
        @"(?<key>\$env:[A-Za-z0-9_]*(?:TOKEN|SECRET|PASSWORD|PASS|KEY)[A-Za-z0-9_]*\s*=\s*)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex DigestHeaderPattern = new(
        @"(?<prefix>\bAuthorization\s*[:=]\s*Digest\s+)(?<value>(?:[A-Za-z0-9_-]+=(?:""[^""]*""|'[^']*'|[^\s,;]+))(?:\s*[,;]?\s*[A-Za-z0-9_-]+=(?:""[^""]*""|'[^']*'|[^\s,;]+))*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex AuthorizationHeaderPattern = new(
        @"(?<key>\bAuthorization\s*[:=]\s*)(?:(?:Bearer|Basic|Digest)\s+)?(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex KeyValuePattern = new(
        @"(?<key>\b(?:password|passwd|pwd|pass|secret|token|apikey|api_key|access_key|private_key|privatekey|credential|device_secret|client_secret)\b\s*[=:]\s*)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex FlagPattern = new(
        @"(?<flag>(?:--password|--passwd|--pwd|--pass|--token|--secret|--api-key|-Password|-Pass|-Pwd|-Token|-Secret|-ApiKey)\s+)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex ShortPassFlagPattern = new(
        @"(?<prefix>(?:^|\s)-p\s+)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    /// <summary>NEW-04：curl 等 -u user:pass（保留用户名，密码替换为 ***）。</summary>
    private static readonly Regex UserInfoPattern = new(
        @"(?<prefix>(?:^|\s)(?:-u|--user)\s+)(?<user>[^\s:""']+):(?<value>[^\s""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    /// <summary>NEW-04：mysql 等紧贴形式 -p&lt;secret&gt;（区分大小写，避免误伤 PowerShell -Path/-Process 等参数）。</summary>
    private static readonly Regex AttachedShortPassPattern = new(
        @"(?<prefix>(?:^|\s)-p)(?<value>(?![\-\s])(?!(?:ath|rocess|rofile|rovider|olicy|ort|ath)\b)[^\s""']+)",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SecureStringPattern = new(
        @"(?<prefix>ConvertTo-SecureString\s+)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex BearerBasicPattern = new(
        @"(?<prefix>\b(?:Bearer|Basic)\s+)(?<value>[A-Za-z0-9._~+/=\-]{4,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SpaceKeySecretPattern = new(
        @"(?<prefix>\b(?:password|passwd|pwd|secret|token)\s+)(?<value>""[^""]*""|'[^']*'|[^\s=:][^\s]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "pass", "secret", "token", "apikey", "api_key", "apiKey",
        "access_key", "accessKey", "private_key", "privateKey", "authorization", "ticket",
        "credential", "credentials", "device_secret", "deviceSecret", "client_secret", "clientSecret",
    };

    public static string Redact(string? command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return command ?? string.Empty;
        }
        string result = EnvSecretPattern.Replace(command, m => m.Groups["key"].Value + "***");
        result = DigestHeaderPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        result = AuthorizationHeaderPattern.Replace(result, m => m.Groups["key"].Value + "***");
        result = KeyValuePattern.Replace(result, m => m.Groups["key"].Value + "***");
        result = FlagPattern.Replace(result, m => m.Groups["flag"].Value + "***");
        result = ShortPassFlagPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        result = UserInfoPattern.Replace(result, m => m.Groups["prefix"].Value + m.Groups["user"].Value + ":***");
        result = AttachedShortPassPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        result = SecureStringPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        result = BearerBasicPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        result = SpaceKeySecretPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        return result;
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static bool IsSensitiveKey(string key)
    {
        string normalized = key.Replace("-", string.Empty).Replace("_", string.Empty);
        if (normalized.Equals("idempotencyKey", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("tokenFingerprint", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("harnessFingerprint", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("harnessGrantId", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("usedRestrictedToken", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (SensitiveKeys.Contains(key) || SensitiveKeys.Contains(normalized))
        {
            return true;
        }
        string lower = key.ToLowerInvariant();
        return lower.Contains("password") || lower.Contains("passwd") || lower.Contains("secret") ||
               lower.Contains("token") || lower.Contains("authorization") || lower.Contains("ticket") ||
               lower.Contains("apikey") || lower.Contains("api_key") || lower.Contains("privatekey") ||
               lower.Contains("private_key") || lower.Contains("credential");
    }

    public static object? RedactObject(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return Redact(s);
            case IDictionary<string, object?> dict:
                var result = new Dictionary<string, object?>();
                foreach (var kv in dict)
                {
                    result[kv.Key] = IsSensitiveKey(kv.Key) ? "***" : RedactObject(kv.Value);
                }
                return result;
            case System.Collections.IEnumerable list when value is not string:
                var outList = new List<object?>();
                foreach (var item in list)
                {
                    outList.Add(RedactObject(item));
                }
                return outList;
            default:
                return value;
        }
    }
}

/// <summary>
/// 终端/确认界面展示净化：仅转义控制字符（CR/LF/TAB/ESC 等），不脱敏内容（确认提示需完整命令，审计才脱敏）。
/// </summary>
public static class TerminalSanitizer
{
    public static string SanitizeForDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        var sb = new StringBuilder(text.Length + 16);
        foreach (char c in text)
        {
            switch (c)
            {
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\0':
                    sb.Append("\\0");
                    break;
                default:
                    if (char.IsControl(c))
                    {
                        sb.Append("\\x").Append(((int)c).ToString("x2"));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        return sb.ToString();
    }
}
