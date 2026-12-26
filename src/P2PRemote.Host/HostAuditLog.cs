using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace P2PRemote.Host;

/// <summary>审计脱敏（§7.4）：命令中的口令/token 等敏感值掩码，同时保留命令 SHA-256 以便比对；输出默认不记录明文。</summary>
public static class AuditRedactor
{
    private static readonly Regex KeyValuePattern = new(
        @"(?<key>\b(?:password|passwd|pwd|token|secret|apikey|api_key|authorization)\b\s*[=:]\s*)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FlagPattern = new(
        @"(?<flag>(?:-Password|--password|-pwd|--token|--secret|--api-key)\s+)(?<value>""[^""]*""|'[^']*'|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BearerPattern = new(
        @"(?<prefix>\bBearer\s+)(?<value>[A-Za-z0-9._\-]{8,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string RedactCommand(string command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return command;
        }
        string result = KeyValuePattern.Replace(command, m => m.Groups["key"].Value + "***");
        result = FlagPattern.Replace(result, m => m.Groups["flag"].Value + "***");
        result = BearerPattern.Replace(result, m => m.Groups["prefix"].Value + "***");
        return result;
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>对任意结构化详情做递归脱敏（敏感键名值替换为 ***）。</summary>
    public static object? RedactObject(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return RedactCommand(s);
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

    private static bool IsSensitiveKey(string key)
    {
        string k = key.ToLowerInvariant();
        return k.Contains("password") || k.Contains("secret") || k.Contains("token") || k.Contains("authorization") ||
               k.Contains("privatekey") || k.Contains("private_key") || k.Contains("ticket");
    }
}

/// <summary>被控端本机 JSONL 审计记录（§5.4 / §7.4）。</summary>
public sealed class HostAuditEntry
{
    [JsonPropertyName("ts")] public string Ts { get; set; } = string.Empty;
    [JsonPropertyName("event")] public string Event { get; set; } = string.Empty;
    [JsonPropertyName("hostAuditId")] public string HostAuditId { get; set; } = string.Empty;
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
    [JsonPropertyName("peerDeviceId")] public string? PeerDeviceId { get; set; }
    [JsonPropertyName("peerIdentityFingerprint")] public string? PeerIdentityFingerprint { get; set; }
    [JsonPropertyName("requester")] public object? Requester { get; set; }
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("commandSha256")] public string? CommandSha256 { get; set; }
    [JsonPropertyName("cwd")] public string? Cwd { get; set; }
    [JsonPropertyName("shell")] public string? Shell { get; set; }
    [JsonPropertyName("riskLevel")] public string? RiskLevel { get; set; }
    [JsonPropertyName("policyDecision")] public string? PolicyDecision { get; set; }
    [JsonPropertyName("confirmId")] public string? ConfirmId { get; set; }
    [JsonPropertyName("confirmResult")] public string? ConfirmResult { get; set; }
    [JsonPropertyName("exitCode")] public int? ExitCode { get; set; }
    [JsonPropertyName("durationMs")] public long? DurationMs { get; set; }
    [JsonPropertyName("outputBytes")] public long? OutputBytes { get; set; }
    [JsonPropertyName("truncated")] public bool? Truncated { get; set; }
    [JsonPropertyName("hostVersion")] public string? HostVersion { get; set; }
    [JsonPropertyName("policyVersion")] public int? PolicyVersion { get; set; }
    [JsonPropertyName("detail")] public object? Detail { get; set; }
}

/// <summary>
/// 被控端权威审计：%ProgramData%\P2PRemote\audit\agent-host-YYYYMM.jsonl，append-only，默认保留 90 天。
/// 不记录输出全文、连接密码、device_secret、账号 token、票据、E2E 私钥/会话密钥。
/// </summary>
public sealed class HostAuditLog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly int _retentionDays;

    public HostAuditLog(string directory, int retentionDays = 90)
    {
        _directory = directory;
        _retentionDays = retentionDays;
        Directory.CreateDirectory(_directory);
        PruneOldLogs(DateTimeOffset.UtcNow);
    }

    public string DirectoryPath => _directory;

    public static string NewAuditId() => "ha_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    public string CurrentFilePath(DateTimeOffset? now = null) =>
        Path.Combine(_directory, $"agent-host-{(now ?? DateTimeOffset.UtcNow):yyyyMM}.jsonl");

    public void Write(string eventName, Action<HostAuditEntry> fill)
    {
        var entry = new HostAuditEntry
        {
            Ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Event = eventName,
        };
        fill(entry);
        if (entry.Requester is not null)
        {
            entry.Requester = AuditRedactor.RedactObject(entry.Requester);
        }
        if (entry.Detail is not null)
        {
            entry.Detail = AuditRedactor.RedactObject(entry.Detail);
        }
        string line = JsonSerializer.Serialize(entry, JsonOptions);
        lock (_gate)
        {
            string path = CurrentFilePath();
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(line);
            writer.Write('\n');
            writer.Flush();
        }
    }

    /// <summary>清理超过保留期（默认 90 天）的月度审计文件（按文件最后写入时间；只删本模块命名文件）。</summary>
    public int PruneOldLogs(DateTimeOffset now)
    {
        if (_retentionDays <= 0 || !Directory.Exists(_directory))
        {
            return 0;
        }
        DateTime cutoff = now.UtcDateTime.AddDays(-_retentionDays);
        int deleted = 0;
        foreach (string file in Directory.EnumerateFiles(_directory, "agent-host-*.jsonl"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                    deleted++;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return deleted;
    }
}
