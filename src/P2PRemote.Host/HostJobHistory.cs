using P2PRemote.Session.Channel4;

namespace P2PRemote.Host;

/// <summary>Host 端作业历史记录（内存有界；跨连接保留以支持断线重连后的 job_status_query 与幂等去重）。</summary>
public sealed class HostJobRecord
{
    public required string JobId { get; init; }
    public string? IdempotencyKey { get; init; }
    public required string SessionId { get; init; }
    public string State { get; set; } = Channel4JobStates.Queued;
    public required string HostAuditId { get; init; }
    public string? StartedAt { get; set; }
    public int? ExitCode { get; set; }
    public long? LastOutputSeq { get; set; }
    public Channel4Message? WaitingMessage { get; set; }
    public Channel4Message? AcceptedMessage { get; set; }
    public Channel4Message? TerminalMessage { get; set; }
    public long UpdatedAtMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>Host 级作业历史（有限容量，优先淘汰最旧的终态记录）。</summary>
public sealed class HostJobHistory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, HostJobRecord> _byJobId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byIdempotencyKey = new(StringComparer.Ordinal);
    private readonly List<string> _insertionOrder = new();
    private readonly int _capacity;

    public HostJobHistory(int capacity = 512)
    {
        _capacity = Math.Max(16, capacity);
    }

    public bool TryGet(string? jobId, string? idempotencyKey, out HostJobRecord? record)
    {
        lock (_gate)
        {
            record = null;
            if (!string.IsNullOrEmpty(jobId) && _byJobId.TryGetValue(jobId, out record))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(idempotencyKey) &&
                _byIdempotencyKey.TryGetValue(idempotencyKey, out string? mappedJobId) &&
                _byJobId.TryGetValue(mappedJobId, out record))
            {
                return true;
            }
            return false;
        }
    }

    public void Register(HostJobRecord record)
    {
        lock (_gate)
        {
            _byJobId[record.JobId] = record;
            if (!string.IsNullOrEmpty(record.IdempotencyKey))
            {
                _byIdempotencyKey[record.IdempotencyKey] = record.JobId;
            }
            _insertionOrder.Add(record.JobId);
            PruneLocked();
        }
    }

    public void Update(string jobId, Action<HostJobRecord> update)
    {
        lock (_gate)
        {
            if (_byJobId.TryGetValue(jobId, out HostJobRecord? record))
            {
                update(record);
                record.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
        }
    }

    public HostJobRecord? Snapshot(string? jobId)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(jobId) || !_byJobId.TryGetValue(jobId, out HostJobRecord? record))
            {
                return null;
            }
            return new HostJobRecord
            {
                JobId = record.JobId,
                IdempotencyKey = record.IdempotencyKey,
                SessionId = record.SessionId,
                State = record.State,
                HostAuditId = record.HostAuditId,
                StartedAt = record.StartedAt,
                ExitCode = record.ExitCode,
                LastOutputSeq = record.LastOutputSeq,
                WaitingMessage = record.WaitingMessage,
                AcceptedMessage = record.AcceptedMessage,
                TerminalMessage = record.TerminalMessage,
                UpdatedAtMs = record.UpdatedAtMs,
            };
        }
    }

    private void PruneLocked()
    {
        while (_insertionOrder.Count > _capacity)
        {
            // 优先淘汰最早的终态记录；若都未终态则淘汰最早
            int index = _insertionOrder.FindIndex(id =>
                _byJobId.TryGetValue(id, out HostJobRecord? r) && Channel4JobStates.IsTerminal(r.State));
            if (index < 0)
            {
                index = 0;
            }
            string evictId = _insertionOrder[index];
            _insertionOrder.RemoveAt(index);
            if (_byJobId.Remove(evictId, out HostJobRecord? evicted) && !string.IsNullOrEmpty(evicted.IdempotencyKey))
            {
                _byIdempotencyKey.Remove(evicted.IdempotencyKey);
            }
        }
    }
}
