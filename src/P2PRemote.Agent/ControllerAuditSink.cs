using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Security;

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
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("prevHash")] public string? PrevHash { get; set; }
    [JsonPropertyName("alg")] public string? Alg { get; set; }
    [JsonPropertyName("hash")] public string? Hash { get; set; }
}

public sealed class AuditQuery
{
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    public string? DeviceId { get; set; }
    public string? SessionId { get; set; }
    public string? JobId { get; set; }
    public string? Event { get; set; }
    /// <summary>P0-01：按设备范围过滤（Harness 作用域），空集合返回空结果。</summary>
    public IReadOnlyList<string>? DeviceIds { get; set; }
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
/// - 统一使用 <see cref="SensitiveDataRedactor"/> 脱敏（不误掩码 idempotencyKey）；
/// - 多实例并发安全（文件级静态互斥 + 重试；写失败不中断业务）；
/// - 写入时按日自动清理 90 天前日志；查询按文件/行流式过滤，内存占用受 limit 限制。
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

    private static readonly ConcurrentDictionary<string, object> FileGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly int _retentionDays;
    private readonly TimeProvider _time;
    private DateTime _lastPruneDate = DateTime.MinValue;
    private long _writeFailures;
    private byte[]? _chainKey;

    public ControllerAuditSink(string directory, int retentionDays = 90, TimeProvider? time = null)
    {
        _directory = directory;
        _retentionDays = retentionDays;
        _time = time ?? TimeProvider.System;
        Directory.CreateDirectory(_directory);
        try
        {
            using IDisposable chainLock = AuditChain.AcquireLock(_directory, "controller");
            lock (_gate)
            {
                PruneOldLogsLocked(_time.GetUtcNow());
                _lastPruneDate = _time.GetUtcNow().UtcDateTime.Date;
            }
        }
        catch
        {
            lock (_gate)
            {
                _lastPruneDate = _time.GetUtcNow().UtcDateTime.Date;
            }
        }
    }

    public string DirectoryPath => _directory;
    public long WriteFailures => Interlocked.Read(ref _writeFailures);
    public bool Degraded => Interlocked.Read(ref _writeFailures) > 0;

    public void Write(string eventName, string? sessionId = null, string? jobId = null, string? deviceId = null,
        string? hostAuditId = null, Dictionary<string, object?>? detail = null)
    {
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            var entry = new ControllerAuditEntry
            {
                Ts = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                Event = eventName,
                SessionId = sessionId,
                JobId = jobId,
                DeviceId = deviceId,
                HostAuditId = hostAuditId,
                Detail = detail is null ? null : (Dictionary<string, object?>)SensitiveDataRedactor.RedactObject(detail)!,
            };
            string path = Path.Combine(_directory, $"agent-controller-{now:yyyyMM}.jsonl");
            object fileGate = FileGates.GetOrAdd(Path.GetFullPath(path), _ => new object());
            lock (fileGate)
            {
                using IDisposable chainLock = AuditChain.AcquireLock(_directory, "controller");
                lock (_gate)
                {
                    MaybeDailyPruneLocked(now);
                }
                byte[] key = _chainKey ??= AuditChain.LoadOrCreateKey(_directory, "controller", AuditChain.DefaultProtector);
                AuditChainHead head = AuditChain.ReadHeadForWrite(_directory, "controller", key, "agent-controller-*.jsonl");
                long firstSeq = head.Seq == 0 ? head.Seq + 1 : head.FirstSeq;
                entry.Seq = head.Seq + 1;
                entry.PrevHash = head.Hash;
                entry.Alg = AuditChain.Algorithm;
                entry.Hash = null;
                string unsignedJson = JsonSerializer.Serialize(entry, JsonOptions);
                string hash = AuditChain.ComputeHash(key, entry.PrevHash, unsignedJson);
                entry.Hash = hash;
                string line = JsonSerializer.Serialize(entry, JsonOptions);
                AppendLineWithRetry(path, line + "\n");
                if (!AuditChain.SaveCheckpoint(_directory, "controller", key, firstSeq, entry.Seq, hash))
                {
                    Console.Error.WriteLine("[controller-audit] 检查点写入失败（下次写入将按崩溃恢复校验）");
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _writeFailures);
            try
            {
                Console.Error.WriteLine($"[controller-audit] 写审计失败 event={eventName}: {ex.Message}");
            }
            catch
            {
            }
        }
    }

    private void AppendLineWithRetry(string path, string line)
    {
        Directory.CreateDirectory(_directory);
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(15 * (attempt + 1));
            }
        }
    }

    private void MaybeDailyPruneLocked(DateTimeOffset now)
    {
        DateTime today = now.UtcDateTime.Date;
        if (today > _lastPruneDate)
        {
            PruneOldLogsLocked(now);
            _lastPruneDate = today;
        }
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
        DateTimeOffset? from = query.From;
        DateTimeOffset? to = query.To;
        var items = new List<ControllerAuditEntry>(limit);
        int matched = 0;
        bool hasMore = false;
        List<string> files;
        lock (_gate)
        {
            if (!Directory.Exists(_directory))
            {
                return new AuditQueryResult();
            }
            MaybeDailyPruneLocked(_time.GetUtcNow());
            files = Directory.EnumerateFiles(_directory, "agent-controller-*.jsonl").Where(f => !AuditChain.IsExportFile(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        }
        foreach (string file in files)
        {
            foreach (ControllerAuditEntry entry in EnumerateFile(file))
            {
                if (from is { } f && TryParseTs(entry.Ts) < f)
                {
                    continue;
                }
                if (to is { } t && TryParseTs(entry.Ts) > t)
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(query.DeviceId) && !string.Equals(entry.DeviceId, query.DeviceId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (query.DeviceIds is not null &&
                    (string.IsNullOrEmpty(entry.DeviceId) || !query.DeviceIds.Contains(entry.DeviceId, StringComparer.Ordinal)))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(query.SessionId) && !string.Equals(entry.SessionId, query.SessionId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(query.JobId) && !string.Equals(entry.JobId, query.JobId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(query.Event) && !string.Equals(entry.Event, query.Event, StringComparison.Ordinal))
                {
                    continue;
                }
                if (matched < offset)
                {
                    matched++;
                    continue;
                }
                if (items.Count < limit)
                {
                    items.Add(entry);
                    matched++;
                }
                else
                {
                    hasMore = true;
                    break;
                }
            }
            if (hasMore)
            {
                break;
            }
        }
        string? nextCursor = hasMore
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + items.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : null;
        return new AuditQueryResult { Items = items, NextCursor = nextCursor };
    }

    private static IEnumerable<ControllerAuditEntry> EnumerateFile(string file)
    {
        foreach (string line in AuditChain.ReadLinesShared(file))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            ControllerAuditEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<ControllerAuditEntry>(line, JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            if (entry is not null)
            {
                yield return entry;
            }
        }
    }

    private static DateTimeOffset TryParseTs(string ts) =>
        DateTimeOffset.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : DateTimeOffset.MinValue;

    public int PruneOldLogs(DateTimeOffset now)
    {
        try
        {
            using IDisposable chainLock = AuditChain.AcquireLock(_directory, "controller");
            lock (_gate)
            {
                return PruneOldLogsLocked(now);
            }
        }
        catch
        {
            return 0;
        }
    }

    private int PruneOldLogsLocked(DateTimeOffset now)
    {
        if (_retentionDays <= 0 || !Directory.Exists(_directory))
        {
            return 0;
        }
        DateTime cutoff = now.UtcDateTime.AddDays(-_retentionDays);
        int deleted = 0;
        foreach (string file in Directory.EnumerateFiles(_directory, "agent-controller-*.jsonl"))
        {
            if (AuditChain.IsExportFile(file))
            {
                continue;
            }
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
        if (deleted > 0)
        {
            try
            {
                byte[] key = _chainKey ?? AuditChain.LoadKey(_directory, "controller", AuditChain.DefaultProtector);
                _chainKey = key;
                AuditChain.UpdateCheckpointAfterPruneLocked(_directory, "controller", key, "agent-controller-*.jsonl");
            }
            catch
            {
            }
        }
        return deleted;
    }
}
