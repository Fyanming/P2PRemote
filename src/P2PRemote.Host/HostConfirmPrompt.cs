using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;

namespace P2PRemote.Host;

public sealed record HostConfirmRequest(
    string ConfirmId,
    string JobId,
    string SessionId,
    string Shell,
    string Command,
    string[]? Args,
    string? Cwd,
    string? Reason,
    ExecRequester? Requester,
    string RiskLevel,
    string Summary,
    string PeerDeviceId,
    DateTimeOffset ExpiresAt);

public sealed record HostAdminConfirmRequest(
    string SessionId,
    string PeerDeviceId,
    string? Reason,
    DateTimeOffset ExpiresAt);

public enum HostConfirmDecision
{
    Allowed,
    Rejected,
    TimedOut,
}

/// <summary>
/// 被控端本机逐条确认接口（默认拒绝/超时拒绝；关闭/失焦不视为允许）。
/// WPF 确认弹窗（HostConfirmUI）后续接入；MVP 提供控制台/脚本化实现。
/// </summary>
public interface IHostConfirmPrompt
{
    Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct);

    Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct);
}

/// <summary>
/// 控制台确认提示（无 WPF UI 时的可见交互实现）：必须显式输入 y/yes 才允许；
/// 非交互输入（EOF）直接拒绝；超时由调用方取消 → TimedOut。
/// </summary>
public sealed class ConsoleHostConfirmPrompt : IHostConfirmPrompt
{
    private readonly TextReader _input;
    private readonly TextWriter _output;

    public ConsoleHostConfirmPrompt(TextReader? input = null, TextWriter? output = null)
    {
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
    }

    public async Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct)
    {
        // 确认提示展示完整命令/参数（不脱敏），但所有不可信文本经控制字符转义，防终端伪造/ANSI 注入（DEF-14）
        _output.WriteLine("================ P2PRemote 被控端命令确认 ================");
        _output.WriteLine($"来源设备: {TerminalSanitizer.SanitizeForDisplay(request.PeerDeviceId)}");
        _output.WriteLine($"Shell: {TerminalSanitizer.SanitizeForDisplay(request.Shell)}  " +
                          $"Cwd: {TerminalSanitizer.SanitizeForDisplay(request.Cwd ?? "(默认)")}  风险: {TerminalSanitizer.SanitizeForDisplay(request.RiskLevel)}");
        _output.WriteLine($"命令: {TerminalSanitizer.SanitizeForDisplay(request.Command)}");
        if (request.Args is { Length: > 0 })
        {
            _output.WriteLine($"参数: {string.Join(' ', request.Args.Select(TerminalSanitizer.SanitizeForDisplay))}");
        }
        if (!string.IsNullOrEmpty(request.Reason))
        {
            _output.WriteLine($"原因(自报): {TerminalSanitizer.SanitizeForDisplay(request.Reason)}");
        }
        if (!string.IsNullOrEmpty(request.Requester?.AgentName) || !string.IsNullOrEmpty(request.Requester?.AgentId))
        {
            _output.WriteLine($"调用方(自报): agentId={TerminalSanitizer.SanitizeForDisplay(request.Requester?.AgentId)} " +
                              $"agentName={TerminalSanitizer.SanitizeForDisplay(request.Requester?.AgentName)}");
        }
        _output.WriteLine($"确认倒计时至: {request.ExpiresAt:HH:mm:ss}（默认拒绝；超时拒绝）");
        _output.Write("允许执行？输入 y 确认，其他任意输入/回车拒绝: ");
        _output.Flush();
        string? line = await ReadLineCancellableAsync(_input, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return HostConfirmDecision.TimedOut;
        }
        return string.Equals(line?.Trim(), "y", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(line?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
            ? HostConfirmDecision.Allowed
            : HostConfirmDecision.Rejected;
    }

    public async Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct)
    {
        _output.WriteLine("================ P2PRemote 被控端管理员模式请求 ================");
        _output.WriteLine($"来源设备: {TerminalSanitizer.SanitizeForDisplay(request.PeerDeviceId)}");
        _output.WriteLine($"原因(自报): {TerminalSanitizer.SanitizeForDisplay(request.Reason)}");
        _output.WriteLine("管理员模式仅当前会话有效，每条管理员命令仍需逐条确认；默认拒绝。");
        _output.Write("允许开启管理员模式？输入 y 确认，其他任意输入/回车拒绝: ");
        _output.Flush();
        string? line = await ReadLineCancellableAsync(_input, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return HostConfirmDecision.TimedOut;
        }
        return string.Equals(line?.Trim(), "y", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(line?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
            ? HostConfirmDecision.Allowed
            : HostConfirmDecision.Rejected;
    }

    private static async Task<string?> ReadLineCancellableAsync(TextReader input, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return null;
        }
        Task<string?> readTask = Task.Run(() =>
        {
            try
            {
                return input.ReadLine();
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        });
        Task cancelTask = Task.Delay(Timeout.Infinite, ct);
        Task winner = await Task.WhenAny(readTask, cancelTask).ConfigureAwait(false);
        if (winner == readTask)
        {
            try
            {
                return await readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
        }
        // 已取消/超时：不等待阻塞中的 stdin 读取，立即返回（调用方按取消处理）
        return null;
    }
}

/// <summary>脚本化/测试确认提示（同时可用于自动化验收）：默认拒绝，仅显式策略允许时放行。</summary>
public sealed class ScriptedHostConfirmPrompt : IHostConfirmPrompt
{
    private readonly Func<HostConfirmRequest, CancellationToken, Task<HostConfirmDecision>> _onCommand;
    private readonly Func<HostAdminConfirmRequest, CancellationToken, Task<HostConfirmDecision>> _onAdmin;

    public ScriptedHostConfirmPrompt(
        Func<HostConfirmRequest, CancellationToken, Task<HostConfirmDecision>>? onCommand = null,
        Func<HostAdminConfirmRequest, CancellationToken, Task<HostConfirmDecision>>? onAdmin = null)
    {
        _onCommand = onCommand ?? ((_, _) => Task.FromResult(HostConfirmDecision.Rejected));
        _onAdmin = onAdmin ?? ((_, _) => Task.FromResult(HostConfirmDecision.Rejected));
    }

    public static ScriptedHostConfirmPrompt AllowAll { get; } = new(
        (_, _) => Task.FromResult(HostConfirmDecision.Allowed),
        (_, _) => Task.FromResult(HostConfirmDecision.Allowed));

    public static ScriptedHostConfirmPrompt RejectAll { get; } = new();

    public Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct) =>
        _onCommand(request, ct);

    public Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct) =>
        _onAdmin(request, ct);
}
