using P2PRemote.Agent;

namespace P2PRemote.AgentCli;

/// <summary>
/// CLI Harness 首次接入审批处理器（prompt / auto / deny）。
/// 生命周期与 runner/控制端命令一致：调用方需在 controller 整个运行期间持有本实例，
/// 不能放在局部 using 块内提前 Dispose（BLK-01：否则 SemaphoreSlim 被释放，异步审批回调抛 ObjectDisposedException 并被门控吞掉）。
/// </summary>
public sealed class CliHarnessApprovalHandler : IDisposable
{
    private readonly AgentHarnessGate _gate;
    private readonly string _mode;
    private readonly string[] _allowed;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly SemaphoreSlim _promptLock = new(1, 1);
    private int _disposed;

    public CliHarnessApprovalHandler(
        AgentHarnessGate gate,
        string mode,
        IEnumerable<string> allowedDeviceIds,
        TextReader? input = null,
        TextWriter? output = null)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _mode = (mode ?? "prompt").Trim().ToLowerInvariant();
        _allowed = allowedDeviceIds.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal).ToArray();
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
        _gate.ApprovalRequired += OnApprovalRequired;
    }

    public int ApprovedCount { get; private set; }
    public int DeniedCount { get; private set; }

    private void OnApprovalRequired(HarnessApprovalRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        _promptLock.Wait();
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            // 首次接入授权（UI §5.6）：生产由 WPF 弹窗确认；CLI 支持 prompt（默认控制台）/ auto（自动化测试）/ deny
            _output.WriteLine($"[controller] HARNESS_APPROVAL_REQUIRED 进程={request.Process.ProcessName} pid={request.Process.Pid} path={request.Process.ExecutablePath} tokenFp={HarnessFingerprint.ShortTokenFingerprint(request.TokenFingerprint)}");
            bool approve = false;
            if (_mode == "auto")
            {
                approve = true;
            }
            else if (_mode == "prompt")
            {
                _output.Write($"允许该 Harness 接入？允许设备=[{string.Join(",", _allowed)}] 输入 y 允许，其他拒绝: ");
                _output.Flush();
                try
                {
                    string? line = _input.ReadLine();
                    approve = string.Equals(line?.Trim(), "y", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(line?.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    approve = false;
                }
            }
            if (approve)
            {
                HarnessAuthorization? auth = _gate.Approve(request, _allowed);
                ApprovedCount++;
                _output.WriteLine(auth is null
                    ? "[controller] 授权请求已过期（Token 已轮换），未写入授权"
                    : "[controller] 已允许 Harness 接入");
            }
            else
            {
                _gate.Deny(request, "cli_rejected");
                DeniedCount++;
                _output.WriteLine("[controller] 已拒绝本次 Harness 接入（冷却后可重新触发审批，Harness 持续收到 403 HARNESS_APPROVAL_REQUIRED）");
            }
            _output.Flush();
        }
        finally
        {
            _promptLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _gate.ApprovalRequired -= OnApprovalRequired;
        // 不主动 Dispose _promptLock：审批回调可能仍在执行中（异步 Task.Run），等待其自然结束即可。
    }
}
