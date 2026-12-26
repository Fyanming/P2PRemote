using System.Security.Cryptography;
using System.Text.Json.Serialization;
using P2PRemote.Crypto;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;
using P2PRemote.Transport;

namespace P2PRemote.Agent;

/// <summary>本机 API 错误（映射 §4.5 错误码与 HTTP 状态码）。</summary>
public sealed class AgentApiException : Exception
{
    public AgentApiException(int status, string code, string message, int? retryAfterMs = null) : base(message)
    {
        Status = status;
        Code = code;
        RetryAfterMs = retryAfterMs;
    }

    public int Status { get; }
    public string Code { get; }
    public int? RetryAfterMs { get; }
}

public interface IAgentEventSink
{
    void Publish(string eventName, string? sessionId, string? jobId, object data);
}

public sealed class SessionErrorInfo
{
    [JsonPropertyName("code")] public string Code { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

public sealed class SessionPolicySnapshot
{
    [JsonPropertyName("agentEnabled")] public bool AgentEnabled { get; set; }
    [JsonPropertyName("policyVersion")] public int PolicyVersion { get; set; }
}

public sealed class SessionSnapshot
{
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = string.Empty;
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = "connecting";
    [JsonPropertyName("reused")] public bool Reused { get; set; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = string.Empty;
    [JsonPropertyName("lastActivityAt")] public string? LastActivityAt { get; set; }
    [JsonPropertyName("capabilities")] public AgentCapabilities? Capabilities { get; set; }
    [JsonPropertyName("policy")] public SessionPolicySnapshot? Policy { get; set; }
    [JsonPropertyName("adminMode")] public string? AdminMode { get; set; }
    [JsonPropertyName("error")] public SessionErrorInfo? Error { get; set; }
}

public sealed class AgentSession
{
    internal readonly object Gate = new();
    internal readonly Queue<JobRecord> Queue = new();
    internal AgentTransportSession? Transport;
    internal AgentExecClient? ExecClient;
    internal JobRecord? CurrentJob;
    internal readonly CancellationTokenSource Cts = new();
    internal Task? ConnectTask;
    internal Task? ReconnectTask;
    internal AgentApiException? ConnectFailure;
    internal bool Closing;
    internal bool Reconnecting;
    internal string? ErrorCode;
    internal string? ErrorMessage;
    internal string AdminMode = "disabled";
    internal AgentCapabilities? Capabilities;
    internal SessionPolicySnapshot? Policy;

    public string SessionId { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public string State { get; internal set; } = "connecting";
    public string CreatedAt { get; init; } = string.Empty;
    public string? LastActivityAt { get; internal set; }
    public bool Reused { get; internal set; }
    public int ReconnectAttempts { get; internal set; }
    public string? StatusQueryJobId { get; internal set; }
}

/// <summary>
/// 会话池（§3.1 / §4.3）：每设备 1 会话、同账号、允许设备列表、按会话串行作业队列、全局并发上限、
/// 断线重连对账（at-most-once，不自动重发 exec_request）、管理员请求与策略缓存。
/// </summary>
public sealed class AgentSessionPool : IAsyncDisposable
{
    private readonly AgentSettings _settings;
    private readonly IAgentTransport _transport;
    private readonly IAccountDeviceDirectory _directory;
    private readonly JobStore _jobs;
    private readonly ControllerAuditSink _audit;
    private readonly IAgentEventSink _events;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);
    private readonly List<AgentSession> _sessionOrder = new();
    private readonly Dictionary<string, (AgentCapabilities Capabilities, SessionPolicySnapshot Policy)> _policyCache = new(StringComparer.Ordinal);
    private int _disposed;

    public AgentSessionPool(
        AgentSettings settings,
        IAgentTransport transport,
        IAccountDeviceDirectory directory,
        JobStore jobs,
        ControllerAuditSink audit,
        IAgentEventSink events,
        Action<string>? log = null)
    {
        _settings = settings;
        _transport = transport;
        _directory = directory;
        _jobs = jobs;
        _audit = audit;
        _events = events;
        _log = log;
    }

    public JobStore Jobs => _jobs;

    public static string NewSessionId() => "ses_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private static string NowIso() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public async Task<(SessionSnapshot Session, bool Reused)> OpenSessionAsync(string deviceId, int? waitMs, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(deviceId) || deviceId.Length != 9 || !deviceId.All(char.IsDigit))
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "deviceId 必须为 9 位数字");
        }
        if (!string.IsNullOrEmpty(_settings.CurrentDeviceId) && string.Equals(deviceId, _settings.CurrentDeviceId, StringComparison.Ordinal))
        {
            throw new AgentApiException(403, "DEVICE_NOT_ALLOWED", "不能选择本机设备作为 Agent 操作目标");
        }
        if (!_settings.IsDeviceAllowed(deviceId))
        {
            throw new AgentApiException(403, "DEVICE_NOT_ALLOWED", "设备不在本地允许列表 allowedDeviceIds 中");
        }

        // 同账号校验：目标必须位于当前账号设备列表（Auth GET /api/device）
        IReadOnlyList<AccountDeviceEntry> devices;
        try
        {
            devices = await _directory.GetDevicesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new AgentApiException(502, "CONNECT_FAILED", $"无法获取账号设备列表: {ex.Message}");
        }
        if (!devices.Any(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)))
        {
            throw new AgentApiException(403, "CROSS_ACCOUNT_NOT_ALLOWED", "目标设备不在当前账号下（MVP 仅同账号，不开放跨账号 Agent 操作）");
        }

        AgentSession session;
        lock (_gate)
        {
            AgentSession? existing = _sessionOrder.LastOrDefault(s =>
                s.DeviceId == deviceId && s.State is not ("closed" or "failed") && !s.Closing);
            if (existing is not null)
            {
                existing.Reused = true;
                return (Snapshot(existing, reused: true), true);
            }
            int activeCount = _sessionOrder.Count(s => s.State is not ("closed" or "failed") && !s.Closing);
            if (activeCount >= Math.Max(1, _settings.MaxConcurrentSessions))
            {
                throw new AgentApiException(429, "RATE_LIMITED", "会话并发已达上限", retryAfterMs: 1000);
            }
            session = new AgentSession
            {
                SessionId = NewSessionId(),
                DeviceId = deviceId,
                State = "connecting",
                CreatedAt = NowIso(),
                LastActivityAt = NowIso(),
            };
            _sessions[session.SessionId] = session;
            _sessionOrder.Add(session);
        }
        PublishSessionState(session, "connecting");
        session.ConnectTask = Task.Run(() => ConnectSessionAsync(session));

        int effectiveWait = waitMs ?? _settings.DefaultWaitMs;
        if (effectiveWait > 0)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(effectiveWait);
            try
            {
                await Task.WhenAny(session.ConnectTask, Task.Delay(Timeout.Infinite, waitCts.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
        lock (session.Gate)
        {
            if (session.State == "failed" && session.ConnectFailure is not null)
            {
                AgentApiException failure = session.ConnectFailure;
                session.ConnectFailure = null;
                throw failure;
            }
        }
        return (Snapshot(session, reused: false), false);
    }

    private async Task ConnectSessionAsync(AgentSession session)
    {
        try
        {
            UpdateSessionState(session, "negotiating");
            AgentTransportSession transportSession = await _transport.ConnectAsync(session.DeviceId, session.Cts.Token).ConfigureAwait(false);
            try
            {
                UpdateSessionState(session, "handshaking");
                AgentHello hello = transportSession.Hello;
                if (!hello.Policy.AgentEnabled)
                {
                    throw new AgentTransportException("AGENT_DISABLED", "被控端未开启 Agent 操作");
                }
                if (!hello.Capabilities.Exec)
                {
                    throw new AgentTransportException("CONNECT_FAILED", "被控端不支持 exec");
                }
                // DEF-16：先构造 ExecClient 并赋值，再置 connected，避免并发提交看到 connected 但 ExecClient 为空
                var client = new AgentExecClient(
                    transportSession.Channel,
                    message => OnHostMessage(session, message),
                    error => OnChannelClosed(session, error));
                bool aborted;
                SessionPolicySnapshot policySnapshot = new() { AgentEnabled = hello.Policy.AgentEnabled, PolicyVersion = hello.PolicyVersion };
                lock (session.Gate)
                {
                    aborted = session.Closing || session.Cts.IsCancellationRequested || session.State is "closing" or "closed";
                    if (!aborted)
                    {
                        session.Transport = transportSession;
                        session.ExecClient = client;
                        session.Capabilities = hello.Capabilities;
                        session.Policy = policySnapshot;
                        session.AdminMode = "disabled";
                        session.State = "connected";
                        session.LastActivityAt = NowIso();
                        session.ErrorCode = null;
                        session.ErrorMessage = null;
                        session.Reused = false;
                    }
                }
                if (aborted)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    await transportSession.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                lock (_gate)
                {
                    _policyCache[session.DeviceId] = (hello.Capabilities, policySnapshot);
                    PrunePolicyCacheLocked();
                }
                _audit.Write("session_open", session.SessionId, null, session.DeviceId, detail: new Dictionary<string, object?>
                {
                    ["hostId"] = hello.HostId,
                    ["policyVersion"] = hello.PolicyVersion,
                    ["hostElevated"] = hello.Capabilities.Elevated,
                    ["restrictedToken"] = hello.Capabilities.RestrictedToken,
                });
                PublishSessionState(session, "connected");
                PublishSessionPolicy(session);
                DispatchNext(session);
            }
            catch
            {
                await transportSession.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (AgentApiException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AgentApiException mapped = MapConnectException(ex);
            bool closedAlready;
            lock (session.Gate)
            {
                closedAlready = session.Closing || session.State is "closing" or "closed";
                if (!closedAlready)
                {
                    session.State = "failed";
                    session.ConnectFailure = mapped;
                    session.ErrorCode = mapped.Code;
                    session.ErrorMessage = mapped.Message;
                }
            }
            if (closedAlready)
            {
                return;
            }
            _audit.Write("error", session.SessionId, null, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["phase"] = "connect",
                ["code"] = mapped.Code,
                ["message"] = mapped.Message,
            });
            PublishSessionState(session, "failed");
        }
    }

    private void PrunePolicyCacheLocked()
    {
        if (_policyCache.Count <= 256)
        {
            return;
        }
        // 移除当前无活跃会话的设备缓存（简单有界）
        var activeDevices = new HashSet<string>(_sessionOrder.Where(s => s.State is not ("closed" or "failed")).Select(s => s.DeviceId), StringComparer.Ordinal);
        foreach (string key in _policyCache.Keys.Where(k => !activeDevices.Contains(k)).Take(_policyCache.Count - 200).ToList())
        {
            _policyCache.Remove(key);
        }
    }

    private static AgentApiException MapConnectException(Exception ex)
    {
        if (ex is AgentTransportException ate)
        {
            int status = ate.Code switch
            {
                "AGENT_DISABLED" or "CROSS_ACCOUNT_NOT_ALLOWED" or "DEVICE_NOT_ALLOWED" => 403,
                _ => 502,
            };
            return new AgentApiException(status, ate.Code, ate.Message);
        }
        if (ex is PeerE2eUnavailableException pe2e)
        {
            return new AgentApiException(502, "PEER_E2E_UNAVAILABLE", pe2e.Message);
        }
        if (ex is PeerAuthenticationException pae)
        {
            return new AgentApiException(502, "PEER_AUTH_FAILED", pae.Message);
        }
        return new AgentApiException(502, "CONNECT_FAILED", $"连接失败: {ex.Message}");
    }

    private void UpdateSessionState(AgentSession session, string state)
    {
        lock (session.Gate)
        {
            if (session.State is "closing" or "closed")
            {
                return;
            }
            session.State = state;
            session.LastActivityAt = NowIso();
        }
        PublishSessionState(session, state);
    }

    public IReadOnlyList<SessionSnapshot> ListSessions()
    {
        lock (_gate)
        {
            return _sessionOrder.Select(s => Snapshot(s, s.Reused)).ToList();
        }
    }

    public SessionSnapshot GetSession(string sessionId)
    {
        AgentSession session = RequireSession(sessionId);
        return Snapshot(session, session.Reused);
    }

    public SessionSnapshot? FindSessionForJob(string jobId)
    {
        JobRecord? job = _jobs.Find(jobId);
        if (job is null)
        {
            return null;
        }
        lock (_gate)
        {
            if (_sessions.TryGetValue(job.SessionId, out AgentSession? s))
            {
                return Snapshot(s, s.Reused);
            }
        }
        return null;
    }

    private AgentSession RequireSession(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out AgentSession? session))
            {
                throw new AgentApiException(404, "NOT_FOUND", "会话不存在");
            }
            return session;
        }
    }

    private static SessionSnapshot Snapshot(AgentSession session, bool reused)
    {
        lock (session.Gate)
        {
            return new SessionSnapshot
            {
                SessionId = session.SessionId,
                DeviceId = session.DeviceId,
                State = session.State,
                Reused = reused,
                CreatedAt = session.CreatedAt,
                LastActivityAt = session.LastActivityAt,
                Capabilities = session.Capabilities,
                Policy = session.Policy,
                AdminMode = session.AdminMode,
                Error = session.ErrorCode is null ? null : new SessionErrorInfo { Code = session.ErrorCode, Message = session.ErrorMessage ?? string.Empty },
            };
        }
    }

    public async Task<SessionSnapshot> CloseSessionAsync(string sessionId)
    {
        AgentSession session = RequireSession(sessionId);
        AgentTransportSession? transport;
        AgentExecClient? client;
        List<JobRecord> toCancel = new();
        lock (session.Gate)
        {
            if (session.State is "closing" or "closed")
            {
                return Snapshot(session, session.Reused);
            }
            session.Closing = true;
            session.State = "closing";
            transport = session.Transport;
            client = session.ExecClient;
            if (session.CurrentJob is not null)
            {
                toCancel.Add(session.CurrentJob);
            }
            while (session.Queue.Count > 0)
            {
                toCancel.Add(session.Queue.Dequeue());
            }
        }
        PublishSessionState(session, "closing");
        if (client is not null)
        {
            foreach (JobRecord job in toCancel)
            {
                if (job.State is "waiting_confirm" or "running" or "queued")
                {
                    try
                    {
                        await client.SendCancelAsync(job.JobId, "session_closed", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
        }
        if (client is not null)
        {
            // 短暂等待 Host 处理取消并终止进程树
            await Task.Delay(120).ConfigureAwait(false);
            await client.DisposeAsync().ConfigureAwait(false);
        }
        else if (transport is not null)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }
        try
        {
            session.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        foreach (JobRecord job in toCancel)
        {
            bool changed = false;
            string? previous = null;
            _jobs.Update(job.JobId, r =>
            {
                if (!Channel4JobStates.IsTerminal(r.State))
                {
                    previous = r.State;
                    r.State = Channel4JobStates.Cancelled;
                    r.FinishedAt = NowIso();
                    r.DurationMs = 0;
                    changed = true;
                }
            });
            if (changed)
            {
                PublishJobFinished(job.JobId, session, Channel4JobStates.Cancelled, null, null, job.StartedAt, job.CreatedAt, 0, job.OutputBytes, job.Truncated, job.HostAuditId, previous);
                _audit.Write("exec_cancelled", session.SessionId, job.JobId, session.DeviceId, job.HostAuditId,
                    new Dictionary<string, object?> { ["reason"] = "session_closed" });
            }
        }
        lock (session.Gate)
        {
            session.Transport = null;
            session.ExecClient = null;
            session.CurrentJob = null;
            session.State = "closed";
            session.LastActivityAt = NowIso();
        }
        _audit.Write("session_close", session.SessionId, null, session.DeviceId, detail: new Dictionary<string, object?> { ["reason"] = "client_closed" });
        PublishSessionState(session, "closed");
        lock (_gate)
        {
            // DEF-19：已关闭会话保留最近 64 个，避免 _sessionOrder 无限增长
            var closed = _sessionOrder.Where(s => s.State == "closed" && !ReferenceEquals(s, session)).ToList();
            if (closed.Count > 64)
            {
                foreach (AgentSession old in closed.Take(closed.Count - 64))
                {
                    _sessionOrder.Remove(old);
                    _sessions.Remove(old.SessionId);
                }
            }
        }
        return Snapshot(session, session.Reused);
    }

    public async Task<JobSnapshot> SubmitExecAsync(string sessionId, JobSubmission submission, CancellationToken ct)
    {
        AgentSession session = RequireSession(sessionId);
        if (!_settings.IsDeviceAllowed(session.DeviceId))
        {
            throw new AgentApiException(403, "DEVICE_NOT_ALLOWED", "设备已不在本地允许列表 allowedDeviceIds 中");
        }
        AgentExecClient? client;
        JobRecord job;
        lock (session.Gate)
        {
            if (session.State != "connected" || session.Closing)
            {
                throw new AgentApiException(409, "SESSION_NOT_CONNECTED", "会话未就绪或已关闭");
            }
            if (!string.IsNullOrEmpty(submission.IdempotencyKey) &&
                _jobs.TryGetBySessionIdempotency(sessionId, submission.IdempotencyKey, out JobRecord? existing) &&
                existing is not null)
            {
                return JobStore.ToSnapshot(existing);
            }
            int pending = session.Queue.Count + (session.CurrentJob is null ? 0 : 1);
            if (pending >= 32)
            {
                throw new AgentApiException(429, "RATE_LIMITED", "该会话作业队列已满", retryAfterMs: 1000);
            }
            job = _jobs.Create(sessionId, session.DeviceId, submission);
            session.Queue.Enqueue(job);
            client = session.ExecClient;
        }
        string fullCommand = CommandTextBuilder.Build(submission.Shell, submission.Command, submission.Args);
        _audit.Write("exec_requested", sessionId, job.JobId, session.DeviceId, detail: new Dictionary<string, object?>
        {
            ["shell"] = submission.Shell,
            ["command"] = SensitiveDataRedactor.Redact(fullCommand),
            ["commandSha256"] = SensitiveDataRedactor.Sha256Hex(fullCommand),
            ["args"] = submission.Args,
            ["argsCount"] = submission.Args?.Length ?? 0,
            ["cwd"] = submission.Cwd,
            ["timeoutMs"] = submission.TimeoutMs,
            ["reason"] = submission.Reason,
            ["idempotencyKey"] = submission.IdempotencyKey,
            ["harnessFingerprint"] = submission.HarnessFingerprint,
            ["harnessGrantId"] = submission.HarnessGrantId,
        });
        DispatchNext(session);
        return JobStore.ToSnapshot(job);
    }

    private void DispatchNext(AgentSession session)
    {
        JobRecord? toSend = null;
        AgentExecClient? client = null;
        lock (session.Gate)
        {
            if (session.State != "connected" || session.Closing || session.CurrentJob is not null || session.Queue.Count == 0)
            {
                return;
            }
            client = session.ExecClient;
            if (client is null)
            {
                // DEF-16：ExecClient 未就绪时不从队列取出作业，等待连接就绪后再次派发
                return;
            }
            toSend = session.Queue.Dequeue();
            session.CurrentJob = toSend;
        }
        if (toSend is null || client is null)
        {
            return;
        }
        _ = Task.Run(() => SendExecRequestAsync(session, toSend, client));
    }

    private async Task SendExecRequestAsync(AgentSession session, JobRecord job, AgentExecClient client)
    {
        try
        {
            var request = new ExecRequest
            {
                JobId = job.JobId,
                SessionId = session.SessionId,
                IdempotencyKey = job.IdempotencyKey,
                Shell = job.Shell,
                Command = job.Command,
                Args = job.Args,
                Cwd = job.Cwd,
                TimeoutMs = job.TimeoutMs,
                MaxOutputBytes = job.MaxOutputBytes,
                Reason = job.Reason,
                Requester = new ExecRequester { AgentId = "p2prm-agent-api", AgentName = "Harness", RunId = null },
            };
            await client.SendExecRequestAsync(request, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[agent-session] 发送 exec_request 失败: {ex.Message}");
            FailCurrentJob(session, job.JobId, "CONNECTION_LOST", $"发送命令失败: {ex.Message}");
        }
    }

    private void OnHostMessage(AgentSession session, Channel4Message message)
    {
        lock (session.Gate)
        {
            session.LastActivityAt = NowIso();
        }
        try
        {
            switch (message)
            {
                case ExecWaitingConfirm waiting:
                    HandleWaitingConfirm(session, waiting);
                    break;
                case ExecAccepted accepted:
                    HandleAccepted(session, accepted);
                    break;
                case ExecOutput output:
                    HandleOutput(session, output);
                    break;
                case ExecExit exit:
                    HandleExit(session, exit);
                    break;
                case ExecDenied denied:
                    HandleDenied(session, denied);
                    break;
                case JobStatus status:
                    HandleJobStatus(session, status);
                    break;
                case AdminModeResult admin:
                    HandleAdminModeResult(session, admin);
                    break;
                case AgentError error:
                    HandleAgentError(session, error);
                    break;
                case AgentHello hello:
                    lock (session.Gate)
                    {
                        session.Capabilities = hello.Capabilities;
                        session.Policy = new SessionPolicySnapshot { AgentEnabled = hello.Policy.AgentEnabled, PolicyVersion = hello.PolicyVersion };
                    }
                    PublishSessionPolicy(session);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[agent-session] 处理 Host 消息 {message.Type} 异常: {ex.Message}");
        }
    }

    private void HandleWaitingConfirm(AgentSession session, ExecWaitingConfirm waiting)
    {
        bool updated = _jobs.Update(waiting.JobId, job =>
        {
            job.State = Channel4JobStates.WaitingConfirm;
            job.Confirm = new JobConfirmInfo { ConfirmId = waiting.ConfirmId, Result = null, DecidedAt = null };
        });
        if (!updated)
        {
            return;
        }
        _audit.Write("job_state", session.SessionId, waiting.JobId, session.DeviceId,
            detail: new Dictionary<string, object?> { ["state"] = Channel4JobStates.WaitingConfirm, ["confirmId"] = waiting.ConfirmId, ["riskLevel"] = waiting.RiskLevel });
        _events.Publish("job.waiting_confirm", session.SessionId, waiting.JobId, new Dictionary<string, object?>
        {
            ["confirmId"] = waiting.ConfirmId,
            ["riskLevel"] = waiting.RiskLevel,
            ["summary"] = waiting.Summary,
            ["expiresAt"] = waiting.ExpiresAt,
        });
        _events.Publish("job.state", session.SessionId, waiting.JobId, new Dictionary<string, object?>
        {
            ["state"] = Channel4JobStates.WaitingConfirm,
        });
    }

    private void HandleAccepted(AgentSession session, ExecAccepted accepted)
    {
        string now = NowIso();
        bool updated = _jobs.Update(accepted.JobId, job =>
        {
            job.State = accepted.State is Channel4JobStates.Queued or Channel4JobStates.Running ? accepted.State : Channel4JobStates.Running;
            if (!string.IsNullOrEmpty(accepted.StartedAt))
            {
                job.StartedAt = accepted.StartedAt;
            }
            if (job.Confirm is not null && job.Confirm.Result is null)
            {
                job.Confirm.Result = "allowed";
                job.Confirm.DecidedAt = now;
            }
        });
        if (!updated)
        {
            _audit.Write("error", session.SessionId, accepted.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = "UNKNOWN_JOB_MESSAGE",
                ["message"] = "收到未知作业的 exec_accepted，已忽略",
            });
            return;
        }
        string? confirmId = _jobs.Find(accepted.JobId)?.Confirm?.ConfirmId;
        _audit.Write("confirm_result", session.SessionId, accepted.JobId, session.DeviceId,
            detail: new Dictionary<string, object?> { ["result"] = "allowed", ["confirmId"] = confirmId });
        _audit.Write("job_state", session.SessionId, accepted.JobId, session.DeviceId,
            detail: new Dictionary<string, object?> { ["state"] = accepted.State });
        var data = new Dictionary<string, object?> { ["state"] = accepted.State };
        if (!string.IsNullOrEmpty(accepted.StartedAt))
        {
            data["startedAt"] = accepted.StartedAt;
        }
        _events.Publish("job.state", session.SessionId, accepted.JobId, data);
    }

    private void HandleOutput(AgentSession session, ExecOutput output)
    {
        JobRecord? job = _jobs.Find(output.JobId);
        if (job is null)
        {
            return;
        }
        var (ok, chunk, truncated) = _jobs.AppendOutput(output.JobId, output, job.MaxOutputBytes);
        if (truncated)
        {
            _jobs.Update(output.JobId, j => j.Truncated = true);
        }
        if (!ok || chunk is null)
        {
            return;
        }
        _events.Publish("job.output", session.SessionId, output.JobId, new Dictionary<string, object?>
        {
            ["seq"] = chunk.Seq,
            ["stream"] = chunk.Stream,
            ["encoding"] = chunk.Encoding,
            ["offset"] = chunk.Offset,
            ["data"] = chunk.Data,
        });
    }

    private void HandleExit(AgentSession session, ExecExit exit)
    {
        if (_jobs.Find(exit.JobId) is null)
        {
            _audit.Write("error", session.SessionId, exit.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = "UNKNOWN_JOB_MESSAGE",
                ["message"] = "收到未知作业的 exec_exit，已忽略",
            });
            return;
        }
        string state = exit.State;
        _jobs.Update(exit.JobId, job =>
        {
            job.State = state;
            job.ExitCode = exit.ExitCode;
            job.Signal = exit.Signal;
            if (!string.IsNullOrEmpty(exit.StartedAt))
            {
                job.StartedAt = exit.StartedAt;
            }
            job.FinishedAt = exit.FinishedAt;
            job.DurationMs = exit.DurationMs;
            job.OutputBytes = Math.Max(job.OutputBytes, exit.OutputBytes);
            job.Truncated = job.Truncated || exit.Truncated;
            job.HostAuditId = exit.HostAuditId;
            if (state == Channel4JobStates.Failed && job.Error is null)
            {
                job.Error = new JobErrorInfo { Code = "EXEC_FAILED", Message = "命令执行失败" };
            }
        });
        JobSnapshot? snapshot = _jobs.TrySnapshot(exit.JobId, out JobSnapshot? s) ? s : null;
        if (snapshot is null)
        {
            return;
        }
        _events.Publish("job.state", session.SessionId, exit.JobId, new Dictionary<string, object?>
        {
            ["state"] = state,
        });
        _events.Publish("job.finished", session.SessionId, exit.JobId, new Dictionary<string, object?>
        {
            ["state"] = state,
            ["exitCode"] = exit.ExitCode,
            ["signal"] = exit.Signal,
            ["startedAt"] = exit.StartedAt,
            ["finishedAt"] = exit.FinishedAt,
            ["durationMs"] = exit.DurationMs,
            ["outputBytes"] = snapshot.OutputBytes,
            ["truncated"] = snapshot.Truncated,
            ["hostAuditId"] = exit.HostAuditId,
            ["policyDecision"] = exit.PolicyDecision,
        });
        string auditEvent = state == Channel4JobStates.Cancelled ? "exec_cancelled" : "exec_finished";
        _audit.Write(auditEvent, session.SessionId, exit.JobId, session.DeviceId, exit.HostAuditId, new Dictionary<string, object?>
        {
            ["state"] = state,
            ["exitCode"] = exit.ExitCode,
            ["durationMs"] = exit.DurationMs,
            ["outputBytes"] = snapshot.OutputBytes,
            ["truncated"] = snapshot.Truncated,
        });
        CompleteCurrentJob(session, exit.JobId);
    }

    private void HandleDenied(AgentSession session, ExecDenied denied)
    {
        if (_jobs.Find(denied.JobId) is null)
        {
            _audit.Write("error", session.SessionId, denied.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = "UNKNOWN_JOB_MESSAGE",
                ["message"] = "收到未知作业的 exec_denied，已忽略",
            });
            return;
        }
        string? confirmResult = denied.Code switch
        {
            Channel4ErrorCodes.UserRejected => "rejected",
            Channel4ErrorCodes.ConfirmTimeout => "timeout",
            _ => null,
        };
        _jobs.Update(denied.JobId, job =>
        {
            job.State = Channel4JobStates.Denied;
            job.Error = new JobErrorInfo { Code = denied.Code, Message = denied.Message };
            job.HostAuditId = denied.HostAuditId;
            job.FinishedAt = NowIso();
            if (job.Confirm is not null && job.Confirm.Result is null && confirmResult is not null)
            {
                job.Confirm.Result = confirmResult;
                job.Confirm.DecidedAt = NowIso();
            }
        });
        if (confirmResult is not null)
        {
            string? confirmIdDenied = _jobs.Find(denied.JobId)?.Confirm?.ConfirmId;
            _audit.Write("confirm_result", session.SessionId, denied.JobId, session.DeviceId, denied.HostAuditId,
                new Dictionary<string, object?> { ["result"] = confirmResult, ["confirmId"] = confirmIdDenied });
        }
        _audit.Write("exec_denied", session.SessionId, denied.JobId, session.DeviceId, denied.HostAuditId,
            new Dictionary<string, object?> { ["code"] = denied.Code, ["message"] = denied.Message });
        _events.Publish("job.denied", session.SessionId, denied.JobId, new Dictionary<string, object?>
        {
            ["code"] = denied.Code,
            ["message"] = denied.Message,
            ["hostAuditId"] = denied.HostAuditId,
        });
        _events.Publish("job.state", session.SessionId, denied.JobId, new Dictionary<string, object?>
        {
            ["state"] = Channel4JobStates.Denied,
        });
        CompleteCurrentJob(session, denied.JobId);
    }

    private void HandleJobStatus(AgentSession session, JobStatus status)
    {
        if (string.IsNullOrEmpty(status.JobId))
        {
            return;
        }
        if (_jobs.Find(status.JobId) is null)
        {
            _audit.Write("error", session.SessionId, status.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = "UNKNOWN_JOB_MESSAGE",
                ["message"] = "收到未知作业的 job_status，已忽略",
            });
            return;
        }
        string state = status.State;
        _jobs.Update(status.JobId, job =>
        {
            if (!string.IsNullOrEmpty(status.StartedAt))
            {
                job.StartedAt = status.StartedAt;
            }
            if (status.ExitCode is not null)
            {
                job.ExitCode = status.ExitCode;
            }
            if (!string.IsNullOrEmpty(status.HostAuditId))
            {
                job.HostAuditId = status.HostAuditId;
            }
            job.State = state;
            if (state == Channel4JobStates.Unknown)
            {
                job.Error = new JobErrorInfo { Code = "JOB_STATUS_UNKNOWN", Message = "结果未知，人工核查" };
            }
            if (Channel4JobStates.IsTerminal(state))
            {
                job.FinishedAt ??= NowIso();
            }
        });
        if (state == Channel4JobStates.Unknown)
        {
            _audit.Write("error", session.SessionId, status.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = "JOB_STATUS_UNKNOWN",
                ["message"] = "结果未知，人工核查",
            });
        }
        var data = new Dictionary<string, object?> { ["state"] = state };
        if (status.ExitCode is not null)
        {
            data["exitCode"] = status.ExitCode;
        }
        if (!string.IsNullOrEmpty(status.StartedAt))
        {
            data["startedAt"] = status.StartedAt;
        }
        if (!string.IsNullOrEmpty(status.HostAuditId))
        {
            data["hostAuditId"] = status.HostAuditId;
        }
        if (state == Channel4JobStates.Unknown)
        {
            data["error"] = new Dictionary<string, object?> { ["code"] = "JOB_STATUS_UNKNOWN", ["message"] = "结果未知，人工核查" };
        }
        _events.Publish("job.state", session.SessionId, status.JobId, data);
        if (Channel4JobStates.IsTerminal(state) || state == Channel4JobStates.Unknown)
        {
            JobSnapshot? snapshot = _jobs.TrySnapshot(status.JobId, out JobSnapshot? s) ? s : null;
            if (snapshot is not null)
            {
                if (state != Channel4JobStates.Unknown)
                {
                    _events.Publish("job.finished", session.SessionId, status.JobId, new Dictionary<string, object?>
                    {
                        ["state"] = state,
                        ["exitCode"] = snapshot.ExitCode,
                        ["signal"] = snapshot.Signal,
                        ["startedAt"] = snapshot.StartedAt,
                        ["finishedAt"] = snapshot.FinishedAt,
                        ["durationMs"] = snapshot.DurationMs ?? 0,
                        ["outputBytes"] = snapshot.OutputBytes,
                        ["truncated"] = snapshot.Truncated,
                        ["hostAuditId"] = snapshot.HostAuditId,
                        ["policyDecision"] = "reconciled",
                    });
                }
                _audit.Write("reconnect", session.SessionId, status.JobId, session.DeviceId, snapshot.HostAuditId,
                    new Dictionary<string, object?> { ["reconcileState"] = state });
            }
            CompleteCurrentJob(session, status.JobId);
        }
    }

    private void HandleAdminModeResult(AgentSession session, AdminModeResult result)
    {
        lock (session.Gate)
        {
            session.AdminMode = result.State;
        }
        _audit.Write("api_request", session.SessionId, null, session.DeviceId, detail: new Dictionary<string, object?>
        {
            ["action"] = "admin_mode_result",
            ["state"] = result.State,
        });
        PublishSessionPolicy(session);
    }

    private void HandleAgentError(AgentSession session, AgentError error)
    {
        if (!string.IsNullOrEmpty(error.JobId) && _jobs.Find(error.JobId) is { } job && !Channel4JobStates.IsTerminal(job.State))
        {
            _jobs.Update(error.JobId, j =>
            {
                j.State = Channel4JobStates.Failed;
                j.Error = new JobErrorInfo { Code = error.Code, Message = error.Message };
                j.FinishedAt = NowIso();
            });
            _audit.Write("error", session.SessionId, error.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = error.Code,
                ["message"] = error.Message,
            });
            _events.Publish("job.state", session.SessionId, error.JobId, new Dictionary<string, object?>
            {
                ["state"] = Channel4JobStates.Failed,
                ["error"] = new Dictionary<string, object?> { ["code"] = error.Code, ["message"] = error.Message },
            });
            CompleteCurrentJob(session, error.JobId);
            return;
        }
        _audit.Write("error", session.SessionId, error.JobId, session.DeviceId, detail: new Dictionary<string, object?>
        {
            ["code"] = error.Code,
            ["message"] = error.Message,
        });
    }

    private void CompleteCurrentJob(AgentSession session, string jobId)
    {
        lock (session.Gate)
        {
            if (session.CurrentJob?.JobId == jobId)
            {
                session.CurrentJob = null;
            }
            if (session.StatusQueryJobId == jobId)
            {
                session.StatusQueryJobId = null;
            }
        }
        DispatchNext(session);
    }

    private void FailCurrentJob(AgentSession session, string jobId, string code, string message)
    {
        _jobs.Update(jobId, job =>
        {
            if (!Channel4JobStates.IsTerminal(job.State))
            {
                job.State = Channel4JobStates.Failed;
                job.Error = new JobErrorInfo { Code = code, Message = message };
                job.FinishedAt = NowIso();
            }
        });
        if (_jobs.TrySnapshot(jobId, out JobSnapshot? snapshot) && snapshot is not null)
        {
            _audit.Write("error", session.SessionId, jobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = code,
                ["message"] = message,
            });
            _events.Publish("job.state", session.SessionId, jobId, new Dictionary<string, object?>
            {
                ["state"] = Channel4JobStates.Failed,
                ["error"] = new Dictionary<string, object?> { ["code"] = code, ["message"] = message },
            });
            _events.Publish("job.finished", session.SessionId, jobId, new Dictionary<string, object?>
            {
                ["state"] = Channel4JobStates.Failed,
                ["exitCode"] = snapshot.ExitCode,
                ["signal"] = snapshot.Signal,
                ["startedAt"] = snapshot.StartedAt,
                ["finishedAt"] = snapshot.FinishedAt,
                ["durationMs"] = snapshot.DurationMs ?? 0,
                ["outputBytes"] = snapshot.OutputBytes,
                ["truncated"] = snapshot.Truncated,
                ["hostAuditId"] = snapshot.HostAuditId,
                ["policyDecision"] = "failed",
            });
        }
        CompleteCurrentJob(session, jobId);
    }

    private void OnChannelClosed(AgentSession session, Exception? error)
    {
        bool shouldReconnect;
        AgentTransportSession? oldTransport;
        AgentExecClient? oldClient;
        lock (session.Gate)
        {
            if (session.Closing || session.Reconnecting || session.State is "closing" or "closed" or "failed")
            {
                return;
            }
            session.Reconnecting = true;
            oldTransport = session.Transport;
            oldClient = session.ExecClient;
            session.Transport = null;
            session.ExecClient = null;
            session.State = "connecting";
            session.ErrorCode = "CONNECTION_LOST";
            session.ErrorMessage = error?.Message ?? "连接已断开";
            session.LastActivityAt = NowIso();
            shouldReconnect = true;
        }
        if (!shouldReconnect)
        {
            return;
        }
        _audit.Write("reconnect", session.SessionId, null, session.DeviceId, detail: new Dictionary<string, object?>
        {
            ["phase"] = "disconnected",
            ["reason"] = error?.Message,
        });
        PublishSessionState(session, "connecting");
        Task reconnect = Task.Run(() => ReconnectLoopAsync(session, oldClient, oldTransport));
        lock (session.Gate)
        {
            session.ReconnectTask = reconnect;
        }
    }

    private async Task ReconnectLoopAsync(AgentSession session, AgentExecClient? oldClient, AgentTransportSession? oldTransport)
    {
        try
        {
            if (oldClient is not null)
            {
                try
                {
                    await oldClient.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (oldTransport is not null)
            {
                try
                {
                    await oldTransport.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            int maxAttempts = Math.Max(1, _settings.ReconnectMaxAttempts);
            Exception? lastError = null;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (session.Cts.IsCancellationRequested || session.Closing)
                {
                    return;
                }
                int delay = _settings.ReconnectBackoffMs.Length > 0
                    ? _settings.ReconnectBackoffMs[Math.Min(attempt, _settings.ReconnectBackoffMs.Length - 1)]
                    : 1000 * (1 << Math.Min(attempt, 3));
                try
                {
                    await Task.Delay(delay, session.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                session.ReconnectAttempts = attempt + 1;
                try
                {
                    AgentTransportSession transportSession = await _transport.ConnectAsync(session.DeviceId, session.Cts.Token).ConfigureAwait(false);
                    AgentHello hello = transportSession.Hello;
                    if (!hello.Policy.AgentEnabled)
                    {
                        await transportSession.DisposeAsync().ConfigureAwait(false);
                        throw new AgentTransportException("AGENT_DISABLED", "被控端未开启 Agent 操作");
                    }
                    var client = new AgentExecClient(
                        transportSession.Channel,
                        message => OnHostMessage(session, message),
                        err => OnChannelClosed(session, err));
                    JobRecord? current = null;
                    bool abort;
                    lock (session.Gate)
                    {
                        abort = session.Closing || session.Cts.IsCancellationRequested || session.State is "closing" or "closed";
                        if (!abort)
                        {
                            session.Transport = transportSession;
                            session.ExecClient = client;
                            session.Capabilities = hello.Capabilities;
                            session.Policy = new SessionPolicySnapshot { AgentEnabled = hello.Policy.AgentEnabled, PolicyVersion = hello.PolicyVersion };
                            session.State = "connected";
                            session.AdminMode = "disabled"; // DEF-23：重连为新 Host 会话，管理员模式需重新本机确认
                            session.ErrorCode = null;
                            session.ErrorMessage = null;
                            session.LastActivityAt = NowIso();
                            current = session.CurrentJob;
                            session.StatusQueryJobId = current?.JobId;
                        }
                    }
                    if (abort)
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        await transportSession.DisposeAsync().ConfigureAwait(false);
                        return;
                    }
                    _audit.Write("reconnect", session.SessionId, current?.JobId, session.DeviceId, detail: new Dictionary<string, object?>
                    {
                        ["phase"] = "connected",
                        ["attempt"] = attempt + 1,
                    });
                    PublishSessionState(session, "connected");
                    PublishSessionPolicy(session);
                    if (current is not null && !Channel4JobStates.IsTerminal(current.State))
                    {
                        // 重连对账：终态补回执；running 仅允许取消；unknown 标记结果未知，不自动重跑
                        await client.SendJobStatusQueryAsync(current.JobId, current.IdempotencyKey, session.SessionId, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        DispatchNext(session);
                    }
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _log?.Invoke($"[agent-session] 重连失败 attempt={attempt + 1}: {ex.Message}");
                }
            }
            // 重连耗尽
            JobRecord? currentJob;
            List<JobRecord> queued;
            lock (session.Gate)
            {
                if (session.Closing || session.State is "closed" or "closing")
                {
                    return;
                }
                session.State = "failed";
                session.ErrorCode = "CONNECT_FAILED";
                session.ErrorMessage = $"重连失败: {lastError?.Message ?? "未知错误"}";
                currentJob = session.CurrentJob;
                session.CurrentJob = null;
                queued = session.Queue.ToList();
                session.Queue.Clear();
            }
            _audit.Write("error", session.SessionId, currentJob?.JobId, session.DeviceId, detail: new Dictionary<string, object?>
            {
                ["code"] = "CONNECT_FAILED",
                ["message"] = "重连失败",
            });
            PublishSessionState(session, "failed");
            if (currentJob is not null && !Channel4JobStates.IsTerminal(currentJob.State))
            {
                _jobs.Update(currentJob.JobId, j =>
                {
                    j.State = Channel4JobStates.Failed;
                    j.Error = new JobErrorInfo { Code = "JOB_STATUS_UNKNOWN", Message = "连接中断且重连失败，结果未知，人工核查" };
                    j.FinishedAt = NowIso();
                });
                _events.Publish("job.state", session.SessionId, currentJob.JobId, new Dictionary<string, object?>
                {
                    ["state"] = Channel4JobStates.Failed,
                    ["error"] = new Dictionary<string, object?> { ["code"] = "JOB_STATUS_UNKNOWN", ["message"] = "连接中断且重连失败，结果未知，人工核查" },
                });
            }
            foreach (JobRecord job in queued)
            {
                FailJobWithoutDispatch(session, job.JobId, "CONNECTION_LOST", "会话连接中断，排队命令未执行");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[agent-session] 重连循环异常: {ex.Message}");
        }
        finally
        {
            lock (session.Gate)
            {
                session.Reconnecting = false;
            }
        }
    }

    private void FailJobWithoutDispatch(AgentSession session, string jobId, string code, string message)
    {
        _jobs.Update(jobId, j =>
        {
            j.State = Channel4JobStates.Failed;
            j.Error = new JobErrorInfo { Code = code, Message = message };
            j.FinishedAt = NowIso();
        });
        _events.Publish("job.state", session.SessionId, jobId, new Dictionary<string, object?>
        {
            ["state"] = Channel4JobStates.Failed,
            ["error"] = new Dictionary<string, object?> { ["code"] = code, ["message"] = message },
        });
    }

    public JobSnapshot GetJob(string jobId)
    {
        if (!_jobs.TrySnapshot(jobId, out JobSnapshot? snapshot) || snapshot is null)
        {
            throw new AgentApiException(404, "NOT_FOUND", "作业不存在");
        }
        return snapshot;
    }

    public async Task<(bool Ok, string State)> CancelJobAsync(string jobId, string? reason)
    {
        if (_jobs.Find(jobId) is null)
        {
            throw new AgentApiException(404, "NOT_FOUND", "作业不存在");
        }
        AgentSession? session;
        JobRecord? job = _jobs.Find(jobId);
        if (job is null)
        {
            throw new AgentApiException(404, "NOT_FOUND", "作业不存在");
        }
        lock (_gate)
        {
            _sessions.TryGetValue(job.SessionId, out session);
        }
        string state = job.State;
        if (Channel4JobStates.IsTerminal(state))
        {
            return (true, state);
        }
        if (session is null)
        {
            _jobs.Update(jobId, j =>
            {
                j.State = Channel4JobStates.Cancelled;
                j.FinishedAt = NowIso();
            });
            return (true, "cancelling");
        }
        bool isQueuedLocal = false;
        AgentExecClient? client = null;
        lock (session.Gate)
        {
            if (!ReferenceEquals(session.CurrentJob, job) && session.Queue.Count > 0)
            {
                // 本地排队（尚未发给 Host）：直接从队列移除并本地取消
                if (session.Queue.Contains(job, ReferenceEqualityComparer.Instance))
                {
                    var newQueue = new Queue<JobRecord>(session.Queue.Where(j => !ReferenceEquals(j, job)));
                    session.Queue.Clear();
                    foreach (var j in newQueue)
                    {
                        session.Queue.Enqueue(j);
                    }
                    isQueuedLocal = true;
                }
            }
            client = session.ExecClient;
        }
        if (isQueuedLocal)
        {
            _jobs.Update(jobId, j =>
            {
                j.State = Channel4JobStates.Cancelled;
                j.CancelRequested = true;
                j.FinishedAt = NowIso();
                j.DurationMs = 0;
            });
            if (_jobs.TrySnapshot(jobId, out JobSnapshot? snap) && snap is not null)
            {
                _events.Publish("job.state", session.SessionId, jobId, new Dictionary<string, object?> { ["state"] = Channel4JobStates.Cancelled });
                _events.Publish("job.finished", session.SessionId, jobId, new Dictionary<string, object?>
                {
                    ["state"] = Channel4JobStates.Cancelled,
                    ["exitCode"] = snap.ExitCode,
                    ["startedAt"] = snap.StartedAt,
                    ["finishedAt"] = snap.FinishedAt,
                    ["durationMs"] = 0,
                    ["outputBytes"] = snap.OutputBytes,
                    ["truncated"] = snap.Truncated,
                    ["hostAuditId"] = snap.HostAuditId,
                    ["policyDecision"] = "cancelled_locally",
                });
                _audit.Write("exec_cancelled", session.SessionId, jobId, session.DeviceId, detail: new Dictionary<string, object?>
                {
                    ["reason"] = reason ?? "cancelled_while_queued",
                });
            }
            return (true, "cancelling");
        }
        _jobs.Update(jobId, j => j.CancelRequested = true);
        if (client is not null)
        {
            try
            {
                await client.SendCancelAsync(jobId, reason, CancellationToken.None).ConfigureAwait(false);
                return (true, "cancelling");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[agent-session] 发送取消失败: {ex.Message}");
            }
        }
        // 会话不可用：本地标记为 cancelled（DEF-23 状态语义），不伪造成 failed
        _jobs.Update(jobId, j =>
        {
            if (!Channel4JobStates.IsTerminal(j.State))
            {
                j.State = Channel4JobStates.Cancelled;
                j.CancelRequested = true;
                j.FinishedAt = NowIso();
            }
        });
        if (_jobs.TrySnapshot(jobId, out JobSnapshot? offlineSnap) && offlineSnap is not null)
        {
            _events.Publish("job.state", session.SessionId, jobId, new Dictionary<string, object?> { ["state"] = Channel4JobStates.Cancelled });
            _events.Publish("job.finished", session.SessionId, jobId, new Dictionary<string, object?>
            {
                ["state"] = Channel4JobStates.Cancelled,
                ["exitCode"] = offlineSnap.ExitCode,
                ["startedAt"] = offlineSnap.StartedAt,
                ["finishedAt"] = offlineSnap.FinishedAt,
                ["durationMs"] = offlineSnap.DurationMs ?? 0,
                ["outputBytes"] = offlineSnap.OutputBytes,
                ["truncated"] = offlineSnap.Truncated,
                ["hostAuditId"] = offlineSnap.HostAuditId,
                ["policyDecision"] = "cancelled_offline",
            });
        }
        CompleteCurrentJob(session, jobId);
        _audit.Write("exec_cancelled", session.SessionId, jobId, session.DeviceId, detail: new Dictionary<string, object?>
        {
            ["reason"] = reason ?? "cancelled_offline",
        });
        return (true, "cancelling");
    }

    public (bool Found, bool Evicted, IReadOnlyList<JobOutputChunk> Chunks, long NextSeq, bool Eof) GetJobOutput(string jobId, long afterSeq)
    {
        if (_jobs.Find(jobId) is null)
        {
            throw new AgentApiException(404, "NOT_FOUND", "作业不存在");
        }
        JobStore.OutputPage page = _jobs.GetOutput(jobId, afterSeq);
        return (page.Found, page.Evicted, page.Chunks, page.NextSeq, page.Eof);
    }

    public async Task AdminRequestAsync(string sessionId, string? reason)
    {
        AgentSession session = RequireSession(sessionId);
        if (!_settings.AllowAdminRequest)
        {
            throw new AgentApiException(403, "ADMIN_REQUEST_DISABLED", "控制端未开启管理员请求开关（仅设置页可开启）");
        }
        AgentCapabilities? capabilities;
        AgentExecClient? client;
        lock (session.Gate)
        {
            if (session.State != "connected" || session.Closing)
            {
                throw new AgentApiException(409, "SESSION_NOT_CONNECTED", "会话未就绪或已关闭");
            }
            capabilities = session.Capabilities;
            client = session.ExecClient;
        }
        if (capabilities is null || !capabilities.AdminAllowed)
        {
            throw new AgentApiException(403, "ADMIN_NOT_ALLOWED", "被控端未允许管理员操作");
        }
        if (client is null)
        {
            throw new AgentApiException(409, "SESSION_NOT_CONNECTED", "会话未就绪或已关闭");
        }
        await client.SendAdminModeRequestAsync(reason, CancellationToken.None).ConfigureAwait(false);
        _audit.Write("api_request", sessionId, null, session.DeviceId, detail: new Dictionary<string, object?>
        {
            ["action"] = "admin-request",
            ["reason"] = reason,
        });
    }

    public object GetDevicePolicy(string deviceId)
    {
        AgentSession? connected;
        lock (_gate)
        {
            connected = _sessionOrder.LastOrDefault(s => s.DeviceId == deviceId && s.State == "connected");
        }
        if (connected is not null)
        {
            lock (connected.Gate)
            {
                return new Dictionary<string, object?>
                {
                    ["policy"] = connected.Policy,
                    ["capabilities"] = connected.Capabilities,
                    ["stale"] = false,
                };
            }
        }
        lock (_gate)
        {
            if (_policyCache.TryGetValue(deviceId, out var cached))
            {
                return new Dictionary<string, object?>
                {
                    ["policy"] = cached.Policy,
                    ["capabilities"] = cached.Capabilities,
                    ["stale"] = true,
                };
            }
        }
        return new Dictionary<string, object?>
        {
            ["policy"] = null,
            ["capabilities"] = null,
            ["stale"] = true,
        };
    }

    private void PublishSessionState(AgentSession session, string state)
    {
        SessionErrorInfo? error;
        lock (session.Gate)
        {
            error = session.ErrorCode is null ? null : new SessionErrorInfo { Code = session.ErrorCode, Message = session.ErrorMessage ?? string.Empty };
        }
        var data = new Dictionary<string, object?>
        {
            ["deviceId"] = session.DeviceId,
            ["state"] = state,
        };
        if (error is not null)
        {
            data["error"] = error;
        }
        _events.Publish("session.state", session.SessionId, null, data);
    }

    private void PublishSessionPolicy(AgentSession session)
    {
        AgentCapabilities? capabilities;
        SessionPolicySnapshot? policy;
        string adminMode;
        lock (session.Gate)
        {
            capabilities = session.Capabilities;
            policy = session.Policy;
            adminMode = session.AdminMode;
        }
        _events.Publish("session.policy", session.SessionId, null, new Dictionary<string, object?>
        {
            ["capabilities"] = capabilities,
            ["policy"] = policy,
            ["adminMode"] = adminMode,
        });
    }

    private void PublishJobFinished(string jobId, AgentSession session, string state, int? exitCode, string? signal,
        string? startedAt, string? finishedAt, long durationMs, long outputBytes, bool truncated, string? hostAuditId, string? policyDecision)
    {
        _events.Publish("job.finished", session.SessionId, jobId, new Dictionary<string, object?>
        {
            ["state"] = state,
            ["exitCode"] = exitCode,
            ["signal"] = signal,
            ["startedAt"] = startedAt,
            ["finishedAt"] = finishedAt,
            ["durationMs"] = durationMs,
            ["outputBytes"] = outputBytes,
            ["truncated"] = truncated,
            ["hostAuditId"] = hostAuditId,
            ["policyDecision"] = policyDecision ?? "unknown",
        });
    }

    private static string Redact(string command) => SensitiveDataRedactor.Redact(command);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        List<string> ids;
        lock (_gate)
        {
            ids = _sessionOrder.Select(s => s.SessionId).ToList();
        }
        foreach (string id in ids)
        {
            try
            {
                await CloseSessionAsync(id).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        await _transport.DisposeAsync().ConfigureAwait(false);
    }
}
