using System.Security.Cryptography;
using System.Text.Json.Serialization;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;

namespace P2PRemote.Agent;

public sealed class JobConfirmInfo
{
    [JsonPropertyName("confirmId")] public string? ConfirmId { get; set; }
    [JsonPropertyName("result")] public string? Result { get; set; }
    [JsonPropertyName("decidedAt")] public string? DecidedAt { get; set; }
}

public sealed class JobErrorInfo
{
    [JsonPropertyName("code")] public string Code { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

public sealed class JobOutputChunk
{
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("stream")] public string Stream { get; set; } = "stdout";
    [JsonPropertyName("encoding")] public string Encoding { get; set; } = "utf-8";
    [JsonPropertyName("offset")] public long Offset { get; set; }
    [JsonPropertyName("data")] public string Data { get; set; } = string.Empty;
}

public sealed class JobSnapshot
{
    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = string.Empty;
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = string.Empty;
    [JsonPropertyName("exitCode")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public int? ExitCode { get; set; }
    [JsonPropertyName("signal")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Signal { get; set; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? StartedAt { get; set; }
    [JsonPropertyName("finishedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? FinishedAt { get; set; }
    [JsonPropertyName("durationMs")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? DurationMs { get; set; }
    [JsonPropertyName("outputBytes")] public long OutputBytes { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
    [JsonPropertyName("hostAuditId")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? HostAuditId { get; set; }
    [JsonPropertyName("confirm")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public JobConfirmInfo? Confirm { get; set; }
    [JsonPropertyName("error")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public JobErrorInfo? Error { get; set; }
}

public sealed class JobSubmission
{
    public required string Command { get; init; }
    public string[]? Args { get; init; }
    public string Shell { get; init; } = Channel4Protocol.ShellPowerShell;
    public string? Cwd { get; init; }
    public int TimeoutMs { get; init; } = 60_000;
    public int MaxOutputBytes { get; init; } = 1024 * 1024;
    public string? IdempotencyKey { get; init; }
    public string? Reason { get; init; }
    /// <summary>P1-11：发起请求的 Harness 归属（审计归因，不存 Token 明文）。</summary>
    public string? HarnessFingerprint { get; init; }
    public string? HarnessGrantId { get; init; }
}

public sealed class JobRecord
{
    public required string JobId { get; init; }
    public required string SessionId { get; init; }
    public required string DeviceId { get; init; }
    public string? IdempotencyKey { get; init; }
    public string Shell { get; init; } = Channel4Protocol.ShellPowerShell;
    public string Command { get; init; } = string.Empty;
    public string[]? Args { get; init; }
    public string? Cwd { get; init; }
    public string? Reason { get; init; }
    public string State { get; set; } = Channel4JobStates.Queued;
    public int? ExitCode { get; set; }
    public string? Signal { get; set; }
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public long? DurationMs { get; set; }
    public long OutputBytes { get; set; }
    public bool Truncated { get; set; }
    public string? HostAuditId { get; set; }
    public JobConfirmInfo? Confirm { get; set; }
    public JobErrorInfo? Error { get; set; }
    public required string CreatedAt { get; init; }
    public int TimeoutMs { get; init; }
    public int MaxOutputBytes { get; init; }
    public List<JobOutputChunk> Chunks { get; } = new();
    public long NextSeq { get; set; }
    public bool Evicted { get; set; }
    public bool CancelRequested { get; set; }
    public bool FinishedEventSent { get; set; }
    public bool WaitingConfirmEventSent { get; set; }
    public bool ExecutionStarted { get; set; }
}

/// <summary>控制端作业存储（§4.3.2）：作业状态/输出缓冲（有界、支持 afterSeq 补拉、淘汰后 410）。</summary>
public sealed class JobStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JobRecord> _jobs = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();
    private readonly long _maxTotalBufferBytes;
    private readonly int _maxJobs;

    public JobStore(long maxTotalBufferBytes = 8 * 1024 * 1024, int maxJobs = 2048)
    {
        _maxTotalBufferBytes = Math.Max(1024, maxTotalBufferBytes);
        _maxJobs = Math.Max(64, maxJobs);
    }

    public static string NewJobId() => "job_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    public JobRecord Create(string sessionId, string deviceId, JobSubmission submission)
    {
        var record = new JobRecord
        {
            JobId = NewJobId(),
            SessionId = sessionId,
            DeviceId = deviceId,
            IdempotencyKey = submission.IdempotencyKey,
            Shell = submission.Shell,
            Command = submission.Command,
            Args = submission.Args,
            Cwd = submission.Cwd,
            Reason = submission.Reason,
            State = Channel4JobStates.Queued,
            CreatedAt = NowIso(),
            TimeoutMs = submission.TimeoutMs,
            MaxOutputBytes = submission.MaxOutputBytes,
        };
        lock (_gate)
        {
            _jobs[record.JobId] = record;
            _order.Add(record.JobId);
            while (_jobs.Count > _maxJobs)
            {
                int idx = _order.FindIndex(id => _jobs.TryGetValue(id, out JobRecord? j) && Channel4JobStates.IsTerminal(j.State));
                if (idx < 0)
                {
                    break;
                }
                string evict = _order[idx];
                _order.RemoveAt(idx);
                _jobs.Remove(evict);
            }
        }
        return record;
    }

    public JobRecord? Find(string jobId)
    {
        lock (_gate)
        {
            return _jobs.TryGetValue(jobId, out JobRecord? r) ? r : null;
        }
    }

    public bool Update(string jobId, Action<JobRecord> update)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out JobRecord? r))
            {
                return false;
            }
            update(r);
            return true;
        }
    }

    public IReadOnlyList<JobRecord> SnapshotAll()
    {
        lock (_gate)
        {
            return _jobs.Values.ToList();
        }
    }

    /// <summary>P1-09：返回不可变深拷贝快照（锁内复制 Chunks/状态），供 UI 线程安全遍历。</summary>
    public IReadOnlyList<JobRecord> SnapshotAllClones()
    {
        lock (_gate)
        {
            return _jobs.Values.Select(CloneJob).ToList();
        }
    }

    public static JobRecord CloneJob(JobRecord src)
    {
        var clone = new JobRecord
        {
            JobId = src.JobId,
            SessionId = src.SessionId,
            DeviceId = src.DeviceId,
            IdempotencyKey = src.IdempotencyKey,
            Shell = src.Shell,
            Command = src.Command,
            Args = src.Args is null ? null : (string[])src.Args.Clone(),
            Cwd = src.Cwd,
            Reason = src.Reason,
            State = src.State,
            ExitCode = src.ExitCode,
            Signal = src.Signal,
            StartedAt = src.StartedAt,
            FinishedAt = src.FinishedAt,
            DurationMs = src.DurationMs,
            OutputBytes = src.OutputBytes,
            Truncated = src.Truncated,
            HostAuditId = src.HostAuditId,
            Confirm = src.Confirm is null ? null : new JobConfirmInfo { ConfirmId = src.Confirm.ConfirmId, Result = src.Confirm.Result, DecidedAt = src.Confirm.DecidedAt },
            Error = src.Error is null ? null : new JobErrorInfo { Code = src.Error.Code, Message = src.Error.Message },
            CreatedAt = src.CreatedAt,
            TimeoutMs = src.TimeoutMs,
            MaxOutputBytes = src.MaxOutputBytes,
            NextSeq = src.NextSeq,
            Evicted = src.Evicted,
            CancelRequested = src.CancelRequested,
            FinishedEventSent = src.FinishedEventSent,
            WaitingConfirmEventSent = src.WaitingConfirmEventSent,
            ExecutionStarted = src.ExecutionStarted,
        };
        foreach (JobOutputChunk c in src.Chunks)
        {
            clone.Chunks.Add(new JobOutputChunk { Seq = c.Seq, Stream = c.Stream, Encoding = c.Encoding, Offset = c.Offset, Data = c.Data });
        }
        return clone;
    }

    public bool TryGetBySessionIdempotency(string sessionId, string idempotencyKey, out JobRecord? record)
    {
        lock (_gate)
        {
            record = _jobs.Values.FirstOrDefault(j =>
                j.SessionId == sessionId && j.IdempotencyKey == idempotencyKey);
            return record is not null;
        }
    }

    public bool TrySnapshot(string jobId, out JobSnapshot? snapshot)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out JobRecord? job))
            {
                snapshot = null;
                return false;
            }
            snapshot = ToSnapshot(job);
            return true;
        }
    }

    public static JobSnapshot ToSnapshot(JobRecord job) => new()
    {
        JobId = job.JobId,
        SessionId = job.SessionId,
        DeviceId = job.DeviceId,
        State = job.State,
        ExitCode = job.ExitCode,
        Signal = job.Signal,
        StartedAt = job.StartedAt,
        FinishedAt = job.FinishedAt,
        DurationMs = job.DurationMs,
        OutputBytes = job.OutputBytes,
        Truncated = job.Truncated,
        HostAuditId = job.HostAuditId,
        Confirm = job.Confirm,
        Error = job.Error,
    };

    public (bool Ok, JobOutputChunk? Chunk, bool Truncated) AppendOutput(string jobId, ExecOutput output, int maxOutputBytes)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out JobRecord? job))
            {
                return (false, null, false);
            }
            long remaining = maxOutputBytes - job.OutputBytes;
            if (remaining <= 0)
            {
                job.Truncated = true;
                return (true, null, true);
            }
            string encoding = string.IsNullOrEmpty(output.Encoding) ? Channel4Protocol.EncodingUtf8 : output.Encoding;
            string data = output.Data ?? string.Empty;
            byte[] raw;
            if (encoding == Channel4Protocol.EncodingBase64)
            {
                try
                {
                    raw = Convert.FromBase64String(data);
                }
                catch (FormatException)
                {
                    return (true, null, false);
                }
            }
            else
            {
                encoding = Channel4Protocol.EncodingUtf8;
                raw = System.Text.Encoding.UTF8.GetBytes(data);
            }
            bool truncatedNow = false;
            if (raw.Length > remaining)
            {
                int cut = encoding == Channel4Protocol.EncodingBase64
                    ? (int)remaining
                    : Utf8TextUtil.CutAtCharBoundary(raw, (int)remaining);
                raw = raw.AsSpan(0, cut).ToArray();
                data = encoding == Channel4Protocol.EncodingBase64
                    ? Convert.ToBase64String(raw)
                    : System.Text.Encoding.UTF8.GetString(raw);
                truncatedNow = true;
                job.Truncated = true;
            }
            if (raw.Length == 0)
            {
                return (true, null, truncatedNow);
            }
            var chunk = new JobOutputChunk
            {
                Seq = job.NextSeq++,
                Stream = output.Stream,
                Encoding = encoding,
                Offset = job.OutputBytes,
                Data = data,
            };
            job.OutputBytes += raw.Length;
            job.Chunks.Add(chunk);
            EnforceGlobalBufferLocked();
            return (true, chunk, truncatedNow);
        }
    }

    public sealed record OutputPage(bool Found, bool Evicted, IReadOnlyList<JobOutputChunk> Chunks, long NextSeq, bool Eof);

    public OutputPage GetOutput(string jobId, long afterSeq)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out JobRecord? job))
            {
                return new OutputPage(false, false, Array.Empty<JobOutputChunk>(), 0, false);
            }
            if (job.Evicted)
            {
                return new OutputPage(true, true, Array.Empty<JobOutputChunk>(), job.NextSeq, true);
            }
            if (afterSeq < 0)
            {
                return new OutputPage(true, true, Array.Empty<JobOutputChunk>(), job.NextSeq, true);
            }
            List<JobOutputChunk> chunks = job.Chunks.Where(c => c.Seq >= afterSeq).ToList();
            bool eof = Channel4JobStates.IsTerminal(job.State);
            return new OutputPage(true, false, chunks, job.NextSeq, eof);
        }
    }

    private void EnforceGlobalBufferLocked()
    {
        long total = _jobs.Values.Sum(j => j.Chunks.Sum(c => (long)System.Text.Encoding.UTF8.GetByteCount(c.Data)));
        if (total <= _maxTotalBufferBytes)
        {
            return;
        }
        foreach (string id in _order)
        {
            if (total <= _maxTotalBufferBytes)
            {
                break;
            }
            if (!_jobs.TryGetValue(id, out JobRecord? job) || job.Evicted || job.Chunks.Count == 0)
            {
                continue;
            }
            if (!Channel4JobStates.IsTerminal(job.State))
            {
                continue;
            }
            total -= job.Chunks.Sum(c => (long)System.Text.Encoding.UTF8.GetByteCount(c.Data));
            job.Chunks.Clear();
            job.Evicted = true;
        }
    }

    public static string NowIso() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
}
