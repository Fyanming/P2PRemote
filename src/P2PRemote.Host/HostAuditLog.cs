using System.IO;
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
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("prevHash")] public string? PrevHash { get; set; }
    [JsonPropertyName("alg")] public string? Alg { get; set; }
    [JsonPropertyName("hash")] public string? Hash { get; set; }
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
    private byte[]? _chainKey;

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
            string path = CurrentFilePath(now);
            object fileGate = FileGates.GetOrAdd(Path.GetFullPath(path), _ => new object());
            lock (fileGate)
            {
                lock (_gate)
                {
                    MaybeDailyPruneLocked(now);
                }
                byte[] key = _chainKey ??= AuditChain.LoadOrCreateKey(_directory, "host", AuditChain.DefaultProtector);
                AuditChainHead head = AuditChain.ReadHead(_directory, "host", key, "agent-host-*.jsonl");
                entry.Seq = head.Seq + 1;
                entry.PrevHash = head.Hash;
                entry.Alg = AuditChain.Algorithm;
                entry.Hash = null;
                string unsignedJson = JsonSerializer.Serialize(entry, JsonOptions);
                string hash = AuditChain.ComputeHash(key, entry.PrevHash, unsignedJson);
                entry.Hash = hash;
                string line = JsonSerializer.Serialize(entry, JsonOptions);
                AppendLineWithRetry(path, line, now);
                AuditChain.SaveCheckpoint(_directory, "host", key, entry.Seq, hash);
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

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> AclApplied =
        new(StringComparer.OrdinalIgnoreCase);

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
            else if (AclApplied.TryAdd(_directory, 0))
            {
                ApplyWindowsAcl(_directory);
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

    /// <summary>
    /// DEF-20：Windows 审计目录 ACL —— 关闭继承，SYSTEM/Administrators/当前用户可写，Users 只读（防普通用户篡改审计）。
    /// 使用 icacls + 明确 SID（避免本地化组名差异）；失败仅记录告警，不阻塞审计写入。
    /// </summary>
    private void ApplyWindowsAcl(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            string currentUserSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "icacls.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(directory);
            psi.ArgumentList.Add("/inheritance:r");
            psi.ArgumentList.Add("/grant:r");
            psi.ArgumentList.Add("*S-1-5-18:(OI)(CI)F");      // SYSTEM
            psi.ArgumentList.Add("*S-1-5-32-544:(OI)(CI)F"); // Administrators
            if (!string.IsNullOrEmpty(currentUserSid))
            {
                psi.ArgumentList.Add("*" + currentUserSid + ":(OI)(CI)F");
            }
            psi.ArgumentList.Add("*S-1-5-32-545:(OI)(CI)R"); // Users 只读
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                _onWriteError?.Invoke($"设置审计目录 ACL 失败（无法启动 icacls）: {directory}");
                return;
            }
            if (!process.WaitForExit(5000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                }
                _onWriteError?.Invoke($"设置审计目录 ACL 超时: {directory}");
                return;
            }
            if (process.ExitCode != 0)
            {
                string err = process.StandardError.ReadToEnd();
                _onWriteError?.Invoke($"设置审计目录 ACL 失败 exit={process.ExitCode}: {err.Trim()}");
            }
        }
        catch (Exception ex)
        {
            _onWriteError?.Invoke($"设置审计目录 ACL 异常: {ex.Message}");
        }
    }
}
