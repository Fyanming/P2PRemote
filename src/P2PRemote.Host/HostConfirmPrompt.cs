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
    private readonly Queue<TaskCompletionSource<string?>> _waiters = new();
    private bool _reading;
    private bool _eof;
    private bool _readerStarted;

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

    public async Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct)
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
    /// 单读线程按需读取：只有当存在活动等待者时读线程才调用 ReadLine；取消/超时后若旧读取返回，
    /// 结果投递给当前最新等待者（若无等待者则丢弃），避免遗留阻塞读取吞掉下一次确认输入（NEW-01）。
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
            _waiters.Enqueue(waiter);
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
            if (_waiters.Count > 0 && ReferenceEquals(_waiters.Peek(), waiter))
            {
                _waiters.Dequeue();
            }
            else if (_waiters.Contains(waiter))
            {
                // 极少数并发确认场景：移除指定等待者（Queue 无 Remove，重建保留顺序）
                var kept = new Queue<TaskCompletionSource<string?>>();
                foreach (var w in _waiters)
                {
                    if (!ReferenceEquals(w, waiter))
                    {
                        kept.Enqueue(w);
                    }
                }
                _waiters.Clear();
                foreach (var w in kept)
                {
                    _waiters.Enqueue(w);
                }
            }
        }
        return null;
    }

    private void ReaderLoop()
    {
        while (true)
        {
            lock (_gate)
            {
                while (!_eof && (_waiters.Count == 0 || _reading))
                {
                    Monitor.Wait(_gate);
                }
                if (_eof || _waiters.Count == 0)
                {
                    return;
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
            TaskCompletionSource<string?>? target = null;
            var remaining = new List<TaskCompletionSource<string?>>();
            lock (_gate)
            {
                if (line is null || _eof)
                {
                    _eof = true;
                    remaining.AddRange(_waiters);
                    _waiters.Clear();
                }
                else if (_waiters.Count > 0)
                {
                    target = _waiters.Dequeue();
                }
                _reading = false;
                Monitor.PulseAll(_gate);
            }
            target?.TrySetResult(line);
            foreach (var w in remaining)
            {
                w.TrySetResult(null);
            }
            if (line is null)
            {
                return;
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
