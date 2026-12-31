using P2PRemote.Session.Diagnostics;

namespace P2PRemote.Session;

/// <summary>带独立预算与错误码的连接超时：用于区分 ARQ 握手（5s）、中继信令（10s）、LAN 应答（5s）等阶段。</summary>
public sealed class ConnectionTimeoutException : TimeoutException
{
    public ConnectionTimeoutException(string code, ConnectionPath path, int budgetMs, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Path = path;
        BudgetMs = budgetMs;
    }

    public string Code { get; }

    public ConnectionPath Path { get; }

    public int BudgetMs { get; }
}

/// <summary>中继被禁用（RelayEnabled=false）且打洞直连失败时抛出：明确失败原因，不再回退中继。</summary>
public sealed class RelayDisabledException : InvalidOperationException
{
    public RelayDisabledException(string message) : base(message)
    {
    }

    /// <summary>错误码：RELAY_DISABLED。</summary>
    public const string Code = "RELAY_DISABLED";
}

/// <summary>被控端经控制信道 error 消息回传的明确错误（如 approval_timeout / approval_denied）。</summary>
public sealed class HostErrorException : InvalidOperationException
{
    public HostErrorException(string? code, string message, bool retryable = false)
        : base(message)
    {
        Code = code;
        Retryable = retryable;
    }

    public string? Code { get; }

    public bool Retryable { get; }
}
