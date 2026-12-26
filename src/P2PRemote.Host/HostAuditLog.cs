using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Security;

namespace P2PRemote.Host;

/// <summary>兼容壳：审计脱敏统一委托给 <see cref="SensitiveDataRedactor"/>（Host 与 Controller 共用规则）。</summary>
public static class AuditRedactor
{
    public static string RedactCommand(string command) => SensitiveDataRedactor.Redact(command);
    public static string Sha256Hex(string text) => SensitiveDataRedactor.Sha256Hex(text);
    public static object? RedactObject(object? value) => SensitiveDataRedactor.RedactObject(value);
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
/// - 进程内多实例并发安全（按文件全路径静态互斥 + 追加写入重试；Write 不向业务抛异常，失败计数/告警）；
/// - 写入时按 UTC 日期自动执行 90 天清理（无需重启）；单文件超过 <see cref="MaxFileBytes"/> 自动轮转；
/// - 不记录输出全文、连接密码、device_secret、账号 token、票据、E2E 私钥/会话密钥。
/// </summary>
public sealed class HostAuditLog
{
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
    private readonly long _maxFileBytes;
    private readonly Action<string>? _onWriteError;
    private DateTime _lastPruneDate = DateTime.MinValue;
    private long _writeFailures;
    private long _rollSequence;

    public HostAuditLog(
        string directory,
        int retentionDays = 90,
        TimeProvider? time = null,
        long maxFileBytes = 64L * 1024 * 1024,
        Action<string>? onWriteError = null)
    {
        _directory = directory;
        _retentionDays = retentionDays;
        _time = time ?? TimeProvider.System;
        _maxFileBytes = Math.Max(256, maxFileBytes);
        _onWriteError = onWriteError ?? (msg => Console.Error.WriteLine($"[host-audit] {msg}"));
        TouchDirectory();
        lock (_gate)
        {
            PruneOldLogsLocked(_time.GetUtcNow());
            _lastPruneDate = _time.GetUtcNow().UtcDateTime.Date;
        }
    }

    public string DirectoryPath => _directory;

    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    public bool Degraded => Interlocked.Read(ref _writeFailures) > 0;

    public static string NewAuditId() => "ha_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    public string CurrentFilePath(DateTimeOffset? now = null) =>
        Path.Combine(_directory, $"agent-host-{(now ?? _time.GetUtcNow()):yyyyMM}.jsonl");

    public void Write(string eventName, Action<HostAuditEntry> fill)
    {
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            var entry = new HostAuditEntry
            {
                Ts = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                Event = eventName,
            };
            fill(entry);
            if (entry.Requester is not null)
            {
                entry.Requester = SensitiveDataRedactor.RedactObject(entry.Requester);
            }
            if (entry.Detail is not null)
            {
                entry.Detail = SensitiveDataRedactor.RedactObject(entry.Detail);
            }
            string line = JsonSerializer.Serialize(entry, JsonOptions);
            string path = CurrentFilePath(now);
            object fileGate = FileGates.GetOrAdd(Path.GetFullPath(path), _ => new object());
            lock (fileGate)
            {
                lock (_gate)
                {
                    MaybeDailyPruneLocked(now);
                }
                AppendLineWithRetry(path, line, now);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _writeFailures);
            try
            {
                _onWriteError?.Invoke($"写审计失败 event={eventName}: {ex.Message}");
            }
            catch
            {
            }
        }
    }

    private void AppendLineWithRetry(string path, string line, DateTimeOffset now)
    {
        Directory.CreateDirectory(_directory);
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                RollIfNeeded(path, now);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(15 * (attempt + 1));
            }
        }
    }

    private void RollIfNeeded(string path, DateTimeOffset now)
    {
        if (!File.Exists(path))
        {
            return;
        }
        var info = new FileInfo(path);
        if (info.Length < _maxFileBytes)
        {
            return;
        }
        long seq = Interlocked.Increment(ref _rollSequence);
        string rolled = Path.Combine(_directory, $"agent-host-{now:yyyyMM}.{now:yyyyMMddHHmmssfff}.{seq}.jsonl");
        try
        {
            File.Move(path, rolled, overwrite: true);
        }
        catch (IOException)
        {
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

    /// <summary>清理超过保留期（默认 90 天）的月度审计文件（按文件最后写入时间；只删本模块命名文件）。</summary>
    public int PruneOldLogs(DateTimeOffset now)
    {
        lock (_gate)
        {
            return PruneOldLogsLocked(now);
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

    private void TouchDirectory()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _writeFailures);
            try
            {
                _onWriteError?.Invoke($"创建审计目录失败 {_directory}: {ex.Message}");
            }
            catch
            {
            }
        }
    }
}
