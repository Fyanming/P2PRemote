using System.IO;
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
/// 控制台确认提示（无 WPF UI 时的可见交互实现）：
/// - 普通命令单步：必须显式输入 y/yes 才允许；
/// - 危险命令（riskLevel=dangerous）与管理员命令（riskLevel=admin）两步二次确认（对齐 UI 设计 K4）：
///   第一步 y/yes 进入二次确认，第二步必须显式输入确认词 CONFIRM 才允许；支持 b 返回上一步，倒计时不重置；
/// - 非交互输入（EOF）直接拒绝；超时由调用方取消 → TimedOut。
/// NEW-01：单一后台读线程按需读取 stdin（只在有确认等待者时调用 ReadLine），取消/超时后遗留的读取结果会投递给
/// 当前最新的等待者或丢弃，绝不会出现多个并发 ReadLine 竞争吞掉下一次确认的输入。
/// </summary>
public sealed class ConsoleHostConfirmPrompt : IHostConfirmPrompt
{
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _promptLock = new(1, 1);
    private TaskCompletionSource<string?>? _activeWaiter;
    private bool _reading;
    private bool _eof;
    private bool _readerStarted;

    public ConsoleHostConfirmPrompt(TextReader? input = null, TextWriter? output = null)
    {
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
    }

    public Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct) =>
        RunSerializedAsync(() => RequestConfirmationCoreAsync(request, ct), ct);

    public Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct) =>
        RunSerializedAsync(() => RequestAdminModeConfirmationCoreAsync(request, ct), ct);

    private async Task<HostConfirmDecision> RunSerializedAsync(Func<Task<HostConfirmDecision>> action, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            await _promptLock.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return HostConfirmDecision.TimedOut;
        }
        finally
        {
            if (acquired)
            {
                _promptLock.Release();
            }
        }
    }

    private async Task<HostConfirmDecision> RequestConfirmationCoreAsync(HostConfirmRequest request, CancellationToken ct)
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

        bool needsSecondStep = string.Equals(request.RiskLevel, Channel4RiskLevels.Dangerous, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(request.RiskLevel, Channel4RiskLevels.Admin, StringComparison.OrdinalIgnoreCase);
        if (!needsSecondStep)
        {
            _output.Write("允许执行？输入 y 确认，其他任意输入/回车拒绝: ");
            _output.Flush();
            string? line = await ReadLineCancellableAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return HostConfirmDecision.TimedOut;
            }
            return IsYes(line) ? HostConfirmDecision.Allowed : HostConfirmDecision.Rejected;
        }

        bool isAdmin = string.Equals(request.RiskLevel, Channel4RiskLevels.Admin, StringComparison.OrdinalIgnoreCase);
        string kind = isAdmin ? "管理员命令" : "危险命令";
        // 两步二次确认（K4）：同一倒计时令牌贯穿两步，切换步骤不重置；b 返回上一步
        while (true)
        {
            _output.WriteLine($"步骤 ①/② 阅读风险：即将执行{kind}（{TerminalSanitizer.SanitizeForDisplay(request.RiskLevel)}）。");
            _output.Write($"允许一次…？输入 y 继续进入二次确认，其他任意输入/回车拒绝: ");
            _output.Flush();
            string? step1 = await ReadLineCancellableAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return HostConfirmDecision.TimedOut;
            }
            if (!IsYes(step1))
            {
                return HostConfirmDecision.Rejected;
            }

            _output.WriteLine("步骤 ②/② 这是二次确认：请再次确认你已阅读完整命令与路径。确认后仍只允许本次这一条命令。");
            _output.WriteLine($"[ ] 我已核对完整命令与路径，确认执行{kind}");
            _output.Write($"输入 CONFIRM 确认执行{kind}（b 返回上一步，其他任意输入/回车拒绝）: ");
            _output.Flush();
            string? step2 = await ReadLineCancellableAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return HostConfirmDecision.TimedOut;
            }
            string answer = (step2 ?? string.Empty).Trim();
            if (string.Equals(answer, "b", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(answer, "back", StringComparison.OrdinalIgnoreCase))
            {
                _output.WriteLine("已返回上一步（倒计时不重置）");
                continue;
            }
            return string.Equals(answer, "CONFIRM", StringComparison.OrdinalIgnoreCase)
                ? HostConfirmDecision.Allowed
                : HostConfirmDecision.Rejected;
        }
    }

    private async Task<HostConfirmDecision> RequestAdminModeConfirmationCoreAsync(HostAdminConfirmRequest request, CancellationToken ct)
    {
        _output.WriteLine("================ P2PRemote 被控端管理员模式请求 ================");
        _output.WriteLine($"来源设备: {TerminalSanitizer.SanitizeForDisplay(request.PeerDeviceId)}");
        _output.WriteLine($"原因(自报): {TerminalSanitizer.SanitizeForDisplay(request.Reason)}");
        _output.WriteLine("管理员模式仅当前会话有效，每条管理员命令仍需逐条确认；默认拒绝。");
        _output.Write("允许开启管理员模式？输入 y 确认，其他任意输入/回车拒绝: ");
        _output.Flush();
        string? line = await ReadLineCancellableAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return HostConfirmDecision.TimedOut;
        }
        return IsYes(line) ? HostConfirmDecision.Allowed : HostConfirmDecision.Rejected;
    }

    private static bool IsYes(string? line)
    {
        string text = (line ?? string.Empty).Trim();
        return string.Equals(text, "y", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// P1-03：读取与 waiter 强绑定。同一时刻仅一个活动 waiter（外层信号量已串行化）；
    /// 若读取返回时该 waiter 已取消或已被替换，则该行直接丢弃，绝不投递给后来入队的 waiter，
    /// 防止取消/超时后的遗留输入批准下一条命令。
    /// </summary>
    private Task<string?> ReadLineCancellableAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromResult<string?>(null);
        }
        TaskCompletionSource<string?> waiter;
        lock (_gate)
        {
            if (_eof)
            {
                return Task.FromResult<string?>(null);
            }
            waiter = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeWaiter = waiter;
            if (!_readerStarted)
            {
                _readerStarted = true;
                var thread = new Thread(ReaderLoop)
                {
                    IsBackground = true,
                    Name = "p2prm-confirm-stdin-reader",
                };
                thread.Start();
            }
            Monitor.PulseAll(_gate);
        }
        return AwaitWithCancellationAsync(waiter, ct);
    }

    private async Task<string?> AwaitWithCancellationAsync(TaskCompletionSource<string?> waiter, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
        {
            return await waiter.Task.ConfigureAwait(false);
        }
        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => cancelTcs.TrySetResult(true));
        Task winner = await Task.WhenAny(waiter.Task, cancelTcs.Task).ConfigureAwait(false);
        if (winner == waiter.Task)
        {
            return await waiter.Task.ConfigureAwait(false);
        }
        lock (_gate)
        {
            if (ReferenceEquals(_activeWaiter, waiter))
            {
                _activeWaiter = null;
            }
        }
        return null;
    }

    private void ReaderLoop()
    {
        while (true)
        {
            TaskCompletionSource<string?>? target;
            lock (_gate)
            {
                while (!_eof && (_activeWaiter is null || _reading))
                {
                    Monitor.Wait(_gate);
                }
                if (_eof)
                {
                    return;
                }
                target = _activeWaiter;
                if (target is null)
                {
                    continue;
                }
                _reading = true;
            }
            string? line;
            try
            {
                line = _input.ReadLine();
            }
            catch (ObjectDisposedException)
            {
                line = null;
            }
            catch (IOException)
            {
                line = null;
            }
            bool deliver = false;
            TaskCompletionSource<string?>? eofWaiter = null;
            lock (_gate)
            {
                _reading = false;
                if (line is null)
                {
                    _eof = true;
                    eofWaiter = _activeWaiter;
                    _activeWaiter = null;
                }
                else if (ReferenceEquals(_activeWaiter, target))
                {
                    // 仅投递给发起本次读取的 waiter；若已取消/被替换则丢弃该行
                    _activeWaiter = null;
                    deliver = true;
                }
                Monitor.PulseAll(_gate);
            }
            if (line is null)
            {
                eofWaiter?.TrySetResult(null);
                return;
            }
            if (deliver)
            {
                target.TrySetResult(line);
            }
        }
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
