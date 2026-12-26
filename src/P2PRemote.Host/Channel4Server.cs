using System.Text;
using System.Text.Json;
using P2PRemote.Session.Channel4;
using P2PRemote.Transport;

namespace P2PRemote.Host;

/// <summary>
/// 被控端信道 4 服务（Terminal / AgentExec，MVP 仅实现 exec_* 作业消息，pty_* 预留）：
/// agent_hello → exec_request → 逐条本机确认 → exec_accepted → exec_output → exec_exit/exec_denied；
/// 支持 exec_cancel、job_status_query、admin_mode_request；断线时终止本会话所有运行作业并杀进程树；写本机审计。
/// </summary>
public sealed class Channel4Server : IAsyncDisposable
{
    private sealed class ActiveJob
    {
        public required ExecRequest Request { get; init; }
        public required PolicyEvaluation Evaluation { get; init; }
        public required string AuditId { get; init; }
        public required string ConfirmId { get; init; }
        public string State { get; set; } = Channel4JobStates.WaitingConfirm;
        public CancellationTokenSource? ConfirmCts { get; set; }
        public CancellationTokenSource? ExecCts { get; set; }
        public IProcessControl? Process { get; set; }
        public int CancelRequested;
        public long OutputBytes;
        public long NextSeq;
        public DateTimeOffset? StartedAt { get; set; }
        public string? StartedAtIso { get; set; }
    }

    private readonly MuxChannel _channel;
    private readonly HostSettings _settings;
    private readonly string _sessionId;
    private readonly string _peerDeviceId;
    private readonly string _peerIdentityFingerprint;
    private readonly ICommandExecutor _executor;
    private readonly IHostConfirmPrompt _confirmPrompt;
    private readonly HostAuditLog _audit;
    private readonly IHostVisibility _visibility;
    private readonly HostJobHistory _history;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _jobsGate = new();
    private readonly Dictionary<string, ActiveJob> _activeJobs = new(StringComparer.Ordinal);
    private readonly object _tasksGate = new();
    private readonly List<Task> _backgroundTasks = new();
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly SemaphoreSlim _adminGate = new(1, 1);
    private volatile bool _adminModeEnabled;
    private int _disposed;

    public Channel4Server(
        MuxChannel channel4,
        HostSettings settings,
        string sessionId,
        string peerDeviceId,
        string peerIdentityFingerprint,
        ICommandExecutor executor,
        IHostConfirmPrompt confirmPrompt,
        HostAuditLog audit,
        IHostVisibility visibility,
        HostJobHistory? history = null,
        TimeProvider? time = null,
        Action<string>? log = null)
    {
        _channel = channel4;
        _settings = settings;
        _sessionId = sessionId;
        _peerDeviceId = peerDeviceId;
        _peerIdentityFingerprint = peerIdentityFingerprint;
        _executor = executor;
        _confirmPrompt = confirmPrompt;
        _audit = audit;
        _visibility = visibility;
        _history = history ?? new HostJobHistory();
        _time = time ?? TimeProvider.System;
        _log = log;
    }

    public bool AdminModeEnabled => _adminModeEnabled;

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _visibility.StopToken);
        using var reg = runCts.Token.Register(() =>
        {
            try
            {
                _sessionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        });
        _visibility.ShowSession(_sessionId, _peerDeviceId, _peerIdentityFingerprint);
        string sessionAuditId = HostAuditLog.NewAuditId();
        _audit.Write("session_open", e =>
        {
            e.HostAuditId = sessionAuditId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?>
            {
                ["agentEnabled"] = _settings.AgentEnabled,
                ["adminAllowed"] = _settings.AdminAllowed,
                ["policyVersion"] = _settings.PolicyVersion,
            };
        });

        try
        {
            await SendAsync(new AgentHello
            {
                ProtocolVersion = Channel4Protocol.ProtocolVersion,
                HostId = _settings.HostId,
                Os = "windows",
                Shells = [Channel4Protocol.ShellPowerShell, Channel4Protocol.ShellCmd],
                PolicyVersion = _settings.PolicyVersion,
                Capabilities = new AgentCapabilities
                {
                    Exec = true,
                    Pty = false,
                    AdminAllowed = _settings.AdminAllowed,
                    RequirePerCommandConfirm = true,
                    UnattendedAllowed = false,
                    MaxConcurrentJobs = _settings.MaxConcurrentJobs,
                    MaxOutputBytes = _settings.MaxOutputBytes,
                    MaxTimeoutMs = _settings.MaxTimeoutMs,
                },
                Policy = new AgentPolicyInfo { AgentEnabled = _settings.AgentEnabled },
            }, runCts.Token).ConfigureAwait(false);

            while (!runCts.IsCancellationRequested)
            {
                byte[]? raw = await _channel.ReceiveAsync(runCts.Token).ConfigureAwait(false);
                if (raw is null)
                {
                    break;
                }
                await DispatchAsync(raw, runCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
        catch (TransportException ex)
        {
            _log?.Invoke($"[host-ch4] 会话连接结束: {ex.Message}");
        }
        finally
        {
            try
            {
                _sessionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            // 终止本会话所有运行中作业并杀进程树
            lock (_jobsGate)
            {
                foreach (var job in _activeJobs.Values)
                {
                    Interlocked.Exchange(ref job.CancelRequested, 1);
                    try
                    {
                        job.ConfirmCts?.Cancel();
                    }
                    catch
                    {
                    }
                    try
                    {
                        job.ExecCts?.Cancel();
                    }
                    catch
                    {
                    }
                    try
                    {
                        job.Process?.KillTree();
                    }
                    catch
                    {
                    }
                }
            }
            Task[] pending;
            lock (_tasksGate)
            {
                pending = _backgroundTasks.ToArray();
            }
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
            }
            catch
            {
            }
            _audit.Write("session_close", e =>
            {
                e.HostAuditId = sessionAuditId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.HostVersion = _settings.HostVersion;
                e.PolicyVersion = _settings.PolicyVersion;
                e.Detail = new Dictionary<string, object?> { ["reason"] = _sessionCts.IsCancellationRequested ? "closed" : "eof" };
            });
            _visibility.HideSession(_sessionId);
            _visibility.UpdateJob(null, null);
        }
    }

    private async Task DispatchAsync(byte[] raw, CancellationToken ct)
    {
        if (!Channel4Codec.TryDeserialize(raw, out Channel4Message? message, out string? error) || message is null)
        {
            string code = error == "UNSUPPORTED_PROTOCOL_VERSION" || error == "UNSUPPORTED_TYPE"
                ? Channel4ErrorCodes.Unsupported
                : Channel4ErrorCodes.InvalidRequest;
            await SendSafeAsync(new AgentError { Code = code, Message = error ?? "无法解析消息" }, ct).ConfigureAwait(false);
            return;
        }
        switch (message)
        {
            case ExecRequest request:
                await OnExecRequestAsync(request, ct).ConfigureAwait(false);
                break;
            case ExecCancel cancel:
                await OnExecCancelAsync(cancel).ConfigureAwait(false);
                break;
            case JobStatusQuery query:
                await OnJobStatusQueryAsync(query, ct).ConfigureAwait(false);
                break;
            case AdminModeRequest admin:
                Track(Task.Run(() => OnAdminModeRequestAsync(admin), CancellationToken.None));
                break;
            case AgentError agentError:
                _log?.Invoke($"[host-ch4] 控制端协议错误: {agentError.Code} {agentError.Message}");
                break;
            default:
                await SendSafeAsync(new AgentError
                {
                    Code = Channel4ErrorCodes.InvalidRequest,
                    Message = $"不支持的消息类型或方向: {message.Type}",
                }, ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task OnExecRequestAsync(ExecRequest request, CancellationToken ct)
    {
        // 1) 幂等/重连去重：相同 jobId 或 idempotencyKey 不重复执行，重发已有回执/状态。
        if (_history.TryGet(request.JobId, request.IdempotencyKey, out HostJobRecord? existing) && existing is not null)
        {
            Channel4Message replay = existing.TerminalMessage
                ?? existing.AcceptedMessage
                ?? existing.WaitingMessage
                ?? BuildJobStatus(existing);
            _audit.Write("exec_requested", e =>
            {
                e.HostAuditId = existing.HostAuditId;
                e.JobId = existing.JobId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.PolicyVersion = _settings.PolicyVersion;
                e.HostVersion = _settings.HostVersion;
                e.Detail = new Dictionary<string, object?> { ["duplicate"] = true, ["state"] = existing.State };
            });
            await SendSafeAsync(replay, ct).ConfigureAwait(false);
            return;
        }

        // 2) 被控端总开关（默认关）
        if (!_settings.AgentEnabled)
        {
            await SendDeniedAsync(request.JobId, Channel4ErrorCodes.PolicyDenied, "被控端未开启 Agent 操作", Channel4RiskLevels.Normal, "denied_agent_disabled", ct).ConfigureAwait(false);
            return;
        }

        // 3) 策略判定（权威）
        PolicyEvaluation evaluation;
        lock (_jobsGate)
        {
            int active = _activeJobs.Count;
            evaluation = new ExecPolicyEngine(_settings).Evaluate(request, _adminModeEnabled, active);
        }
        if (!evaluation.Allow)
        {
            await SendDeniedAsync(request.JobId, evaluation.DenyCode ?? Channel4ErrorCodes.PolicyDenied, evaluation.DenyMessage ?? "策略拒绝", evaluation.RiskLevel, evaluation.PolicyDecision, ct).ConfigureAwait(false);
            return;
        }

        string auditId = HostAuditLog.NewAuditId();
        string confirmId = "cf_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        DateTimeOffset now = _time.GetUtcNow();
        var activeJob = new ActiveJob
        {
            Request = request,
            Evaluation = evaluation,
            AuditId = auditId,
            ConfirmId = confirmId,
            State = Channel4JobStates.WaitingConfirm,
        };
        var waitingMessage = new ExecWaitingConfirm
        {
            JobId = request.JobId,
            ConfirmId = confirmId,
            RiskLevel = evaluation.RiskLevel,
            Summary = evaluation.Summary,
            ExpiresAt = now.AddMilliseconds(_settings.ConfirmTimeoutMs).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        };
        lock (_jobsGate)
        {
            _activeJobs[request.JobId] = activeJob;
        }
        var record = new HostJobRecord
        {
            JobId = request.JobId,
            IdempotencyKey = request.IdempotencyKey,
            SessionId = _sessionId,
            State = Channel4JobStates.WaitingConfirm,
            HostAuditId = auditId,
            WaitingMessage = waitingMessage,
        };
        _history.Register(record);

        string fullCommand = ExecPolicyEngine.BuildFullCommandText(request.Command, request.Args ?? Array.Empty<string>());
        _audit.Write("exec_requested", e =>
        {
            e.HostAuditId = auditId;
            e.JobId = request.JobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Requester = request.Requester is null ? null : new Dictionary<string, object?>
            {
                ["agentId"] = request.Requester.AgentId,
                ["agentName"] = request.Requester.AgentName,
                ["runId"] = request.Requester.RunId,
            };
            e.Command = AuditRedactor.RedactCommand(fullCommand);
            e.CommandSha256 = AuditRedactor.Sha256Hex(fullCommand);
            e.Cwd = request.Cwd;
            e.Shell = request.Shell;
            e.RiskLevel = evaluation.RiskLevel;
            e.PolicyDecision = evaluation.PolicyDecision;
            e.ConfirmId = confirmId;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?>
            {
                ["reason"] = request.Reason,
                ["timeoutMs"] = evaluation.EffectiveTimeoutMs,
                ["maxOutputBytes"] = evaluation.EffectiveMaxOutputBytes,
            };
        });
        _audit.Write("confirm_shown", e =>
        {
            e.HostAuditId = auditId;
            e.JobId = request.JobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.ConfirmId = confirmId;
            e.Command = AuditRedactor.RedactCommand(fullCommand);
            e.CommandSha256 = AuditRedactor.Sha256Hex(fullCommand);
            e.RiskLevel = evaluation.RiskLevel;
            e.Detail = new Dictionary<string, object?> { ["expiresAt"] = waitingMessage.ExpiresAt };
        });

        Track(Task.Run(() => HandleExecAsync(activeJob, waitingMessage, fullCommand), CancellationToken.None));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task HandleExecAsync(ActiveJob job, ExecWaitingConfirm waitingMessage, string fullCommand)
    {
        ExecRequest request = job.Request;
        try
        {
            await SendSafeAsync(waitingMessage, _sessionCts.Token).ConfigureAwait(false);
            _visibility.UpdateJob(job.Evaluation.Summary, job.Evaluation.RiskLevel);

            using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            confirmCts.CancelAfter(Math.Max(100, _settings.ConfirmTimeoutMs));
            job.ConfirmCts = confirmCts;

            HostConfirmDecision decision;
            try
            {
                decision = await _confirmPrompt.RequestConfirmationAsync(new HostConfirmRequest(
                    job.ConfirmId,
                    request.JobId,
                    _sessionId,
                    request.Shell,
                    request.Command,
                    request.Args,
                    request.Cwd,
                    request.Reason,
                    request.Requester,
                    job.Evaluation.RiskLevel,
                    job.Evaluation.Summary,
                    _peerDeviceId,
                    DateTimeOffset.Parse(waitingMessage.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture)), confirmCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                decision = HostConfirmDecision.TimedOut;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host-ch4] 确认提示异常: {ex.Message}");
                decision = HostConfirmDecision.Rejected;
            }

            if (Volatile.Read(ref job.CancelRequested) != 0)
            {
                WriteConfirmResult(job, fullCommand, "cancelled");
                await FinalizeCancelledAsync(job, fullCommand, "cancelled_by_controller").ConfigureAwait(false);
                return;
            }
            if (_sessionCts.IsCancellationRequested)
            {
                WriteConfirmResult(job, fullCommand, "cancelled");
                await FinalizeCancelledAsync(job, fullCommand, "session_closed").ConfigureAwait(false);
                return;
            }
            if (decision == HostConfirmDecision.TimedOut && confirmCts.IsCancellationRequested)
            {
                WriteConfirmResult(job, fullCommand, "timeout");
                await DenyAndFinishAsync(job, fullCommand, Channel4ErrorCodes.ConfirmTimeout, "本机确认超时（默认拒绝）", "denied_confirm_timeout").ConfigureAwait(false);
                return;
            }
            if (decision != HostConfirmDecision.Allowed)
            {
                WriteConfirmResult(job, fullCommand, "rejected");
                await DenyAndFinishAsync(job, fullCommand, Channel4ErrorCodes.UserRejected, "本机用户拒绝执行", "denied_user_rejected").ConfigureAwait(false);
                return;
            }

            WriteConfirmResult(job, fullCommand, "allowed");

            DateTimeOffset startedAt = _time.GetUtcNow();
            string startedIso = startedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            job.StartedAt = startedAt;
            job.StartedAtIso = startedIso;
            job.State = Channel4JobStates.Running;
            var accepted = new ExecAccepted
            {
                JobId = request.JobId,
                State = Channel4JobStates.Running,
                StartedAt = startedIso,
            };
            _history.Update(request.JobId, r =>
            {
                r.State = Channel4JobStates.Running;
                r.StartedAt = startedIso;
                r.AcceptedMessage = accepted;
            });
            await SendSafeAsync(accepted, _sessionCts.Token).ConfigureAwait(false);
            _audit.Write("exec_started", e =>
            {
                e.HostAuditId = job.AuditId;
                e.JobId = request.JobId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.RiskLevel = job.Evaluation.RiskLevel;
                e.PolicyDecision = job.Evaluation.PolicyDecision;
                e.ConfirmId = job.ConfirmId;
                e.ConfirmResult = "allowed";
                e.HostVersion = _settings.HostVersion;
                e.PolicyVersion = _settings.PolicyVersion;
            });
            _visibility.UpdateJob(job.Evaluation.Summary + "（执行中）", job.Evaluation.RiskLevel);

            using var execCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            job.ExecCts = execCts;
            var spec = new ExecProcessSpec
            {
                JobId = request.JobId,
                Shell = request.Shell,
                Command = request.Command,
                Args = request.Args,
                Cwd = request.Cwd,
                FullCommandText = fullCommand,
            };
            ExecProcessResult result = await _executor.ExecuteAsync(
                spec,
                job.Evaluation.EffectiveTimeoutMs,
                job.Evaluation.EffectiveMaxOutputBytes,
                chunk => OnOutputAsync(job, chunk),
                control => job.Process = control,
                execCts.Token).ConfigureAwait(false);

            string finalState;
            if (Volatile.Read(ref job.CancelRequested) != 0)
            {
                finalState = Channel4JobStates.Cancelled;
            }
            else if (result.StopKind == ExecStopKind.Timeout)
            {
                finalState = Channel4JobStates.Timeout;
            }
            else if (result.StopKind == ExecStopKind.Cancelled)
            {
                finalState = Channel4JobStates.Cancelled;
            }
            else if (result.StartError is not null)
            {
                finalState = Channel4JobStates.Failed;
            }
            else
            {
                finalState = Channel4JobStates.Exited;
            }

            DateTimeOffset finishedAt = _time.GetUtcNow();
            long durationMs = Math.Max(0, (long)(finishedAt - startedAt).TotalMilliseconds);
            long outputBytes;
            bool truncated;
            lock (_jobsGate)
            {
                outputBytes = job.OutputBytes;
                truncated = result.Truncated;
            }
            var exit = new ExecExit
            {
                JobId = request.JobId,
                State = finalState,
                ExitCode = result.ExitCode,
                Signal = null,
                StartedAt = startedIso,
                FinishedAt = finishedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                DurationMs = durationMs,
                OutputBytes = outputBytes,
                Truncated = truncated,
                HostAuditId = job.AuditId,
                PolicyDecision = job.Evaluation.PolicyDecision,
            };
            _history.Update(request.JobId, r =>
            {
                r.State = finalState;
                r.ExitCode = exit.ExitCode;
                r.TerminalMessage = exit;
            });
            string auditEvent = finalState == Channel4JobStates.Cancelled ? "exec_cancelled" : "exec_finished";
            _audit.Write(auditEvent, e =>
            {
                e.HostAuditId = job.AuditId;
                e.JobId = request.JobId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.RiskLevel = job.Evaluation.RiskLevel;
                e.PolicyDecision = job.Evaluation.PolicyDecision;
                e.ConfirmId = job.ConfirmId;
                e.ConfirmResult = "allowed";
                e.ExitCode = exit.ExitCode;
                e.DurationMs = durationMs;
                e.OutputBytes = outputBytes;
                e.Truncated = truncated;
                e.HostVersion = _settings.HostVersion;
                e.PolicyVersion = _settings.PolicyVersion;
                e.Detail = new Dictionary<string, object?>
                {
                    ["state"] = finalState,
                    ["startError"] = result.StartError,
                    ["outputSha256"] = null,
                };
            });
            await SendSafeAsync(exit, _sessionCts.Token).ConfigureAwait(false);
            _visibility.UpdateJob(null, null);
            lock (_jobsGate)
            {
                _activeJobs.Remove(request.JobId);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host-ch4] 处理作业 {request.JobId} 异常: {ex}");
            var exit = new ExecExit
            {
                JobId = request.JobId,
                State = Channel4JobStates.Failed,
                ExitCode = null,
                StartedAt = job.StartedAtIso ?? _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                FinishedAt = _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                DurationMs = 0,
                OutputBytes = 0,
                Truncated = false,
                HostAuditId = job.AuditId,
                PolicyDecision = job.Evaluation.PolicyDecision,
            };
            _history.Update(request.JobId, r =>
            {
                r.State = Channel4JobStates.Failed;
                r.TerminalMessage = exit;
            });
            _audit.Write("exec_finished", e =>
            {
                e.HostAuditId = job.AuditId;
                e.JobId = request.JobId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.PolicyVersion = _settings.PolicyVersion;
                e.HostVersion = _settings.HostVersion;
                e.Detail = new Dictionary<string, object?> { ["state"] = "failed", ["error"] = ex.Message };
            });
            await SendSafeAsync(exit, _sessionCts.Token).ConfigureAwait(false);
            _visibility.UpdateJob(null, null);
            lock (_jobsGate)
            {
                _activeJobs.Remove(request.JobId);
            }
        }
    }

    private async Task OnOutputAsync(ActiveJob job, ExecOutputChunk chunk)
    {
        ExecOutput message;
        lock (_jobsGate)
        {
            long offset = job.OutputBytes;
            // 执行器已按 maxOutputBytes 截断；这里再保证协议单块上限与累计一致
            byte[] data = chunk.Data.ToArray();
            if (data.Length > Channel4Protocol.MaxOutputChunkBytes)
            {
                data = data.AsSpan(0, Channel4Protocol.MaxOutputChunkBytes).ToArray();
            }
            long seq = job.NextSeq++;
            job.OutputBytes += data.Length;
            message = new ExecOutput
            {
                JobId = job.Request.JobId,
                Seq = seq,
                Stream = chunk.Stream == ExecOutputStream.Stderr ? "stderr" : "stdout",
                Encoding = Channel4Protocol.EncodingUtf8,
                Offset = offset,
                Data = Encoding.UTF8.GetString(data),
            };
            _history.Update(job.Request.JobId, r => r.LastOutputSeq = seq);
        }
        // OutputPump 串行化回调，且发送在锁外等待完成，保证 seq 顺序。
        await SendSafeAsync(message, _sessionCts.Token).ConfigureAwait(false);
    }

    private async Task OnExecCancelAsync(ExecCancel cancel)
    {
        ActiveJob? active;
        lock (_jobsGate)
        {
            _activeJobs.TryGetValue(cancel.JobId, out active);
            if (active is not null)
            {
                Interlocked.Exchange(ref active.CancelRequested, 1);
            }
        }
        if (active is not null)
        {
            _log?.Invoke($"[host-ch4] 收到取消请求 job={cancel.JobId} reason={cancel.Reason}");
            try
            {
                active.ConfirmCts?.Cancel();
            }
            catch
            {
            }
            try
            {
                active.ExecCts?.Cancel();
            }
            catch
            {
            }
            return;
        }
        // 已完成作业：幂等重发终态回执（若存在）
        if (_history.TryGet(cancel.JobId, null, out HostJobRecord? record) && record?.TerminalMessage is { } terminal)
        {
            await SendSafeAsync(terminal, _sessionCts.Token).ConfigureAwait(false);
        }
        else
        {
            await SendSafeAsync(new JobStatus { JobId = cancel.JobId, State = Channel4JobStates.Unknown }, _sessionCts.Token).ConfigureAwait(false);
        }
    }

    private async Task OnJobStatusQueryAsync(JobStatusQuery query, CancellationToken ct)
    {
        _history.TryGet(query.JobId, query.IdempotencyKey, out HostJobRecord? record);
        JobStatus status = record is not null
            ? BuildJobStatus(record)
            : new JobStatus { JobId = query.JobId ?? string.Empty, State = Channel4JobStates.Unknown };
        _audit.Write("job_status_query", e =>
        {
            e.HostAuditId = record?.HostAuditId ?? HostAuditLog.NewAuditId();
            e.JobId = query.JobId ?? record?.JobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?>
            {
                ["idempotencyKey"] = query.IdempotencyKey,
                ["state"] = status.State,
            };
        });
        await SendSafeAsync(status, ct).ConfigureAwait(false);
    }

    private static JobStatus BuildJobStatus(HostJobRecord record) => new()
    {
        JobId = record.JobId,
        State = record.State,
        StartedAt = record.StartedAt,
        ExitCode = record.ExitCode,
        LastOutputSeq = record.LastOutputSeq,
        HostAuditId = record.HostAuditId,
    };

    private async Task OnAdminModeRequestAsync(AdminModeRequest request)
    {
        await _adminGate.WaitAsync().ConfigureAwait(false);
        try
        {
            string adminAuditId = HostAuditLog.NewAuditId();
            _audit.Write("admin_mode_requested", e =>
            {
                e.HostAuditId = adminAuditId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.HostVersion = _settings.HostVersion;
                e.PolicyVersion = _settings.PolicyVersion;
                e.Detail = new Dictionary<string, object?> { ["reason"] = request.Reason };
            });
            if (!_settings.AdminAllowed)
            {
                _adminModeEnabled = false;
                await SendSafeAsync(new AdminModeResult { State = "denied" }, _sessionCts.Token).ConfigureAwait(false);
                _audit.Write("admin_mode_result", e =>
                {
                    e.HostAuditId = adminAuditId;
                    e.SessionId = _sessionId;
                    e.PeerDeviceId = _peerDeviceId;
                    e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                    e.PolicyVersion = _settings.PolicyVersion;
                    e.HostVersion = _settings.HostVersion;
                    e.Detail = new Dictionary<string, object?> { ["state"] = "denied", ["reason"] = "admin_disabled" };
                });
                return;
            }
            await SendSafeAsync(new AdminModeResult { State = "pending" }, _sessionCts.Token).ConfigureAwait(false);
            using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            confirmCts.CancelAfter(Math.Max(100, _settings.ConfirmTimeoutMs));
            HostConfirmDecision decision;
            try
            {
                decision = await _confirmPrompt.RequestAdminModeConfirmationAsync(
                    new HostAdminConfirmRequest(_sessionId, _peerDeviceId, request.Reason, DateTimeOffset.UtcNow.AddMilliseconds(_settings.ConfirmTimeoutMs)),
                    confirmCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                decision = HostConfirmDecision.TimedOut;
            }
            catch
            {
                decision = HostConfirmDecision.Rejected;
            }
            string state = decision == HostConfirmDecision.Allowed ? "enabled" : "denied";
            _adminModeEnabled = state == "enabled";
            await SendSafeAsync(new AdminModeResult { State = state }, _sessionCts.Token).ConfigureAwait(false);
            _audit.Write("admin_mode_result", e =>
            {
                e.HostAuditId = adminAuditId;
                e.SessionId = _sessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.PolicyVersion = _settings.PolicyVersion;
                e.HostVersion = _settings.HostVersion;
                e.Detail = new Dictionary<string, object?> { ["state"] = state };
            });
        }
        finally
        {
            _adminGate.Release();
        }
    }

    private void WriteConfirmResult(ActiveJob job, string fullCommand, string result)
    {
        _audit.Write("confirm_result", e =>
        {
            e.HostAuditId = job.AuditId;
            e.JobId = job.Request.JobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.ConfirmId = job.ConfirmId;
            e.ConfirmResult = result;
            e.RiskLevel = job.Evaluation.RiskLevel;
            e.Command = AuditRedactor.RedactCommand(fullCommand);
            e.CommandSha256 = AuditRedactor.Sha256Hex(fullCommand);
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
        });
    }

    private async Task DenyAndFinishAsync(ActiveJob job, string fullCommand, string code, string message, string policyDecision)
    {
        var denied = new ExecDenied
        {
            JobId = job.Request.JobId,
            Code = code,
            Message = message,
            HostAuditId = job.AuditId,
        };
        _history.Update(job.Request.JobId, r =>
        {
            r.State = Channel4JobStates.Denied;
            r.TerminalMessage = denied;
        });
        _audit.Write("exec_denied", e =>
        {
            e.HostAuditId = job.AuditId;
            e.JobId = job.Request.JobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Command = AuditRedactor.RedactCommand(fullCommand);
            e.CommandSha256 = AuditRedactor.Sha256Hex(fullCommand);
            e.RiskLevel = job.Evaluation.RiskLevel;
            e.PolicyDecision = policyDecision;
            e.ConfirmId = job.ConfirmId;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?> { ["code"] = code, ["message"] = message };
        });
        await SendSafeAsync(denied, _sessionCts.Token).ConfigureAwait(false);
        _visibility.UpdateJob(null, null);
        lock (_jobsGate)
        {
            _activeJobs.Remove(job.Request.JobId);
        }
    }

    private async Task SendDeniedAsync(string jobId, string code, string message, string riskLevel, string policyDecision, CancellationToken ct)
    {
        string auditId = HostAuditLog.NewAuditId();
        var denied = new ExecDenied { JobId = jobId, Code = code, Message = message, HostAuditId = auditId };
        _audit.Write("exec_denied", e =>
        {
            e.HostAuditId = auditId;
            e.JobId = jobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.RiskLevel = riskLevel;
            e.PolicyDecision = policyDecision;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?> { ["code"] = code, ["message"] = message };
        });
        await SendSafeAsync(denied, ct).ConfigureAwait(false);
    }

    private async Task FinalizeCancelledAsync(ActiveJob job, string fullCommand, string reason)
    {
        DateTimeOffset now = _time.GetUtcNow();
        string iso = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var exit = new ExecExit
        {
            JobId = job.Request.JobId,
            State = Channel4JobStates.Cancelled,
            ExitCode = null,
            StartedAt = job.StartedAtIso ?? iso,
            FinishedAt = iso,
            DurationMs = job.StartedAt is { } s ? Math.Max(0, (long)(now - s).TotalMilliseconds) : 0,
            OutputBytes = 0,
            Truncated = false,
            HostAuditId = job.AuditId,
            PolicyDecision = job.Evaluation.PolicyDecision,
        };
        _history.Update(job.Request.JobId, r =>
        {
            r.State = Channel4JobStates.Cancelled;
            r.TerminalMessage = exit;
        });
        _audit.Write("exec_cancelled", e =>
        {
            e.HostAuditId = job.AuditId;
            e.JobId = job.Request.JobId;
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Command = AuditRedactor.RedactCommand(fullCommand);
            e.CommandSha256 = AuditRedactor.Sha256Hex(fullCommand);
            e.RiskLevel = job.Evaluation.RiskLevel;
            e.PolicyDecision = job.Evaluation.PolicyDecision;
            e.ConfirmId = job.ConfirmId;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?> { ["reason"] = reason };
        });
        await SendSafeAsync(exit, _sessionCts.Token).ConfigureAwait(false);
        _visibility.UpdateJob(null, null);
        lock (_jobsGate)
        {
            _activeJobs.Remove(job.Request.JobId);
        }
    }

    private async Task SendAsync(Channel4Message message, CancellationToken ct)
    {
        byte[] bytes = Channel4Codec.Serialize(message);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _channel.SendAsync(bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendSafeAsync(Channel4Message message, CancellationToken ct)
    {
        try
        {
            await SendAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host-ch4] 发送 {message.Type} 失败: {ex.Message}");
        }
    }

    private void Track(Task task)
    {
        lock (_tasksGate)
        {
            _backgroundTasks.Add(task);
            _backgroundTasks.RemoveAll(t => t.IsCompleted);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _sessionCts.Cancel();
        Task[] pending;
        lock (_tasksGate)
        {
            pending = _backgroundTasks.ToArray();
        }
        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
        }
        _sendLock.Dispose();
        _adminGate.Dispose();
        _sessionCts.Dispose();
    }
}
