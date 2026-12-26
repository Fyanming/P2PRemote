using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Agent;

/// <summary>控制端审计条目（§4.3.3）。</summary>
public sealed class ControllerAuditEntry
{
    [JsonPropertyName("ts")] public string Ts { get; set; } = string.Empty;
    [JsonPropertyName("event")] public string Event { get; set; } = string.Empty;
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("deviceId")] public string? DeviceId { get; set; }
    [JsonPropertyName("hostAuditId")] public string? HostAuditId { get; set; }
    [JsonPropertyName("detail")] public Dictionary<string, object?>? Detail { get; set; }
}

public sealed class AuditQuery
{
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    public string? DeviceId { get; set; }
    public string? SessionId { get; set; }
    public string? JobId { get; set; }
    public string? Event { get; set; }
    public int Limit { get; set; } = 50;
    public string? Cursor { get; set; }
}

public sealed class AuditQueryResult
{
    public IReadOnlyList<ControllerAuditEntry> Items { get; init; } = Array.Empty<ControllerAuditEntry>();
    public string? NextCursor { get; init; }
}

/// <summary>
/// 控制端本机审计：%LocalAppData%\P2PRemote\audit\agent-controller-YYYYMM.jsonl（append-only，保留 90 天）。
/// 记录 api_request/session_open/session_close/exec_requested/job_state/confirm_result/exec_finished/
/// exec_denied/exec_cancelled/reconnect/error；脱敏，不记录 token 与设备密钥。
/// </summary>
public sealed class ControllerAuditSink
{
    public static readonly string[] KnownEvents =
    [
        "api_request", "session_open", "session_close", "exec_requested", "job_state", "confirm_result",
        "exec_finished", "exec_denied", "exec_cancelled", "reconnect", "error",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly int _retentionDays;

    public ControllerAuditSink(string directory, int retentionDays = 90)
    {
        _directory = directory;
        _retentionDays = retentionDays;
        Directory.CreateDirectory(_directory);
        PruneOldLogs(DateTimeOffset.UtcNow);
    }

    public string DirectoryPath => _directory;

    public void Write(string eventName, string? sessionId = null, string? jobId = null, string? deviceId = null,
        string? hostAuditId = null, Dictionary<string, object?>? detail = null)
    {
        var entry = new ControllerAuditEntry
        {
            Ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Event = eventName,
            SessionId = sessionId,
            JobId = jobId,
            DeviceId = deviceId,
            HostAuditId = hostAuditId,
            Detail = detail is null ? null : (Dictionary<string, object?>)Redact(detail)!,
        };
        string line = JsonSerializer.Serialize(entry, JsonOptions);
        lock (_gate)
        {
            string path = Path.Combine(_directory, $"agent-controller-{DateTimeOffset.UtcNow:yyyyMM}.jsonl");
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(line);
            writer.Write('\n');
            writer.Flush();
        }
    }

    private static object? Redact(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return RedactString(s);
            case IDictionary<string, object?> dict:
                var result = new Dictionary<string, object?>();
                foreach (var kv in dict)
                {
                    string k = kv.Key.ToLowerInvariant();
                    bool sensitive = k.Contains("token") || k.Contains("password") || k.Contains("secret") ||
                                     k.Contains("authorization") || k.Contains("ticket") || k.Contains("key");
                    result[kv.Key] = sensitive ? "***" : Redact(kv.Value);
                }
                return result;
            case System.Collections.IEnumerable list:
                var outList = new List<object?>();
                foreach (var item in list)
                {
                    outList.Add(Redact(item));
                }
                return outList;
            default:
                return value;
        }
    }

    private static string RedactString(string value)
    {
        // 仅对常见敏感模式做保守掩码；审计 detail 本身不含 token
        if (value.Length > 512)
        {
            return value[..512] + "…";
        }
        return value;
    }

    public AuditQueryResult Query(AuditQuery query)
    {
        int limit = Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 200);
        int offset = 0;
        if (!string.IsNullOrEmpty(query.Cursor))
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(query.Cursor));
                if (int.TryParse(decoded, out int parsed) && parsed >= 0)
                {
                    offset = parsed;
                }
            }
            catch (FormatException)
            {
            }
        }
        var all = new List<ControllerAuditEntry>();
        lock (_gate)
        {
            if (!Directory.Exists(_directory))
            {
                return new AuditQueryResult();
            }
            foreach (string file in Directory.EnumerateFiles(_directory, "agent-controller-*.jsonl").OrderBy(f => f, StringComparer.Ordinal))
            {
                TryReadFile(file, all);
            }
        }
        all.Sort((a, b) => string.CompareOrdinal(a.Ts, b.Ts));
        IEnumerable<ControllerAuditEntry> filtered = all;
        if (query.From is { } from)
        {
            filtered = filtered.Where(e => TryParseTs(e.Ts) >= from);
        }
        if (query.To is { } to)
        {
            filtered = filtered.Where(e => TryParseTs(e.Ts) <= to);
        }
        if (!string.IsNullOrEmpty(query.DeviceId))
        {
            filtered = filtered.Where(e => string.Equals(e.DeviceId, query.DeviceId, StringComparison.Ordinal));
        }
        if (!string.IsNullOrEmpty(query.SessionId))
        {
            filtered = filtered.Where(e => string.Equals(e.SessionId, query.SessionId, StringComparison.Ordinal));
        }
        if (!string.IsNullOrEmpty(query.JobId))
        {
            filtered = filtered.Where(e => string.Equals(e.JobId, query.JobId, StringComparison.Ordinal));
        }
        if (!string.IsNullOrEmpty(query.Event))
        {
            filtered = filtered.Where(e => string.Equals(e.Event, query.Event, StringComparison.Ordinal));
        }
        List<ControllerAuditEntry> list = filtered.ToList();
        var items = list.Skip(offset).Take(limit).ToList();
        string? nextCursor = offset + limit < list.Count
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + limit).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : null;
        return new AuditQueryResult { Items = items, NextCursor = nextCursor };
    }

    private static void TryReadFile(string file, List<ControllerAuditEntry> output)
    {
        try
        {
            foreach (string line in File.ReadLines(file, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                try
                {
                    ControllerAuditEntry? entry = JsonSerializer.Deserialize<ControllerAuditEntry>(line, JsonOptions);
                    if (entry is not null)
                    {
                        output.Add(entry);
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
    }

    private static DateTimeOffset TryParseTs(string ts) =>
        DateTimeOffset.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : DateTimeOffset.MinValue;

    public int PruneOldLogs(DateTimeOffset now)
    {
        if (_retentionDays <= 0 || !Directory.Exists(_directory))
        {
            return 0;
        }
        DateTime cutoff = now.UtcDateTime.AddDays(-_retentionDays);
        int deleted = 0;
        foreach (string file in Directory.EnumerateFiles(_directory, "agent-controller-*.jsonl"))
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
