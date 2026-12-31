namespace P2PRemote.Session.Shell;

/// <summary>信道 4（远程命令行）限额。</summary>
public static class ShellLimits
{
    /// <summary>单条 stdout/stderr 消息负载上限（单包 ≤64 KiB）。</summary>
    public const int MaxChunkBytes = 64 * 1024;

    /// <summary>单条 stdin 消息负载上限（控制端输入行）。</summary>
    public const int MaxStdinChunkBytes = 64 * 1024;

    /// <summary>被控端待发输出累计上限：超过即丢弃并回报 error（防刷屏/内存失控）。</summary>
    public const int MaxPendingOutputBytes = 8 * 1024 * 1024;

    /// <summary>控制端等待 shell_opened 超时。</summary>
    public const int OpenTimeoutMs = 10_000;

    /// <summary>resize 合法范围（列/行）。</summary>
    public const int MinCols = 2;
    public const int MaxCols = 1000;
    public const int MinRows = 2;
    public const int MaxRows = 500;
}

/// <summary>被控端 shell 准入策略（对齐剪贴板 Off/Ask/Allow；Auto 在 HostAgent 解析为同账号 Allow / 跨账号 Ask）。</summary>
public enum ShellPolicy
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

public sealed class ShellHostOptions
{
    /// <summary>会话级总开关；false 时 ShellHost 仍可创建但拒绝 shell_open（errorCode=shell_disabled）。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>准入策略；Ask 需 Approval 回调，无回调时拒绝（approval_required）。</summary>
    public ShellPolicy Policy { get; init; } = ShellPolicy.Off;

    /// <summary>Windows shell 种类：powershell（默认）/ cmd；非 Windows 固定 /bin/sh。</summary>
    public string ShellKind { get; init; } = "powershell";

    /// <summary>shell 起始工作目录；为空时使用当前登录用户 Profile。</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>子进程输出解码编码名；为空时默认 UTF-8（启动时向 shell 注入切换 UTF-8 的初始化行）。</summary>
    public string? EncodingName { get; init; }

    /// <summary>Ask 策略的本机确认回调；null 视为拒绝。</summary>
    public Func<Task<bool>>? Approval { get; init; }
}

public sealed class ShellClientOptions
{
    /// <summary>控制端输出累计缓冲上限（UI 防刷屏），超出从头截断。</summary>
    public int MaxUiBufferBytes { get; init; } = 1024 * 1024;
}

/// <summary>shell_open 回执。</summary>
public sealed record ShellOpenResult
{
    public bool Ok { get; init; }
    public string? Shell { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
}

public sealed class ShellException : Exception
{
    public ShellException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
