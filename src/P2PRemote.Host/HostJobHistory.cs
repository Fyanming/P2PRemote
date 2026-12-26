using System.IO;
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

/// <summary>
/// Host 进程级作业历史（有限容量，优先淘汰最旧的终态记录）。
/// 幂等键按 (控制器逻辑 sessionId, idempotencyKey) 作用域隔离，避免跨会话复用幂等键错误重放旧 jobId（DEF-08）；
/// 生产 Host 应使用 <see cref="Shared"/> 或显式进程级单例注入所有连接（DEF-09）。
/// </summary>
public sealed class HostJobHistory
{
    /// <summary>Host 进程级默认共享历史（生产 runner 应使用同一实例贯穿所有连接）。</summary>
    public static HostJobHistory Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, HostJobRecord> _byJobId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _bySessionKey = new(StringComparer.Ordinal);
    private readonly List<string> _insertionOrder = new();
    private readonly int _capacity;

    public HostJobHistory(int capacity = 512)
    {
        _capacity = Math.Max(16, capacity);
    }

    private static string ScopeKey(string? sessionId, string idempotencyKey) =>
        (sessionId ?? string.Empty) + "\u0000" + idempotencyKey;

    public bool TryGet(string? jobId, string? idempotencyKey, string? sessionId, out HostJobRecord? record)
    {
        lock (_gate)
        {
            record = null;
            if (!string.IsNullOrEmpty(jobId) && _byJobId.TryGetValue(jobId, out record))
            {
                if (string.IsNullOrEmpty(sessionId) || string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
                {
                    return true;
                }
                record = null;
            }
            if (!string.IsNullOrEmpty(idempotencyKey) &&
                _bySessionKey.TryGetValue(ScopeKey(sessionId, idempotencyKey), out string? mappedJobId) &&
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
                _bySessionKey[ScopeKey(record.SessionId, record.IdempotencyKey)] = record.JobId;
            }
            _insertionOrder.Add(record.JobId);
            PruneLocked(record.SessionId, record.IdempotencyKey);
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

    public HostJobRecord? Snapshot(string? jobId, string? sessionId = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(jobId) || !_byJobId.TryGetValue(jobId, out HostJobRecord? record))
            {
                return null;
            }
            if (!string.IsNullOrEmpty(sessionId) && !string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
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

    private void PruneLocked(string currentSessionId, string? currentIdempotencyKey)
    {
        while (_insertionOrder.Count > _capacity)
        {
            int index = _insertionOrder.FindIndex(id =>
                _byJobId.TryGetValue(id, out HostJobRecord? r) && Channel4JobStates.IsTerminal(r.State));
            if (index < 0)
            {
                index = 0;
            }
            string evictId = _insertionOrder[index];
            if (string.Equals(evictId, _insertionOrder[^1], StringComparison.Ordinal) &&
                _byJobId.TryGetValue(evictId, out HostJobRecord? justAdded) &&
                justAdded.SessionId == currentSessionId && justAdded.IdempotencyKey == currentIdempotencyKey)
            {
                // 避免刚注册的记录恰好在满容量时被淘汰
                index = 0;
                evictId = _insertionOrder[0];
            }
            _insertionOrder.RemoveAt(index);
            if (_byJobId.Remove(evictId, out HostJobRecord? evicted) && !string.IsNullOrEmpty(evicted.IdempotencyKey))
            {
                _bySessionKey.Remove(ScopeKey(evicted.SessionId, evicted.IdempotencyKey));
            }
        }
    }
}
