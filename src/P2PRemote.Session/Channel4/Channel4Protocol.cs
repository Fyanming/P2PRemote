using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Channel4;

/// <summary>信道 4（Terminal / AgentExec）协议常量（AGENT_OPERATION_ARCH.md §5.2）。</summary>
public static class Channel4Protocol
{
    public const int ProtocolVersion = 1;
    public const string ShellPowerShell = "powershell";
    public const string ShellCmd = "cmd";
    public const int MaxMessageBytes = 64 * 1024;
    public const int MaxOutputChunkBytes = 32 * 1024;
    public const string EncodingUtf8 = "utf-8";
    public const string EncodingBase64 = "base64";

    public const string TypeAgentHello = "agent_hello";
    public const string TypeExecRequest = "exec_request";
    public const string TypeExecWaitingConfirm = "exec_waiting_confirm";
    public const string TypeExecAccepted = "exec_accepted";
    public const string TypeExecOutput = "exec_output";
    public const string TypeExecExit = "exec_exit";
    public const string TypeExecDenied = "exec_denied";
    public const string TypeExecCancel = "exec_cancel";
    public const string TypeJobStatusQuery = "job_status_query";
    public const string TypeJobStatus = "job_status";
    public const string TypeAdminModeRequest = "admin_mode_request";
    public const string TypeAdminModeResult = "admin_mode_result";
    public const string TypeAgentError = "agent_error";

    // 预留：远程终端复用信道 4（MVP 不实现）
    public const string TypePtyOpen = "pty_open";
    public const string TypePtyInput = "pty_input";
    public const string TypePtyOutput = "pty_output";
    public const string TypePtyResize = "pty_resize";
    public const string TypePtyClose = "pty_close";
}

public static class Channel4ErrorCodes
{
    public const string PolicyDenied = "POLICY_DENIED";
    public const string UserRejected = "USER_REJECTED";
    public const string ConfirmTimeout = "CONFIRM_TIMEOUT";
    public const string AdminRequired = "ADMIN_REQUIRED";
    public const string Unsupported = "UNSUPPORTED";
    public const string Busy = "BUSY";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string InternalError = "INTERNAL_ERROR";
    public const string CrossAccountNotAllowed = "CROSS_ACCOUNT_NOT_ALLOWED";
    public const string PeerE2eUnavailable = "PEER_E2E_UNAVAILABLE";
}

public static class Channel4JobStates
{
    public const string Queued = "queued";
    public const string WaitingConfirm = "waiting_confirm";
    public const string Running = "running";
    public const string Exited = "exited";
    public const string Cancelled = "cancelled";
    public const string Timeout = "timeout";
    public const string Failed = "failed";
    public const string Denied = "denied";
    public const string Unknown = "unknown";

    public static bool IsTerminal(string? state) => state is Exited or Cancelled or Timeout or Failed or Denied;
}

public static class Channel4RiskLevels
{
    public const string Normal = "normal";
    public const string Dangerous = "dangerous";
    public const string Admin = "admin";
}

public abstract class Channel4Message
{
    [JsonIgnore]
    public abstract string Type { get; }

    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = Channel4Protocol.ProtocolVersion;

    [JsonPropertyName("type")]
    public string WireType => Type;
}

public sealed class AgentHello : Channel4Message
{
    public override string Type => Channel4Protocol.TypeAgentHello;

    [JsonPropertyName("hostId")] public string HostId { get; set; } = string.Empty;
    [JsonPropertyName("os")] public string Os { get; set; } = "windows";
    [JsonPropertyName("shells")] public string[] Shells { get; set; } = [Channel4Protocol.ShellPowerShell, Channel4Protocol.ShellCmd];
    [JsonPropertyName("policyVersion")] public int PolicyVersion { get; set; }
    [JsonPropertyName("capabilities")] public AgentCapabilities Capabilities { get; set; } = new();
    [JsonPropertyName("policy")] public AgentPolicyInfo Policy { get; set; } = new();
}

public sealed class AgentCapabilities
{
    [JsonPropertyName("exec")] public bool Exec { get; set; }
    [JsonPropertyName("pty")] public bool Pty { get; set; }
    [JsonPropertyName("adminAllowed")] public bool AdminAllowed { get; set; }
    [JsonPropertyName("requirePerCommandConfirm")] public bool RequirePerCommandConfirm { get; set; } = true;
    [JsonPropertyName("unattendedAllowed")] public bool UnattendedAllowed { get; set; }
    [JsonPropertyName("maxConcurrentJobs")] public int MaxConcurrentJobs { get; set; } = 1;
    [JsonPropertyName("maxOutputBytes")] public int MaxOutputBytes { get; set; } = 1024 * 1024;
    [JsonPropertyName("maxTimeoutMs")] public int MaxTimeoutMs { get; set; } = 300_000;
    /// <summary>Host 进程令牌是否已提权（Windows TokenElevation / 管理员），供控制端与审计核对执行权限。</summary>
    [JsonPropertyName("elevated")] public bool Elevated { get; set; }
    /// <summary>Host 是否处于降权执行模式（普通命令以受限令牌运行）。</summary>
    [JsonPropertyName("restrictedToken")] public bool RestrictedToken { get; set; }
}

public sealed class AgentPolicyInfo
{
    [JsonPropertyName("agentEnabled")] public bool AgentEnabled { get; set; }
}

public sealed class ExecRequester
{
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [JsonPropertyName("agentName")] public string? AgentName { get; set; }
    [JsonPropertyName("runId")] public string? RunId { get; set; }
}

public sealed class ExecRequest : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecRequest;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    /// <summary>控制端逻辑会话 ID（用于跨端审计关联与 Host 幂等作用域，避免 Host 连接级 session 不同导致无法对账）。</summary>
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
    [JsonPropertyName("idempotencyKey")] public string? IdempotencyKey { get; set; }
    [JsonPropertyName("shell")] public string Shell { get; set; } = Channel4Protocol.ShellPowerShell;
    [JsonPropertyName("command")] public string Command { get; set; } = string.Empty;
    [JsonPropertyName("args")] public string[]? Args { get; set; }
    [JsonPropertyName("cwd")] public string? Cwd { get; set; }
    [JsonPropertyName("timeoutMs")] public int TimeoutMs { get; set; } = 60_000;
    [JsonPropertyName("maxOutputBytes")] public int? MaxOutputBytes { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("requester")] public ExecRequester? Requester { get; set; }
}

public sealed class ExecWaitingConfirm : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecWaitingConfirm;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("confirmId")] public string ConfirmId { get; set; } = string.Empty;
    [JsonPropertyName("riskLevel")] public string RiskLevel { get; set; } = Channel4RiskLevels.Normal;
    [JsonPropertyName("summary")] public string Summary { get; set; } = string.Empty;
    [JsonPropertyName("expiresAt")] public string ExpiresAt { get; set; } = string.Empty;
}

public sealed class ExecAccepted : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecAccepted;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = Channel4JobStates.Running;
    [JsonPropertyName("startedAt")] public string? StartedAt { get; set; }
}

public sealed class ExecOutput : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecOutput;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("stream")] public string Stream { get; set; } = "stdout";
    [JsonPropertyName("encoding")] public string Encoding { get; set; } = Channel4Protocol.EncodingUtf8;
    [JsonPropertyName("offset")] public long Offset { get; set; }
    [JsonPropertyName("data")] public string Data { get; set; } = string.Empty;
}

public sealed class ExecExit : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecExit;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = Channel4JobStates.Exited;
    [JsonPropertyName("exitCode")] public int? ExitCode { get; set; }
    [JsonPropertyName("signal")] public string? Signal { get; set; }
    [JsonPropertyName("startedAt")] public string StartedAt { get; set; } = string.Empty;
    [JsonPropertyName("finishedAt")] public string FinishedAt { get; set; } = string.Empty;
    [JsonPropertyName("durationMs")] public long DurationMs { get; set; }
    [JsonPropertyName("outputBytes")] public long OutputBytes { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
    [JsonPropertyName("hostAuditId")] public string HostAuditId { get; set; } = string.Empty;
    [JsonPropertyName("policyDecision")] public string PolicyDecision { get; set; } = "allowed";
}

public sealed class ExecDenied : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecDenied;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("code")] public string Code { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("hostAuditId")] public string HostAuditId { get; set; } = string.Empty;
}

public sealed class ExecCancel : Channel4Message
{
    public override string Type => Channel4Protocol.TypeExecCancel;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class JobStatusQuery : Channel4Message
{
    public override string Type => Channel4Protocol.TypeJobStatusQuery;

    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("idempotencyKey")] public string? IdempotencyKey { get; set; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
}

public sealed class JobStatus : Channel4Message
{
    public override string Type => Channel4Protocol.TypeJobStatus;

    [JsonPropertyName("jobId")] public string JobId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = Channel4JobStates.Unknown;
    [JsonPropertyName("startedAt")] public string? StartedAt { get; set; }
    [JsonPropertyName("exitCode")] public int? ExitCode { get; set; }
    [JsonPropertyName("lastOutputSeq")] public long? LastOutputSeq { get; set; }
    [JsonPropertyName("hostAuditId")] public string? HostAuditId { get; set; }
}

public sealed class AdminModeRequest : Channel4Message
{
    public override string Type => Channel4Protocol.TypeAdminModeRequest;

    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class AdminModeResult : Channel4Message
{
    public override string Type => Channel4Protocol.TypeAdminModeResult;

    [JsonPropertyName("state")] public string State { get; set; } = "denied";
    [JsonPropertyName("expiresAt")] public string? ExpiresAt { get; set; }
}

public sealed class AgentError : Channel4Message
{
    public override string Type => Channel4Protocol.TypeAgentError;

    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("code")] public string Code { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

public static class Channel4Codec
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
    };

    public static byte[] Serialize(Channel4Message message)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), JsonOptions);
        if (bytes.Length > Channel4Protocol.MaxMessageBytes)
        {
            throw new Channel4ProtocolException($"信道 4 消息超过 {Channel4Protocol.MaxMessageBytes} 字节");
        }
        return bytes;
    }

    public static string SerializeToString(Channel4Message message) =>
        Encoding.UTF8.GetString(Serialize(message));

    public static bool TryDeserialize(
        ReadOnlySpan<byte> data,
        out Channel4Message? message,
        out string? error)
    {
        message = null;
        error = null;
        if (data.Length > Channel4Protocol.MaxMessageBytes)
        {
            error = "消息超过大小限制";
            return false;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data.ToArray());
        }
        catch (JsonException)
        {
            error = "消息不是合法 JSON";
            return false;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "消息必须为 JSON 对象";
                return false;
            }
            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                error = "缺少 type";
                return false;
            }
            string type = typeEl.GetString() ?? string.Empty;
            if (!root.TryGetProperty("protocolVersion", out var pvEl) ||
                !pvEl.TryGetInt32(out int pv) || pv != Channel4Protocol.ProtocolVersion)
            {
                error = "UNSUPPORTED_PROTOCOL_VERSION";
                return false;
            }
            try
            {
                message = type switch
                {
                    Channel4Protocol.TypeAgentHello => JsonSerializer.Deserialize<AgentHello>(data, JsonOptions),
                    Channel4Protocol.TypeExecRequest => JsonSerializer.Deserialize<ExecRequest>(data, JsonOptions),
                    Channel4Protocol.TypeExecWaitingConfirm => JsonSerializer.Deserialize<ExecWaitingConfirm>(data, JsonOptions),
                    Channel4Protocol.TypeExecAccepted => JsonSerializer.Deserialize<ExecAccepted>(data, JsonOptions),
                    Channel4Protocol.TypeExecOutput => JsonSerializer.Deserialize<ExecOutput>(data, JsonOptions),
                    Channel4Protocol.TypeExecExit => JsonSerializer.Deserialize<ExecExit>(data, JsonOptions),
                    Channel4Protocol.TypeExecDenied => JsonSerializer.Deserialize<ExecDenied>(data, JsonOptions),
                    Channel4Protocol.TypeExecCancel => JsonSerializer.Deserialize<ExecCancel>(data, JsonOptions),
                    Channel4Protocol.TypeJobStatusQuery => JsonSerializer.Deserialize<JobStatusQuery>(data, JsonOptions),
                    Channel4Protocol.TypeJobStatus => JsonSerializer.Deserialize<JobStatus>(data, JsonOptions),
                    Channel4Protocol.TypeAdminModeRequest => JsonSerializer.Deserialize<AdminModeRequest>(data, JsonOptions),
                    Channel4Protocol.TypeAdminModeResult => JsonSerializer.Deserialize<AdminModeResult>(data, JsonOptions),
                    Channel4Protocol.TypeAgentError => JsonSerializer.Deserialize<AgentError>(data, JsonOptions),
                    _ => null,
                };
            }
            catch (JsonException ex)
            {
                error = $"字段格式错误: {ex.Message}";
                return false;
            }
            if (message is null)
            {
                error = "UNSUPPORTED_TYPE";
                return false;
            }
            return true;
        }
    }
}

public sealed class Channel4ProtocolException : Exception
{
    public Channel4ProtocolException(string message) : base(message)
    {
    }
}
