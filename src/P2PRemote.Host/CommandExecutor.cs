using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using P2PRemote.Session.Channel4;

namespace P2PRemote.Host;

public enum ExecOutputStream
{
    Stdout,
    Stderr,
}

public sealed record ExecOutputChunk(ExecOutputStream Stream, ReadOnlyMemory<byte> Data);

public sealed class ExecProcessSpec
{
    public required string JobId { get; init; }
    public required string Shell { get; init; }
    public required string Command { get; init; }
    public string[]? Args { get; init; }
    public string? Cwd { get; init; }
    public required string FullCommandText { get; init; }
}

public enum ExecStopKind
{
    None,
    Cancelled,
    Timeout,
}

public sealed class ExecProcessResult
{
    public int? ExitCode { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; init; }
    public ExecStopKind StopKind { get; init; }
    public string? StartError { get; init; }
    public long OutputBytesPumped { get; init; }
    public bool Truncated { get; init; }
}

/// <summary>
/// 被控端命令执行器（§3.1 / §5.3）：唯一执行点；默认以 Host 当前令牌非提权运行，
/// 不解析自然语言、不接模型；Windows 使用 PowerShell/cmd，进程树可终止，流式回传 stdout/stderr。
/// </summary>
public interface ICommandExecutor
{
    Task<ExecProcessResult> ExecuteAsync(
        ExecProcessSpec spec,
        int timeoutMs,
        int maxOutputBytes,
        Func<ExecOutputChunk, Task> onOutput,
        Action<IProcessControl> onStarted,
        CancellationToken sessionCt);
}

/// <summary>运行中进程控制：先优雅停止（best-effort Ctrl+C/CTRL_BREAK），宽限期后强杀进程树。</summary>
public interface IProcessControl
{
    int ProcessId { get; }
    void RequestGracefulStop();
    void KillTree();
}

/// <summary>
/// 基于 System.Diagnostics.Process 的执行器。Windows 默认按 shell 构造 powershell.exe / cmd.exe 命令行；
/// 测试可注入 startInfoFactory（如在 Linux 上用 /bin/sh 验证流式输出、超时、取消、进程树终止逻辑）。
/// 说明：不自动提权（UAC 隔离）；管理员模式仅做策略门控，实际权限取决于 Host 进程自身令牌。
/// </summary>
public sealed class SystemProcessExecutor : ICommandExecutor
{
    private readonly Func<ExecProcessSpec, ProcessStartInfo> _startInfoFactory;
    private readonly Action<string>? _log;
    private readonly int _cancelGraceMs;

    public SystemProcessExecutor(
        Func<ExecProcessSpec, ProcessStartInfo>? startInfoFactory = null,
        Action<string>? log = null,
        int cancelGraceMs = 3000)
    {
        _startInfoFactory = startInfoFactory ?? CreateDefaultStartInfo;
        _log = log;
        _cancelGraceMs = cancelGraceMs;
    }

    public static ProcessStartInfo CreateDefaultStartInfo(ExecProcessSpec spec)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("被控端仅支持 Windows（PowerShell/cmd）");
        }
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(spec.Cwd)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : spec.Cwd!,
        };
        if (spec.Shell == Channel4Protocol.ShellPowerShell)
        {
            psi.FileName = "powershell.exe";
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(spec.FullCommandText);
        }
        else if (spec.Shell == Channel4Protocol.ShellCmd)
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(spec.FullCommandText);
        }
        else
        {
            throw new NotSupportedException($"不支持的 shell: {spec.Shell}");
        }
        return psi;
    }

    public async Task<ExecProcessResult> ExecuteAsync(
        ExecProcessSpec spec,
        int timeoutMs,
        int maxOutputBytes,
        Func<ExecOutputChunk, Task> onOutput,
        Action<IProcessControl> onStarted,
        CancellationToken sessionCt)
    {
        ProcessStartInfo psi;
        try
        {
            psi = _startInfoFactory(spec);
        }
        catch (Exception ex)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult { StartedAt = now, FinishedAt = now, StartError = ex.Message };
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        try
        {
            if (!process.Start())
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                return new ExecProcessResult { StartedAt = startedAt, FinishedAt = now, StartError = "进程启动失败" };
            }
        }
        catch (Exception ex)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult { StartedAt = startedAt, FinishedAt = now, StartError = ex.Message };
        }

        var control = new ProcessControl(process, _log);
        onStarted(control);

        using var outputCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        var pump = new OutputPump(maxOutputBytes, onOutput, outputCts.Token);
        Task stdoutPump = PumpStreamAsync(process.StandardOutput.BaseStream, ExecOutputStream.Stdout, pump, outputCts.Token);
        Task stderrPump = PumpStreamAsync(process.StandardError.BaseStream, ExecOutputStream.Stderr, pump, outputCts.Token);

        ExecStopKind stopKind = ExecStopKind.None;
        Task exitTask = process.WaitForExitAsync(CancellationToken.None);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        timeoutCts.CancelAfter(Math.Max(1, timeoutMs));
        try
        {
            var winner = await Task.WhenAny(exitTask, Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (winner != exitTask)
            {
                // 区分超时与会话取消
                if (sessionCt.IsCancellationRequested)
                {
                    stopKind = ExecStopKind.Cancelled;
                }
                else
                {
                    stopKind = ExecStopKind.Timeout;
                }
                await StopProcessAsync(control, process, exitTask, forceImmediate: stopKind == ExecStopKind.Timeout).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            stopKind = ExecStopKind.Cancelled;
            await StopProcessAsync(control, process, exitTask, forceImmediate: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[executor] 等待进程退出异常: {ex.Message}");
        }

        DateTimeOffset finishedAt = DateTimeOffset.UtcNow;
        try
        {
            await exitTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
        }

        // 给输出泵一点时间读取剩余缓冲，随后取消并等待收尾
        await Task.WhenAny(Task.WhenAll(stdoutPump, stderrPump), Task.Delay(500)).ConfigureAwait(false);
        outputCts.Cancel();
        try
        {
            await Task.WhenAll(stdoutPump, stderrPump).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        int? exitCode = null;
        try
        {
            if (process.HasExited)
            {
                exitCode = process.ExitCode;
            }
        }
        catch
        {
        }
        int pid = 0;
        try
        {
            pid = process.Id;
        }
        catch
        {
        }
        process.Dispose();
        return new ExecProcessResult
        {
            ExitCode = stopKind == ExecStopKind.None ? exitCode : exitCode,
            StartedAt = startedAt,
            FinishedAt = finishedAt,
            StopKind = stopKind,
            OutputBytesPumped = pump.TotalAccepted,
            Truncated = pump.Truncated,
        };
    }

    private async Task StopProcessAsync(IProcessControl control, Process process, Task exitTask, bool forceImmediate)
    {
        if (forceImmediate)
        {
            control.KillTree();
            try
            {
                await exitTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
            return;
        }
        control.RequestGracefulStop();
        try
        {
            await exitTask.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(100, _cancelGraceMs))).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            control.KillTree();
            try
            {
                await exitTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        catch
        {
        }
    }

    private static async Task PumpStreamAsync(Stream stream, ExecOutputStream kind, OutputPump pump, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }
                byte[] copy = buffer.AsSpan(0, n).ToArray();
                await pump.PushAsync(new ExecOutputChunk(kind, copy)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed class OutputPump
    {
        private readonly int _maxOutputBytes;
        private readonly Func<ExecOutputChunk, Task> _onOutput;
        private readonly CancellationToken _ct;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private long _total;

        public OutputPump(int maxOutputBytes, Func<ExecOutputChunk, Task> onOutput, CancellationToken ct)
        {
            _maxOutputBytes = maxOutputBytes;
            _onOutput = onOutput;
            _ct = ct;
        }

        public long TotalAccepted => Interlocked.Read(ref _total);
        public bool Truncated { get; private set; }

        public async Task PushAsync(ExecOutputChunk chunk)
        {
            await _gate.WaitAsync(_ct).ConfigureAwait(false);
            try
            {
                if (Truncated || _ct.IsCancellationRequested)
                {
                    return;
                }
                long remaining = _maxOutputBytes - Interlocked.Read(ref _total);
                if (remaining <= 0)
                {
                    Truncated = true;
                    return;
                }
                byte[] data = chunk.Data.ToArray();
                if (data.Length > remaining)
                {
                    data = data.AsSpan(0, (int)remaining).ToArray();
                    Truncated = true;
                }
                if (data.Length == 0)
                {
                    return;
                }
                Interlocked.Add(ref _total, data.Length);
                await _onOutput(new ExecOutputChunk(chunk.Stream, data)).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private sealed class ProcessControl : IProcessControl
    {
        private readonly Process _process;
        private readonly Action<string>? _log;
        private int _pid;

        public ProcessControl(Process process, Action<string>? log)
        {
            _process = process;
            _log = log;
            try
            {
                _pid = process.Id;
            }
            catch
            {
                _pid = 0;
            }
        }

        public int ProcessId => _pid;

        public void RequestGracefulStop()
        {
            try
            {
                if (_process.HasExited)
                {
                    return;
                }
                if (OperatingSystem.IsWindows())
                {
                    GenerateConsoleCtrlEvent(NativeConstants.CtrlBreakEvent, (uint)_pid);
                }
                else
                {
                    Kill(_pid, NativeConstants.SigInt);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[executor] 优雅停止失败: {ex.Message}");
            }
        }

        public void KillTree()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[executor] 强杀进程树失败: {ex.Message}");
            }
        }
    }

    private static class NativeConstants
    {
        public const uint CtrlBreakEvent = 1;
        public const int SigInt = 2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("libc", SetLastError = true)]
    private static extern int Kill(int pid, int sig);
}
