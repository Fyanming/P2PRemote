using System.Text;
using System.Text.Json;

namespace P2PRemote.Session.Security;

/// <summary>审计查看器行模型（控制端/被控端 JSONL 通用）。</summary>
public sealed class AuditLogRow
{
    public string Timestamp { get; init; } = string.Empty;
    public string Event { get; init; } = string.Empty;
    public string? SessionId { get; init; }
    public string? JobId { get; init; }
    public string? DeviceId { get; init; }
    public string? HostAuditId { get; init; }
    public string? ConfirmId { get; init; }
    public string? RiskLevel { get; init; }
    public string? Command { get; init; }
    public string? Summary { get; init; }
    public string? DetailText { get; init; }
    public string RawJson { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public int LineNumber { get; init; }

    public string Associations => string.Join(" · ",
        new[] { SessionId, JobId, HostAuditId, ConfirmId }
            .Where(v => !string.IsNullOrEmpty(v)));

    public string Tone
    {
        get
        {
            string e = Event.ToLowerInvariant();
            if (e is "error" || e.Contains("denied") || e.Contains("reject") || e.Contains("unauthorized") || e.Contains("401"))
            {
                return "Danger";
            }
            if (e.Contains("finish") || e.Contains("approve") || e == "session_open")
            {
                return "Ok";
            }
            if (e.Contains("cancel") || e.Contains("timeout") || e.Contains("reconnect") || e.Contains("required") || e.Contains("unknown"))
            {
                return "Warn";
            }
            return "Info";
        }
    }

    public string TimeText => DateTimeOffset.TryParse(Timestamp, out DateTimeOffset t) ? t.ToLocalTime().ToString("HH:mm:ss") : Timestamp;
}

/// <summary>审计文件读取/过滤工具（查看器与导出共用，只读；不修改文件）。</summary>
public static class AuditLogReader
{
    /// <summary>P1-05：按最新优先读取；排除导出文件；单文件超过 maxRows 时保留最新 N 条（非最早）；共享只读不阻塞写入。</summary>
    public static IReadOnlyList<AuditLogRow> ReadDirectory(string directory, string pattern = "*.jsonl", int maxRows = 3000)
    {
        var rows = new List<AuditLogRow>();
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory) || maxRows <= 0)
        {
            return rows;
        }
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, pattern)
                .Where(f => !IsExportFile(f))
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return rows;
        }
        foreach (string file in files)
        {
            int remaining = maxRows - rows.Count;
            if (remaining <= 0)
            {
                break;
            }
            var fileRows = new Queue<AuditLogRow>();
            int lineNo = 0;
            try
            {
                foreach (string line in AuditChain.ReadLinesShared(file))
                {
                    lineNo++;
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }
                    AuditLogRow? row = TryParse(line, Path.GetFileName(file), lineNo);
                    if (row is null)
                    {
                        continue;
                    }
                    fileRows.Enqueue(row);
                    while (fileRows.Count > remaining)
                    {
                        fileRows.Dequeue();
                    }
                }
            }
            catch
            {
            }
            rows.AddRange(fileRows);
        }
        return rows.OrderByDescending(r => r.Timestamp, StringComparer.Ordinal)
            .ThenBy(r => r.FileName, StringComparer.Ordinal)
            .ThenByDescending(r => r.LineNumber)
            .Take(maxRows)
            .ToList();
    }

    public static bool IsExportFile(string path) =>
        Path.GetFileName(path).Contains("-export-", StringComparison.OrdinalIgnoreCase);

    private static AuditLogRow? TryParse(string line, string fileName, int lineNo)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            string Get(string name) =>
                root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : string.Empty;
            string? GetNullable(string name) =>
                root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            string eventName = Get("event");
            string ts = Get("ts");
            if (string.IsNullOrEmpty(ts))
            {
                ts = Get("tsUtc");
            }
            string? detailText = null;
            if (root.TryGetProperty("detail", out JsonElement detail) && detail.ValueKind != JsonValueKind.Null)
            {
                detailText = detail.ValueKind == JsonValueKind.String ? detail.GetString() : detail.GetRawText();
            }
            string? risk = GetNullable("riskLevel");
            if (string.IsNullOrEmpty(risk) && root.TryGetProperty("detail", out JsonElement d2) && d2.ValueKind == JsonValueKind.Object &&
                d2.TryGetProperty("riskLevel", out JsonElement r2) && r2.ValueKind == JsonValueKind.String)
            {
                risk = r2.GetString();
            }
            string? command = GetNullable("command");
            string? summary = GetNullable("summary");
            string? confirm = GetNullable("confirmResult");
            string? policy = GetNullable("policyDecision");
            string? exitCode = root.TryGetProperty("exitCode", out JsonElement ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetRawText() : null;
            string? errorCode = GetNullable("code");
            var summaryParts = new List<string>();
            if (!string.IsNullOrEmpty(confirm)) summaryParts.Add("confirm=" + confirm);
            if (!string.IsNullOrEmpty(risk)) summaryParts.Add("risk=" + risk);
            if (!string.IsNullOrEmpty(policy)) summaryParts.Add("policy=" + policy);
            if (!string.IsNullOrEmpty(exitCode)) summaryParts.Add("exit=" + exitCode);
            if (!string.IsNullOrEmpty(errorCode)) summaryParts.Add("code=" + errorCode);
            if (!string.IsNullOrEmpty(command)) summaryParts.Add("cmd=" + command);
            if (!string.IsNullOrEmpty(summary)) summaryParts.Add(summary);
            else if (summaryParts.Count == 0 && !string.IsNullOrEmpty(detailText)) summaryParts.Add(Truncate(detailText, 160));
            return new AuditLogRow
            {
                Timestamp = ts,
                Event = eventName,
                SessionId = GetNullable("sessionId"),
                JobId = GetNullable("jobId"),
                DeviceId = GetNullable("deviceId") ?? GetNullable("peerDeviceId"),
                HostAuditId = GetNullable("hostAuditId"),
                ConfirmId = GetNullable("confirmId"),
                RiskLevel = risk,
                Command = command,
                Summary = summary ?? string.Join(" · ", summaryParts),
                DetailText = detailText,
                RawJson = line,
                FileName = fileName,
                LineNumber = lineNo,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    public static IReadOnlyList<AuditLogRow> Filter(IEnumerable<AuditLogRow> rows, string? search, string? category)
    {
        IEnumerable<AuditLogRow> query = rows;
        if (!string.IsNullOrEmpty(category) && category != "全部")
        {
            query = category switch
            {
                "会话" => query.Where(r => r.Event.StartsWith("session", StringComparison.OrdinalIgnoreCase)),
                "作业" => query.Where(r => r.Event.Contains("exec", StringComparison.OrdinalIgnoreCase) || r.Event.Contains("job", StringComparison.OrdinalIgnoreCase)),
                "确认" => query.Where(r => r.Event.Contains("confirm", StringComparison.OrdinalIgnoreCase)),
                "错误" => query.Where(r => r.Event is "error" || r.Event.Contains("denied", StringComparison.OrdinalIgnoreCase) || r.Event.Contains("401", StringComparison.OrdinalIgnoreCase)),
                "接入" => query.Where(r => r.Event.StartsWith("harness", StringComparison.OrdinalIgnoreCase) || r.Event.StartsWith("api", StringComparison.OrdinalIgnoreCase)),
                _ => query,
            };
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            string needle = search.Trim();
            query = query.Where(r =>
                r.Event.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                (r.Summary?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true) ||
                (r.RawJson.Contains(needle, StringComparison.OrdinalIgnoreCase)) ||
                (r.Associations.Contains(needle, StringComparison.OrdinalIgnoreCase)));
        }
        return query.ToList();
    }
}
