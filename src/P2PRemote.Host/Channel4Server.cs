using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;
using P2PRemote.Transport;

namespace P2PRemote.Host;

/// <summary>
/// 被控端信道 4 服务（Terminal / AgentExec，MVP 仅实现 exec_* 作业消息，pty_* 预留）：
/// agent_hello → exec_request → 逐条本机确认 → exec_accepted → exec_output → exec_exit/exec_denied；
/// 支持 exec_cancel、job_status_query、admin_mode_request；断线时终止本会话所有运行作业并杀进程树；写本机审计。
/// 授权边界（DEF-01）：构造方必须传入 Punch 已验证的 sameOwner/e2e；任一不满足时 Host 直接拒绝会话与所有 exec_request。
/// 取消语义（DEF-03）：每个作业从注册起拥有 JobCts（链接会话取消），确认/执行 CTS 均链接自它；启动进程前检查取消。
/// 输出编码（DEF-02）：有状态 UTF-8 编码器跨块拼接；非 UTF-8/二进制输出按 base64 分块回传。
/// </summary>
public sealed class Channel4Server : IAsyncDisposable
{
    private sealed class EncodedOutput
    {
        public required string Encoding { get; init; }
        public required int RawByteCount { get; init; }
        public required string Data { get; init; }
    }

    /// <summary>单流（stdout/stderr 各一个）有状态输出编码器：合法 UTF-8 → utf-8 文本（跨块拼字符）；非法/二进制 → base64。</summary>
    private sealed class StreamOutputEncoder
    {
        private readonly List<byte> _carry = new();

        public EncodedOutput? Encode(ReadOnlySpan<byte> chunk)
        {
            if (_carry.Count == 0 && chunk.Length == 0)
            {
                return null;
            }
            byte[] combined = new byte[_carry.Count + chunk.Length];
            _carry.CopyTo(combined, 0);
            chunk.CopyTo(combined.AsSpan(_carry.Count));
            _carry.Clear();
            if (combined.Length == 0)
            {
                return null;
            }
            if (!Utf8TextUtil.TryAnalyze(combined, out int validLen, out int tail))
            {
                return new EncodedOutput
                {
                    Encoding = Channel4Protocol.EncodingBase64,
                    RawByteCount = combined.Length,
                    Data = Convert.ToBase64String(combined),
                };
            }
            if (tail > 0)
            {
                _carry.AddRange(combined.AsSpan(validLen, tail));
            }
            if (validLen == 0)
            {
                return null;
            }
            return new EncodedOutput
            {
                Encoding = Channel4Protocol.EncodingUtf8,
                RawByteCount = validLen,
                Data = Encoding.UTF8.GetString(combined, 0, validLen),
            };
        }

        public EncodedOutput? Flush(bool truncated)
        {
            if (_carry.Count == 0)
            {
                return null;
            }
            byte[] bytes = _carry.ToArray();
            _carry.Clear();
            if (Utf8TextUtil.IsValidUtf8(bytes))
            {
                return new EncodedOutput
                {
                    Encoding = Channel4Protocol.EncodingUtf8,
                    RawByteCount = bytes.Length,
                    Data = Encoding.UTF8.GetString(bytes),
                };
            }
            if (truncated)
            {
                // 截断边界落在多字节字符中间：丢弃不完整尾巴，避免 U+FFFD
                return null;
            }
            return new EncodedOutput
            {
                Encoding = Channel4Protocol.EncodingBase64,
                RawByteCount = bytes.Length,
                Data = Convert.ToBase64String(bytes),
            };
        }
    }

    private sealed class ActiveJob
    {
        public required ExecRequest Request { get; init; }
        public required PolicyEvaluation Evaluation { get; init; }
        public required string AuditId { get; init; }
        public required string ConfirmId { get; init; }
        public required string SessionId { get; init; }
        public required CancellationTokenSource JobCts { get; init; }
        public string State { get; set; } = Channel4JobStates.WaitingConfirm;
        public CancellationTokenSource? ConfirmCts { get; set; }
        public CancellationTokenSource? ExecCts { get; set; }
        public IProcessControl? Process { get; set; }
        public int CancelRequested;
        public long OutputBytes;
        public long NextSeq;
        public DateTimeOffset? StartedAt { get; set; }
        public string? StartedAtIso { get; set; }
        public StreamOutputEncoder StdoutEncoder { get; } = new();
        public StreamOutputEncoder StderrEncoder { get; } = new();
        public int Finalized;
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
    private readonly bool _peerSameOwner;
    private readonly bool _peerE2e;
    private readonly string? _sessionRejectCode;
    private readonly string? _sessionRejectMessage;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _jobsGate = new();
    private readonly Dictionary<string, ActiveJob> _activeJobs = new(StringComparer.Ordinal);
    private readonly object _tasksGate = new();
    private readonly List<Task> _backgroundTasks = new();
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly SemaphoreSlim _adminGate = new(1, 1);
    private readonly object _adminPolicyGate = new();
    private volatile bool _adminModeEnabled;
    private int _disposed;
    private string? _logicalSessionId;
    private int _logicalSessionBound;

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
        HostJobHistory history,
        TimeProvider? time = null,
        Action<string>? log = null,
        bool sameOwner = false,
        bool e2e = false)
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
        _history = history;
        _time = time ?? TimeProvider.System;
        _log = log;
        _peerSameOwner = sameOwner;
        _peerE2e = e2e;
        _settings.AdminAllowedChanged += OnAdminAllowedChanged;
        if (!_peerSameOwner)
        {
            _sessionRejectCode = Channel4ErrorCodes.CrossAccountNotAllowed;
            _sessionRejectMessage = "MVP 仅支持同账号设备的 Agent 操作，被控端已拒绝跨账号会话";
        }
        else if (!_peerE2e)
        {
            _sessionRejectCode = Channel4ErrorCodes.PeerE2eUnavailable;
            _sessionRejectMessage = "被控端要求 PPE1 端到端认证，已拒绝未加密/旧客户端会话";
        }
    }

    public bool AdminModeEnabled => _adminModeEnabled;

    /// <summary>Host 是否具备管理员能力：仅由进程令牌 TokenElevation 决定（非仅 Administrators 组可见），测试可覆盖。</summary>
    private bool HostElevated => _settings.ElevatedOverride ?? HostPrivilege.IsElevated();

    private void OnAdminAllowedChanged(bool allowed)
    {
        if (!allowed)
        {
            _ = Task.Run(() => RevokeAdminModeAsync("policy_changed"));
        }
    }

    /// <summary>P0-03：关闭 AdminAllowed / 失去提权时立即清除会话级管理员模式并通知控制端。</summary>
    private async Task RevokeAdminModeAsync(string reason)
    {
        lock (_adminPolicyGate)
        {
            if (!_adminModeEnabled)
            {
                return;
            }
            _adminModeEnabled = false;
        }
        try
        {
            await SendSafeAsync(new AdminModeResult { State = "disabled" }, _sessionCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
        _audit.Write("admin_mode_result", e =>
        {
            e.SessionId = _sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.PolicyVersion = _settings.PolicyVersion;
            e.HostVersion = _settings.HostVersion;
            e.Detail = new Dictionary<string, object?>
            {
                ["state"] = "disabled",
                ["reason"] = reason,
                ["hostElevated"] = HostElevated,
                ["adminAllowedSetting"] = _settings.AdminAllowed,
            };
        });
    }

    private void SyncAdminPolicy()
    {
        if (_adminModeEnabled && (!_settings.AdminAllowed || !HostElevated))
        {
            _ = Task.Run(() => RevokeAdminModeAsync("policy_changed"));
        }
    }

    private static string EffectiveSessionId(string connectionSessionId, string? requestSessionId) =>
        string.IsNullOrEmpty(requestSessionId) ? connectionSessionId : requestSessionId!;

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
        bool sessionAllowed = _sessionRejectCode is null;
        string sessionAuditId = HostAuditLog.NewAuditId();
        if (sessionAllowed)
        {
            _visibility.ShowSession(_sessionId, _peerDeviceId, _peerIdentityFingerprint);
        }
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
                ["sameOwner"] = _peerSameOwner,
                ["e2e"] = _peerE2e,
                ["accepted"] = sessionAllowed,
                ["rejectCode"] = _sessionRejectCode,
                ["hostElevated"] = HostElevated,
                ["scope"] = "connection",
            };
        });
        string closeReason = "connection_closed";

        try
        {
            if (!sessionAllowed)
            {
                await SendSafeAsync(new AgentError
                {
                    Code = _sessionRejectCode!,
                    Message = _sessionRejectMessage!,
                }, runCts.Token).ConfigureAwait(false);
            }
            else
            {
                bool elevated = HostElevated;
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
                        Elevated = elevated,
                        RestrictedToken = _executor is IRestrictedTokenExecutor rte && rte.RestrictedTokenActive,
                    },
                    Policy = new AgentPolicyInfo { AgentEnabled = _settings.AgentEnabled },
                }, runCts.Token).ConfigureAwait(false);
            }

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
            if (ct.IsCancellationRequested || _visibility.StopToken.IsCancellationRequested)
            {
                closeReason = "session_stop";
            }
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
                        job.JobCts.Cancel();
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
                e.Detail = new Dictionary<string, object?> { ["reason"] = closeReason, ["scope"] = "connection" };
            });
            string? logicalClose;
            lock (_jobsGate)
            {
                logicalClose = _logicalSessionId;
            }
            if (logicalClose is not null)
            {
                _audit.Write("session_close", e =>
                {
                    e.HostAuditId = HostAuditLog.NewAuditId();
                    e.SessionId = logicalClose;
                    e.PeerDeviceId = _peerDeviceId;
                    e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                    e.HostVersion = _settings.HostVersion;
                    e.PolicyVersion = _settings.PolicyVersion;
                    e.Detail = new Dictionary<string, object?>
                    {
                        ["reason"] = closeReason,
                        ["scope"] = "logical",
                        ["connectionSessionId"] = _sessionId,
                    };
                });
            }
            if (sessionAllowed)
            {
                _visibility.HideSession(_sessionId);
                _visibility.UpdateJob(null, null);
            }
        }
    }

    /// <summary>
    /// DEF-20：Host 在收到首个携带控制器逻辑 sessionId 的 exec_request 时补写逻辑会话 session_open（带 connectionSessionId 关联），
    /// 关闭时同时写逻辑/连接两个 scope 的 session_close，使 Host 审计可与控制端 sessionId 对齐。
    /// </summary>
    private void BindLogicalSession(string logicalSessionId)
    {
        if (string.IsNullOrEmpty(logicalSessionId) || string.Equals(logicalSessionId, _sessionId, StringComparison.Ordinal))
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _logicalSessionBound, 1, 0) != 0)
        {
            return;
        }
        lock (_jobsGate)
        {
            _logicalSessionId = logicalSessionId;
        }
        _audit.Write("session_open", e =>
        {
            e.HostAuditId = HostAuditLog.NewAuditId();
            e.SessionId = logicalSessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?>
            {
                ["scope"] = "logical",
                ["connectionSessionId"] = _sessionId,
                ["boundOnFirstRequest"] = true,
                ["sameOwner"] = _peerSameOwner,
                ["e2e"] = _peerE2e,
                ["accepted"] = _sessionRejectCode is null,
            };
        });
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

    private void WriteExecRequestedAudit(
        string auditId,
        ExecRequest request,
        string sessionId,
        string fullCommand,
        string riskLevel,
        string policyDecision,
        string? confirmId = null,
        bool duplicate = false,
        string? duplicateState = null,
        int? effectiveTimeoutMs = null,
        int? effectiveMaxOutputBytes = null)
    {
        _audit.Write("exec_requested", e =>
        {
            e.HostAuditId = auditId;
            e.JobId = request.JobId;
            e.SessionId = sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Requester = request.Requester is null ? null : new Dictionary<string, object?>
            {
                ["agentId"] = request.Requester.AgentId,
                ["agentName"] = request.Requester.AgentName,
                ["runId"] = request.Requester.RunId,
            };
            e.Command = SensitiveDataRedactor.Redact(fullCommand);
            e.CommandSha256 = SensitiveDataRedactor.Sha256Hex(fullCommand);
            e.Cwd = request.Cwd;
            e.Shell = request.Shell;
            e.RiskLevel = riskLevel;
            e.PolicyDecision = policyDecision;
            e.ConfirmId = confirmId;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            var detail = new Dictionary<string, object?>
            {
                ["reason"] = request.Reason,
                ["idempotencyKey"] = request.IdempotencyKey,
            };
            if (effectiveTimeoutMs is not null)
            {
                detail["timeoutMs"] = effectiveTimeoutMs;
            }
            if (effectiveMaxOutputBytes is not null)
            {
                detail["maxOutputBytes"] = effectiveMaxOutputBytes;
            }
            if (duplicate)
            {
                detail["duplicate"] = true;
                detail["state"] = duplicateState;
            }
            e.Detail = detail;
        });
    }

    private async Task OnExecRequestAsync(ExecRequest request, CancellationToken ct)
    {
        string fullCommand = ExecPolicyEngine.BuildFullCommandText(request.Shell ?? Channel4Protocol.ShellPowerShell, request.Command ?? string.Empty, request.Args);
        string logicalSessionId = EffectiveSessionId(_sessionId, request.SessionId);
        BindLogicalSession(logicalSessionId);

        // 0) Host 侧同账号/E2E 强制（DEF-01 纵深防御，不信任控制端校验）
        if (_sessionRejectCode is not null)
        {
            string auditId0 = HostAuditLog.NewAuditId();
            string risk0 = new ExecPolicyEngine(_settings).ClassifyRisk(fullCommand);
            WriteExecRequestedAudit(auditId0, request, logicalSessionId, fullCommand, risk0, "denied_session_policy(" + _sessionRejectCode + ")");
            await SendDeniedAsync(request, logicalSessionId, fullCommand, auditId0, _sessionRejectCode!, _sessionRejectMessage!, risk0, "denied_session_policy", ct).ConfigureAwait(false);
            return;
        }

        // 1) 幂等/重连去重：按 (sessionId, idempotencyKey) 作用域（DEF-08）；命中时重发既有回执并重写 jobId。
        if (_history.TryGet(request.JobId, request.IdempotencyKey, logicalSessionId, out HostJobRecord? existing) && existing is not null)
        {
            Channel4Message replay = existing.TerminalMessage
                ?? existing.AcceptedMessage
                ?? existing.WaitingMessage
                ?? BuildJobStatus(existing);
            replay = RewriteJobId(replay, request.JobId);
            WriteExecRequestedAudit(existing.HostAuditId, request, logicalSessionId, fullCommand,
                existing.TerminalMessage is ExecExit e ? (Channel4RiskLevels.Normal) : Channel4RiskLevels.Normal,
                "duplicate_replay", duplicate: true, duplicateState: existing.State);
            await SendSafeAsync(replay, ct).ConfigureAwait(false);
            return;
        }

        // 2) 参数与幂等键长度校验（DEF-19/DEF-23）+ 被控端总开关（默认关）
        if (request.IdempotencyKey is { Length: > 256 })
        {
            await DenyWithAuditAsync(request, logicalSessionId, fullCommand, Channel4ErrorCodes.InvalidRequest, "idempotencyKey 过长（最大 256）", Channel4RiskLevels.Normal, "invalid_request", ct).ConfigureAwait(false);
            return;
        }
        if (!_settings.AgentEnabled)
        {
            string riskDisabled = new ExecPolicyEngine(_settings).ClassifyRisk(fullCommand);
            await DenyWithAuditAsync(request, logicalSessionId, fullCommand, Channel4ErrorCodes.PolicyDenied, "被控端未开启 Agent 操作", riskDisabled, "denied_agent_disabled", ct).ConfigureAwait(false);
            return;
        }

        // P0-03：每次请求前同步 AdminAllowed/提权状态，关闭开关后立即失效
        SyncAdminPolicy();

        // 3) 策略判定（权威）
        PolicyEvaluation evaluation;
        lock (_jobsGate)
        {
            int active = _activeJobs.Count;
            evaluation = new ExecPolicyEngine(_settings).Evaluate(request, _adminModeEnabled, active);
        }
        if (!evaluation.Allow)
        {
            await DenyWithAuditAsync(request, logicalSessionId, fullCommand,
                evaluation.DenyCode ?? Channel4ErrorCodes.PolicyDenied,
                evaluation.DenyMessage ?? "策略拒绝", evaluation.RiskLevel, evaluation.PolicyDecision, ct,
                evaluation.EffectiveTimeoutMs > 0 ? evaluation.EffectiveTimeoutMs : (int?)null,
                evaluation.EffectiveMaxOutputBytes > 0 ? evaluation.EffectiveMaxOutputBytes : (int?)null).ConfigureAwait(false);
            return;
        }

        string auditId = HostAuditLog.NewAuditId();
        string confirmId = "cf_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        DateTimeOffset now = _time.GetUtcNow();
        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        var activeJob = new ActiveJob
        {
            Request = request,
            Evaluation = evaluation,
            AuditId = auditId,
            ConfirmId = confirmId,
            SessionId = logicalSessionId,
            JobCts = jobCts,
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
            SessionId = logicalSessionId,
            State = Channel4JobStates.WaitingConfirm,
            HostAuditId = auditId,
            WaitingMessage = waitingMessage,
        };
        _history.Register(record);
        WriteExecRequestedAudit(auditId, request, logicalSessionId, fullCommand, evaluation.RiskLevel,
            evaluation.PolicyDecision, confirmId,
            effectiveTimeoutMs: evaluation.EffectiveTimeoutMs,
            effectiveMaxOutputBytes: evaluation.EffectiveMaxOutputBytes);
        _audit.Write("confirm_shown", e =>
        {
            e.HostAuditId = auditId;
            e.JobId = request.JobId;
            e.SessionId = logicalSessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.ConfirmId = confirmId;
            e.Command = SensitiveDataRedactor.Redact(fullCommand);
            e.CommandSha256 = SensitiveDataRedactor.Sha256Hex(fullCommand);
            e.RiskLevel = evaluation.RiskLevel;
            e.Detail = new Dictionary<string, object?>
            {
                ["expiresAt"] = waitingMessage.ExpiresAt,
                ["sameOwner"] = _peerSameOwner,
            };
        });

        Track(Task.Run(() => HandleExecAsync(activeJob, waitingMessage, fullCommand), CancellationToken.None));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static Channel4Message RewriteJobId(Channel4Message message, string newJobId)
    {
        switch (message)
        {
            case ExecExit exit:
                return new ExecExit
                {
                    JobId = newJobId,
                    State = exit.State,
                    ExitCode = exit.ExitCode,
                    Signal = exit.Signal,
                    StartedAt = exit.StartedAt,
                    FinishedAt = exit.FinishedAt,
                    DurationMs = exit.DurationMs,
                    OutputBytes = exit.OutputBytes,
                    Truncated = exit.Truncated,
                    HostAuditId = exit.HostAuditId,
                    PolicyDecision = exit.PolicyDecision,
                };
            case ExecDenied denied:
                return new ExecDenied { JobId = newJobId, Code = denied.Code, Message = denied.Message, HostAuditId = denied.HostAuditId };
            case ExecAccepted accepted:
                return new ExecAccepted { JobId = newJobId, State = accepted.State, StartedAt = accepted.StartedAt };
            case ExecWaitingConfirm waiting:
                return new ExecWaitingConfirm
                {
                    JobId = newJobId,
                    ConfirmId = waiting.ConfirmId,
                    RiskLevel = waiting.RiskLevel,
                    Summary = waiting.Summary,
                    ExpiresAt = waiting.ExpiresAt,
                };
            case JobStatus status:
                return new JobStatus
                {
                    JobId = newJobId,
                    State = status.State,
                    StartedAt = status.StartedAt,
                    ExitCode = status.ExitCode,
                    LastOutputSeq = status.LastOutputSeq,
                    HostAuditId = status.HostAuditId,
                };
            default:
                return message;
        }
    }

    private static bool IsJobCancelled(ActiveJob job) =>
        Volatile.Read(ref job.CancelRequested) != 0 || job.JobCts.IsCancellationRequested;

    private async Task HandleExecAsync(ActiveJob job, ExecWaitingConfirm waitingMessage, string fullCommand)
    {
        ExecRequest request = job.Request;
        try
        {
            // DEF-03：确认 CTS 从作业注册起即链接 JobCts，等待确认期间取消可立即中断提示
            using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(job.JobCts.Token);
            confirmCts.CancelAfter(Math.Max(100, _settings.ConfirmTimeoutMs));
            job.ConfirmCts = confirmCts;

            if (IsJobCancelled(job) || _sessionCts.IsCancellationRequested)
            {
                WriteConfirmResult(job, fullCommand, "cancelled");
                await FinalizeCancelledAsync(job, fullCommand, _sessionCts.IsCancellationRequested ? "session_closed" : "cancelled_before_confirm").ConfigureAwait(false);
                return;
            }

            await SendSafeAsync(waitingMessage, _sessionCts.Token).ConfigureAwait(false);
            _visibility.UpdateJob(job.Evaluation.Summary, job.Evaluation.RiskLevel);

            HostConfirmDecision decision;
            try
            {
                decision = await _confirmPrompt.RequestConfirmationAsync(new HostConfirmRequest(
                    job.ConfirmId,
                    request.JobId,
                    job.SessionId,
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

            if (IsJobCancelled(job))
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
            if (IsJobCancelled(job))
            {
                await FinalizeCancelledAsync(job, fullCommand, "cancelled_after_confirm").ConfigureAwait(false);
                return;
            }

            // 执行 CTS 在发送 accepted 之前创建并赋值，取消窗口由 Executor 启动前检查兜底（DEF-03）
            using var execCts = CancellationTokenSource.CreateLinkedTokenSource(job.JobCts.Token);
            job.ExecCts = execCts;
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
                e.SessionId = job.SessionId;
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

            // P0-03：仅风险级别为 admin 的命令在显式开启且开关/提权均满足时使用 Host 令牌；普通命令始终受限令牌
            bool commandUsesAdmin = job.Evaluation.RiskLevel == Channel4RiskLevels.Admin &&
                                    _adminModeEnabled && _settings.AdminAllowed && HostElevated;
            var spec = new ExecProcessSpec
            {
                JobId = request.JobId,
                Shell = request.Shell,
                Command = request.Command,
                Args = request.Args,
                Cwd = request.Cwd,
                FullCommandText = fullCommand,
                AdminModeEnabled = commandUsesAdmin,
                HostElevatedOverride = _settings.ElevatedOverride,
            };
            ExecProcessResult result = await _executor.ExecuteAsync(
                spec,
                job.Evaluation.EffectiveTimeoutMs,
                job.Evaluation.EffectiveMaxOutputBytes,
                chunk => OnOutputAsync(job, chunk),
                control => job.Process = control,
                execCts.Token).ConfigureAwait(false);

            await FlushOutputEncodersAsync(job, result.Truncated).ConfigureAwait(false);

            string finalState;
            if (Volatile.Read(ref job.CancelRequested) != 0 || _sessionCts.IsCancellationRequested)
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
            lock (_jobsGate)
            {
                outputBytes = job.OutputBytes;
            }
            bool truncated = result.Truncated;
            var exit = new ExecExit
            {
                JobId = request.JobId,
                State = finalState,
                // cancelled/timeout 不返回被杀退出码（DEF-23）
                ExitCode = finalState == Channel4JobStates.Exited ? result.ExitCode : null,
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
                e.SessionId = job.SessionId;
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
                    ["cleanupFailed"] = result.KillFailed,
                    ["usedRestrictedToken"] = result.UsedRestrictedToken,
                    ["hostElevated"] = HostElevated,
                    ["adminMode"] = commandUsesAdmin,
                    ["riskLevel"] = job.Evaluation.RiskLevel,
                    ["launchMode"] = result.LaunchMode,
                };
            });
            await SendSafeAsync(exit, _sessionCts.Token).ConfigureAwait(false);
            _visibility.UpdateJob(null, null);
            RemoveActiveJob(job);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref job.Finalized, 1) != 0)
            {
                return;
            }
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
                e.SessionId = job.SessionId;
                e.PeerDeviceId = _peerDeviceId;
                e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                e.PolicyVersion = _settings.PolicyVersion;
                e.HostVersion = _settings.HostVersion;
                e.Detail = new Dictionary<string, object?> { ["state"] = "failed", ["error"] = ex.Message };
            });
            await SendSafeAsync(exit, _sessionCts.Token).ConfigureAwait(false);
            _visibility.UpdateJob(null, null);
            RemoveActiveJob(job);
        }
    }

    private void RemoveActiveJob(ActiveJob job)
    {
        lock (_jobsGate)
        {
            if (_activeJobs.TryGetValue(job.Request.JobId, out ActiveJob? existing) && ReferenceEquals(existing, job))
            {
                _activeJobs.Remove(job.Request.JobId);
            }
        }
        try
        {
            job.JobCts.Dispose();
        }
        catch
        {
        }
    }

    private async Task EmitOutputAsync(ActiveJob job, ExecOutputStream stream, EncodedOutput encoded)
    {
        ExecOutput message;
        lock (_jobsGate)
        {
            long offset = job.OutputBytes;
            long seq = job.NextSeq++;
            job.OutputBytes += encoded.RawByteCount;
            message = new ExecOutput
            {
                JobId = job.Request.JobId,
                Seq = seq,
                Stream = stream == ExecOutputStream.Stderr ? "stderr" : "stdout",
                Encoding = encoded.Encoding,
                Offset = offset,
                Data = encoded.Data,
            };
            _history.Update(job.Request.JobId, r => r.LastOutputSeq = seq);
        }
        await SendSafeAsync(message, _sessionCts.Token).ConfigureAwait(false);
    }

    private async Task OnOutputAsync(ActiveJob job, ExecOutputChunk chunk)
    {
        EncodedOutput? encoded;
        lock (_jobsGate)
        {
            StreamOutputEncoder encoder = chunk.Stream == ExecOutputStream.Stderr ? job.StderrEncoder : job.StdoutEncoder;
            encoded = encoder.Encode(chunk.Data.Span);
        }
        if (encoded is null)
        {
            return;
        }
        await EmitOutputAsync(job, chunk.Stream, encoded).ConfigureAwait(false);
    }

    private async Task FlushOutputEncodersAsync(ActiveJob job, bool truncated)
    {
        List<(ExecOutputStream Stream, EncodedOutput Encoded)> pending = new();
        lock (_jobsGate)
        {
            EncodedOutput? outFlush = job.StdoutEncoder.Flush(truncated);
            EncodedOutput? errFlush = job.StderrEncoder.Flush(truncated);
            if (outFlush is not null)
            {
                pending.Add((ExecOutputStream.Stdout, outFlush));
            }
            if (errFlush is not null)
            {
                pending.Add((ExecOutputStream.Stderr, errFlush));
            }
        }
        foreach (var item in pending)
        {
            await EmitOutputAsync(job, item.Stream, item.Encoded).ConfigureAwait(false);
        }
    }

    private async Task OnExecCancelAsync(ExecCancel cancel)
    {
        ActiveJob? active;
        string logicalSession = _sessionId;
        lock (_jobsGate)
        {
            _activeJobs.TryGetValue(cancel.JobId, out active);
            if (active is not null)
            {
                Interlocked.Exchange(ref active.CancelRequested, 1);
                logicalSession = active.SessionId;
            }
        }
        if (active is not null)
        {
            _log?.Invoke($"[host-ch4] 收到取消请求 job={cancel.JobId} reason={cancel.Reason}");
            try
            {
                active.JobCts.Cancel();
            }
            catch
            {
            }
            try
            {
                active.Process?.RequestGracefulStop();
            }
            catch
            {
            }
            return;
        }
        // 已完成作业：幂等重发终态回执（若存在）
        bool found = _history.TryGet(cancel.JobId, null, logicalSession, out HostJobRecord? record);
        if (!found)
        {
            found = _history.TryGet(cancel.JobId, null, null, out record);
        }
        if (found && record?.TerminalMessage is { } terminal)
        {
            await SendSafeAsync(RewriteJobId(terminal, cancel.JobId), _sessionCts.Token).ConfigureAwait(false);
        }
        else
        {
            await SendSafeAsync(new JobStatus { JobId = cancel.JobId, State = Channel4JobStates.Unknown }, _sessionCts.Token).ConfigureAwait(false);
        }
    }

    private async Task OnJobStatusQueryAsync(JobStatusQuery query, CancellationToken ct)
    {
        string logicalSession = EffectiveSessionId(_sessionId, query.SessionId);
        bool found = _history.TryGet(query.JobId, query.IdempotencyKey, logicalSession, out HostJobRecord? record);
        if (!found && !string.IsNullOrEmpty(query.SessionId))
        {
            // 兼容未携带 sessionId 的旧控制端查询
            found = _history.TryGet(query.JobId, query.IdempotencyKey, null, out record);
        }
        JobStatus status = found && record is not null
            ? BuildJobStatus(record)
            : new JobStatus { JobId = query.JobId ?? string.Empty, State = Channel4JobStates.Unknown };
        _audit.Write("job_status_query", e =>
        {
            e.HostAuditId = record?.HostAuditId ?? HostAuditLog.NewAuditId();
            e.JobId = query.JobId ?? record?.JobId;
            e.SessionId = logicalSession;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?>
            {
                ["idempotencyKey"] = query.IdempotencyKey,
                ["state"] = status.State,
                ["reconnectQuery"] = true,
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
        SyncAdminPolicy();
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
                e.Detail = new Dictionary<string, object?>
                {
                    ["reason"] = request.Reason,
                    ["hostElevated"] = HostElevated,
                    ["adminAllowedSetting"] = _settings.AdminAllowed,
                    ["sameOwner"] = _peerSameOwner,
                    ["e2e"] = _peerE2e,
                };
            });
            if (_sessionRejectCode is not null || !_settings.AgentEnabled || !_settings.AdminAllowed || !HostElevated)
            {
                _adminModeEnabled = false;
                string denyReason = _sessionRejectCode is not null
                    ? "session_rejected"
                    : (!_settings.AgentEnabled ? "agent_disabled" : (!_settings.AdminAllowed ? "admin_disabled" : "host_not_elevated"));
                await SendSafeAsync(new AdminModeResult { State = "denied" }, _sessionCts.Token).ConfigureAwait(false);
                _audit.Write("admin_mode_result", e =>
                {
                    e.HostAuditId = adminAuditId;
                    e.SessionId = _sessionId;
                    e.PeerDeviceId = _peerDeviceId;
                    e.PeerIdentityFingerprint = _peerIdentityFingerprint;
                    e.PolicyVersion = _settings.PolicyVersion;
                    e.HostVersion = _settings.HostVersion;
                    e.Detail = new Dictionary<string, object?> { ["state"] = "denied", ["reason"] = denyReason, ["hostElevated"] = HostElevated };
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
            if (decision == HostConfirmDecision.Allowed &&
                (_sessionRejectCode is not null || !_settings.AgentEnabled || !_settings.AdminAllowed || !HostElevated))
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
                e.Detail = new Dictionary<string, object?> { ["state"] = state, ["hostElevated"] = HostElevated };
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
            e.SessionId = job.SessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.ConfirmId = job.ConfirmId;
            e.ConfirmResult = result;
            e.RiskLevel = job.Evaluation.RiskLevel;
            e.Command = SensitiveDataRedactor.Redact(fullCommand);
            e.CommandSha256 = SensitiveDataRedactor.Sha256Hex(fullCommand);
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
        });
    }

    private async Task DenyAndFinishAsync(ActiveJob job, string fullCommand, string code, string message, string policyDecision)
    {
        if (Interlocked.Exchange(ref job.Finalized, 1) != 0)
        {
            return;
        }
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
            e.SessionId = job.SessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Command = SensitiveDataRedactor.Redact(fullCommand);
            e.CommandSha256 = SensitiveDataRedactor.Sha256Hex(fullCommand);
            e.Cwd = job.Request.Cwd;
            e.Shell = job.Request.Shell;
            e.RiskLevel = job.Evaluation.RiskLevel;
            e.PolicyDecision = policyDecision;
            e.ConfirmId = job.ConfirmId;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?> { ["code"] = code, ["message"] = message };
        });
        await SendSafeAsync(denied, _sessionCts.Token).ConfigureAwait(false);
        _visibility.UpdateJob(null, null);
        RemoveActiveJob(job);
    }

    private async Task DenyWithAuditAsync(
        ExecRequest request,
        string sessionId,
        string fullCommand,
        string code,
        string message,
        string riskLevel,
        string policyDecision,
        CancellationToken ct,
        int? effectiveTimeoutMs = null,
        int? effectiveMaxOutputBytes = null)
    {
        string auditId = HostAuditLog.NewAuditId();
        WriteExecRequestedAudit(auditId, request, sessionId, fullCommand, riskLevel, policyDecision,
            effectiveTimeoutMs: effectiveTimeoutMs, effectiveMaxOutputBytes: effectiveMaxOutputBytes);
        await SendDeniedAsync(request, sessionId, fullCommand, auditId, code, message, riskLevel, policyDecision, ct).ConfigureAwait(false);
    }

    private async Task SendDeniedAsync(
        ExecRequest request,
        string sessionId,
        string fullCommand,
        string auditId,
        string code,
        string message,
        string riskLevel,
        string policyDecision,
        CancellationToken ct)
    {
        var denied = new ExecDenied { JobId = request.JobId, Code = code, Message = message, HostAuditId = auditId };
        _audit.Write("exec_denied", e =>
        {
            e.HostAuditId = auditId;
            e.JobId = request.JobId;
            e.SessionId = sessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Requester = request.Requester is null ? null : new Dictionary<string, object?>
            {
                ["agentId"] = request.Requester.AgentId,
                ["agentName"] = request.Requester.AgentName,
                ["runId"] = request.Requester.RunId,
            };
            e.Command = SensitiveDataRedactor.Redact(fullCommand);
            e.CommandSha256 = SensitiveDataRedactor.Sha256Hex(fullCommand);
            e.Cwd = request.Cwd;
            e.Shell = request.Shell;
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
        if (Interlocked.Exchange(ref job.Finalized, 1) != 0)
        {
            return;
        }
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
            e.SessionId = job.SessionId;
            e.PeerDeviceId = _peerDeviceId;
            e.PeerIdentityFingerprint = _peerIdentityFingerprint;
            e.Command = SensitiveDataRedactor.Redact(fullCommand);
            e.CommandSha256 = SensitiveDataRedactor.Sha256Hex(fullCommand);
            e.RiskLevel = job.Evaluation.RiskLevel;
            e.PolicyDecision = job.Evaluation.PolicyDecision;
            e.ConfirmId = job.ConfirmId;
            e.HostVersion = _settings.HostVersion;
            e.PolicyVersion = _settings.PolicyVersion;
            e.Detail = new Dictionary<string, object?> { ["reason"] = reason };
        });
        await SendSafeAsync(exit, _sessionCts.Token).ConfigureAwait(false);
        _visibility.UpdateJob(null, null);
        RemoveActiveJob(job);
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
        _settings.AdminAllowedChanged -= OnAdminAllowedChanged;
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
