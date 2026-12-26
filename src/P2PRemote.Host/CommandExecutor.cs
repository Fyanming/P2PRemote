using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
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
    /// <summary>当前命令是否为已确认的管理员命令（仅管理员风险命令可为 true；普通命令恒 false，始终受限令牌）。</summary>
    public bool AdminModeEnabled { get; init; }
    /// <summary>测试/诊断覆盖 Host 提权判定（生产为 null 读取进程令牌）。</summary>
    public bool? HostElevatedOverride { get; init; }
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
    /// <summary>取消/超时强杀进程树失败（可能仍有残留进程）。</summary>
    public bool KillFailed { get; init; }
    /// <summary>是否以受限令牌（降权）启动。</summary>
    public bool UsedRestrictedToken { get; init; }
    /// <summary>P0-05：本次实际启动方式（standard/admin/restricted-nowindow/restricted-inherit）供审计。</summary>
    public string? LaunchMode { get; set; }
}

/// <summary>
/// 被控端命令执行器（§3.1 / §5.3）：唯一执行点；默认非提权运行（Windows 提权 Host 对普通命令使用受限令牌），
/// 不解析自然语言、不接模型；Windows 使用 PowerShell/cmd，Job Object 包裹进程树，流式回传 stdout/stderr。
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

public interface IRestrictedTokenExecutor
{
    bool RestrictedTokenActive { get; }
}

/// <summary>运行中进程控制：先优雅停止（Windows CREATE_NEW_PROCESS_GROUP + CTRL_BREAK；Unix SIGINT），宽限期后强杀进程树。</summary>
public interface IProcessControl
{
    int ProcessId { get; }
    void RequestGracefulStop();
    /// <summary>强杀进程树；返回是否成功（失败时调用方应记录 cleanupFailed）。</summary>
    bool KillTree();
}

/// <summary>
/// 执行器实现：
/// - Windows 默认路径（未注入自定义 startInfoFactory）：原生 CreateProcess(CreateProcessAsUser) + Job Object（KILL_ON_JOB_CLOSE）
///   + CREATE_NEW_PROCESS_GROUP + 管道 stdout/stderr；PowerShell 以 -EncodedCommand 传递 UTF-8 脚本；cmd 用 chcp 65001；
///   Host 提权且未开启会话管理员模式时使用 CreateRestrictedToken(LUA_TOKEN) 降权启动普通命令，失败则 fail-closed；
/// - 自定义 startInfoFactory（Linux 测试 /bin/sh 等）走 System.Diagnostics.Process 兼容路径（同样做启动前取消检查与进程树强杀）。
/// </summary>
public sealed class SystemProcessExecutor : ICommandExecutor, IRestrictedTokenExecutor
{
    public const string PowerShellUtf8Prefix =
        "$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false); $OutputEncoding = [Console]::OutputEncoding; ";

    private readonly Func<ExecProcessSpec, ProcessStartInfo>? _startInfoFactory;
    internal readonly Action<string>? _log;
    internal readonly int _cancelGraceMs;

    public SystemProcessExecutor(
        Func<ExecProcessSpec, ProcessStartInfo>? startInfoFactory = null,
        Action<string>? log = null,
        int cancelGraceMs = 3000)
    {
        _startInfoFactory = startInfoFactory;
        _log = log;
        _cancelGraceMs = cancelGraceMs;
    }

    public bool RestrictedTokenActive =>
        OperatingSystem.IsWindows() && HostPrivilege.IsElevated() && WindowsNativeLauncher.IsRestrictedTokenAvailable();

    /// <summary>兼容/诊断用默认 ProcessStartInfo（参数使用安全编码：PowerShell -EncodedCommand / cmd chcp 65001）。</summary>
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
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(BuildEncodedPowerShellCommand(spec.FullCommandText));
        }
        else if (spec.Shell == Channel4Protocol.ShellCmd)
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("chcp 65001>nul & " + spec.FullCommandText);
        }
        else
        {
            throw new NotSupportedException($"不支持的 shell: {spec.Shell}");
        }
        return psi;
    }

    internal static string BuildEncodedPowerShellCommand(string fullCommandText)
    {
        string script = PowerShellUtf8Prefix + fullCommandText;
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    internal static string BuildWindowsCommandLine(ExecProcessSpec spec)
    {
        if (spec.Shell == Channel4Protocol.ShellPowerShell)
        {
            return "powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
                   BuildEncodedPowerShellCommand(spec.FullCommandText);
        }
        if (spec.Shell == Channel4Protocol.ShellCmd)
        {
            return "cmd.exe /d /s /c \"chcp 65001>nul & " + spec.FullCommandText + "\"";
        }
        throw new NotSupportedException($"不支持的 shell: {spec.Shell}");
    }

    public Task<ExecProcessResult> ExecuteAsync(
        ExecProcessSpec spec,
        int timeoutMs,
        int maxOutputBytes,
        Func<ExecOutputChunk, Task> onOutput,
        Action<IProcessControl> onStarted,
        CancellationToken sessionCt)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (sessionCt.IsCancellationRequested)
        {
            return Task.FromResult(new ExecProcessResult
            {
                StartedAt = now,
                FinishedAt = now,
                StopKind = ExecStopKind.Cancelled,
            });
        }
        if (OperatingSystem.IsWindows() && _startInfoFactory is null)
        {
            return WindowsNativeLauncher.RunAsync(this, spec, timeoutMs, maxOutputBytes, onOutput, onStarted, sessionCt);
        }
        return ExecuteManagedAsync(spec, timeoutMs, maxOutputBytes, onOutput, onStarted, sessionCt);
    }

    private async Task<ExecProcessResult> ExecuteManagedAsync(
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
            psi = _startInfoFactory is not null ? _startInfoFactory(spec) : CreateDefaultStartInfo(spec);
        }
        catch (Exception ex)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult { StartedAt = now, FinishedAt = now, StartError = ex.Message };
        }
        // DEF-03：工厂返回后、真正启动进程前再次检查取消（也便于测试注入启动前延迟）
        if (sessionCt.IsCancellationRequested)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult { StartedAt = now, FinishedAt = now, StopKind = ExecStopKind.Cancelled };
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

        WindowsJobObject? job = OperatingSystem.IsWindows() ? WindowsNativeLauncher.TryAttachJob(process, _log) : null;
        var control = new ProcessControl(process, job, _log);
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
                stopKind = sessionCt.IsCancellationRequested ? ExecStopKind.Cancelled : ExecStopKind.Timeout;
                await StopProcessAsync(control, exitTask, forceImmediate: stopKind == ExecStopKind.Timeout).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            stopKind = ExecStopKind.Cancelled;
            await StopProcessAsync(control, exitTask, forceImmediate: false).ConfigureAwait(false);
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
        bool killFailed = !control.LastKillSucceeded;
        process.Dispose();
        job?.Dispose();
        return new ExecProcessResult
        {
            ExitCode = exitCode,
            StartedAt = startedAt,
            FinishedAt = finishedAt,
            StopKind = stopKind,
            OutputBytesPumped = pump.TotalAccepted,
            Truncated = pump.Truncated,
            KillFailed = killFailed,
        };
    }

    private async Task StopProcessAsync(IProcessControl control, Task exitTask, bool forceImmediate)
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
        }
        catch
        {
        }
        // 优雅退出后仍清理进程树（子进程可能未随父进程退出；Windows Job Object / Linux 后代 PID 列表）
        control.KillTree();
        try
        {
            await exitTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    internal static async Task PumpStreamAsync(Stream stream, ExecOutputStream kind, OutputPump pump, CancellationToken ct)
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

    internal sealed class OutputPump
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
        private readonly WindowsJobObject? _job;
        private readonly Action<string>? _log;
        private readonly HashSet<int> _unixDescendants = new();
        private int _pid;
        public bool LastKillSucceeded { get; private set; } = true;

        public ProcessControl(Process process, WindowsJobObject? job, Action<string>? log)
        {
            _process = process;
            _job = job;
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
                    if (!WindowsNativeLauncher.GenerateConsoleCtrlEvent(WindowsNativeLauncher.CtrlBreakEvent, (uint)_pid))
                    {
                        _log?.Invoke($"[executor] 优雅停止(Ctrl+Break)失败 Win32={Marshal.GetLastWin32Error()}");
                    }
                }
                else
                {
                    if (_pid > 0)
                    {
                        foreach (int descendant in UnixProcessTree.GetDescendants(_pid))
                        {
                            _unixDescendants.Add(descendant);
                        }
                    }
                    WindowsNativeLauncher.KillUnix(_pid, WindowsNativeLauncher.SigInt);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[executor] 优雅停止失败: {ex.Message}");
            }
        }

        public bool KillTree()
        {
            bool ok = false;
            try
            {
                if (_job is not null && _job.Terminate())
                {
                    ok = true;
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[executor] Job 终止失败: {ex.Message}");
            }
            if (!ok)
            {
                try
                {
                    if (_pid > 0)
                    {
                        foreach (int descendant in UnixProcessTree.GetDescendants(_pid))
                        {
                            _unixDescendants.Add(descendant);
                        }
                        foreach (int descendant in _unixDescendants)
                        {
                            WindowsNativeLauncher.KillUnix(descendant, 9);
                        }
                    }
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                    ok = true;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[executor] 强杀进程树失败: {ex.Message}");
                    ok = false;
                }
            }
            LastKillSucceeded = ok;
            return ok;
        }
    }

}

/// <summary>Linux/Unix 后台子进程树发现（读 /proc/[pid]/stat 的 ppid，优雅取消后清理未随父进程退出的后代）。</summary>
internal static class UnixProcessTree
{
    public static List<int> GetDescendants(int rootPid)
    {
        var result = new List<int>();
        if (OperatingSystem.IsWindows() || rootPid <= 0)
        {
            return result;
        }
        try
        {
            var children = new Dictionary<int, List<int>>();
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, out int pid))
                {
                    continue;
                }
                try
                {
                    string stat = File.ReadAllText(Path.Combine(dir, "stat"));
                    int closeParen = stat.LastIndexOf(')');
                    if (closeParen < 0 || closeParen + 2 >= stat.Length)
                    {
                        continue;
                    }
                    string[] rest = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (rest.Length < 2 || !int.TryParse(rest[1], out int ppid))
                    {
                        continue;
                    }
                    if (!children.TryGetValue(ppid, out List<int>? list))
                    {
                        list = new List<int>();
                        children[ppid] = list;
                    }
                    list.Add(pid);
                }
                catch
                {
                }
            }
            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            var seen = new HashSet<int> { rootPid };
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                if (!children.TryGetValue(current, out List<int>? kids))
                {
                    continue;
                }
                foreach (int kid in kids)
                {
                    if (seen.Add(kid))
                    {
                        result.Add(kid);
                        queue.Enqueue(kid);
                    }
                }
            }
        }
        catch
        {
        }
        return result;
    }
}

/// <summary>Windows Job Object 包装（KILL_ON_JOB_CLOSE，确保取消/超时可终止整棵进程树含 Start-Process 子进程）。</summary>
internal sealed class WindowsJobObject : IDisposable
{
    private IntPtr _handle;
    internal WindowsJobObject(IntPtr handle) => _handle = handle;
    public bool IsValid => _handle != IntPtr.Zero;

    public bool Terminate()
    {
        return _handle != IntPtr.Zero && WindowsNativeLauncher.TerminateJobObject(_handle, 1);
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            WindowsNativeLauncher.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }
}

/// <summary>Windows 原生进程启动（CREATE_NEW_PROCESS_GROUP + Job Object + 可选受限令牌 + stdout/stderr 管道）。</summary>
internal static class WindowsNativeLauncher
{
    public const uint CtrlBreakEvent = 1;
    public const int SigInt = 2;

    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint WaitObject0 = 0;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint StillActive = 259;

    private static int _restrictedAvailable = -1;

    /// <summary>每次启动进程临时创建受限令牌并归还调用方关闭（避免复用受限令牌句柄在部分系统上仅首次有效）。</summary>
    public static IntPtr CreateRestrictedTokenFresh(bool full)
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }
        IntPtr current = IntPtr.Zero;
        IntPtr adminSid = IntPtr.Zero;
        IntPtr sidsArray = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0002 | 0x0008 | 0x0001, out current))
            {
                Console.Error.WriteLine($"[executor] OpenProcessToken 失败 Win32={Marshal.GetLastWin32Error()}");
                return IntPtr.Zero;
            }
            if (!full)
            {
                return CreateRestrictedToken(current, 0x1, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, out IntPtr weak) ? weak : IntPtr.Zero;
            }
            int sidSize = 68;
            adminSid = Marshal.AllocHGlobal(sidSize);
            if (!CreateWellKnownSid(26 /* WinBuiltinAdministratorsSid */, IntPtr.Zero, adminSid, ref sidSize))
            {
                Console.Error.WriteLine($"[executor] CreateWellKnownSid 失败 Win32={Marshal.GetLastWin32Error()}");
                return IntPtr.Zero;
            }
            var entry = new SID_AND_ATTRIBUTES { Sid = adminSid, Attributes = 0 };
            sidsArray = Marshal.AllocHGlobal(Marshal.SizeOf<SID_AND_ATTRIBUTES>());
            Marshal.StructureToPtr(entry, sidsArray, false);
            if (CreateRestrictedToken(current, 0x1, 1, sidsArray, 0, IntPtr.Zero, 0, IntPtr.Zero, out IntPtr fullToken))
            {
                return fullToken;
            }
            Console.Error.WriteLine($"[executor] CreateRestrictedToken(full) 失败 Win32={Marshal.GetLastWin32Error()}");
            return IntPtr.Zero;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[executor] CreateRestrictedToken 异常: {ex.Message}");
            return IntPtr.Zero;
        }
        finally
        {
            if (sidsArray != IntPtr.Zero) Marshal.FreeHGlobal(sidsArray);
            if (adminSid != IntPtr.Zero) Marshal.FreeHGlobal(adminSid);
            if (current != IntPtr.Zero) CloseHandle(current);
        }
    }

    public static bool IsRestrictedTokenAvailable()
    {
        int state = Volatile.Read(ref _restrictedAvailable);
        if (state >= 0)
        {
            return state == 1;
        }
        IntPtr probe = CreateRestrictedTokenFresh(true);
        bool ok = probe != IntPtr.Zero;
        if (ok)
        {
            CloseHandle(probe);
        }
        Volatile.Write(ref _restrictedAvailable, ok ? 1 : 0);
        return ok;
    }

    public static WindowsJobObject? TryAttachJob(Process process, Action<string>? log)
    {
        try
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                log?.Invoke($"[executor] CreateJobObject 失败 Win32={Marshal.GetLastWin32Error()}");
                return null;
            }
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, 9, ptr, (uint)size))
                {
                    log?.Invoke($"[executor] SetInformationJobObject 失败 Win32={Marshal.GetLastWin32Error()}");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            if (!AssignProcessToJobObject(job, process.Handle))
            {
                log?.Invoke($"[executor] AssignProcessToJobObject 失败 Win32={Marshal.GetLastWin32Error()}");
                CloseHandle(job);
                return null;
            }
            return new WindowsJobObject(job);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[executor] 创建 Job Object 异常: {ex.Message}");
            return null;
        }
    }

    private static WindowsJobObject? TryAttachJobHandle(IntPtr hProcess, Action<string>? log)
    {
        try
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                log?.Invoke($"[executor] CreateJobObject 失败 Win32={Marshal.GetLastWin32Error()}");
                return null;
            }
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000;
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(job, 9, ptr, (uint)size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            if (!AssignProcessToJobObject(job, hProcess))
            {
                int err = Marshal.GetLastWin32Error();
                log?.Invoke($"[executor] AssignProcessToJobObject 失败 Win32={err}");
                CloseHandle(job);
                return null;
            }
            return new WindowsJobObject(job);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[executor] 创建 Job Object 异常: {ex.Message}");
            return null;
        }
    }

    private const uint DetachedProcess = 0x00000008;
    private static int _restrictedLaunchMode = -1; // 0=CREATE_NO_WINDOW；1=继承父会话（无新控制台）；2=fail-closed（不自动回退）
    private static readonly object RestrictedModeGate = new();

    private static int EnsureRestrictedLaunchMode(SystemProcessExecutor executor)
    {
        int cached = Volatile.Read(ref _restrictedLaunchMode);
        if (cached >= 0)
        {
            return cached;
        }
        lock (RestrictedModeGate)
        {
            if (_restrictedLaunchMode >= 0)
            {
                return _restrictedLaunchMode;
            }
            // P0-05：用无关探针命令预先判定受限令牌控制台初始化能力，避免用真实命令的退出码/输出猜测“未初始化”
            int mode = 2;
            IntPtr probeToken = CreateRestrictedTokenFresh(true);
            if (probeToken != IntPtr.Zero)
            {
                try
                {
                    var probeSpec = new ExecProcessSpec
                    {
                        JobId = "probe-launch-mode",
                        Shell = Channel4Protocol.ShellCmd,
                        Command = "exit 0",
                        FullCommandText = "exit 0",
                        AdminModeEnabled = false,
                    };
                    ExecProcessResult probe = RunAttemptAsync(
                        executor,
                        probeSpec,
                        5000,
                        4096,
                        _ => Task.CompletedTask,
                        _ => { },
                        CancellationToken.None,
                        probeToken,
                        inheritParentConsole: false).GetAwaiter().GetResult();
                    if (probe.StartError is null && probe.StopKind == ExecStopKind.None && probe.ExitCode == 0)
                    {
                        mode = 0;
                    }
                    else if (Process.GetCurrentProcess().SessionId == 0)
                    {
                        // Session 0（服务/SSH）无可见桌面：继承服务会话无新控制台可用且不会弹出可见窗口
                        mode = 1;
                    }
                    else
                    {
                        mode = 2;
                    }
                    executor._log?.Invoke($"[executor] 受限令牌启动模式探测: nowindow_exit={probe.ExitCode?.ToString() ?? "null"} startError={probe.StartError ?? "无"} session={Process.GetCurrentProcess().SessionId} -> mode={mode}");
                }
                finally
                {
                    CloseHandle(probeToken);
                }
            }
            Volatile.Write(ref _restrictedLaunchMode, mode);
            return mode;
        }
    }

    public static async Task<ExecProcessResult> RunAsync(
        SystemProcessExecutor executor,
        ExecProcessSpec spec,
        int timeoutMs,
        int maxOutputBytes,
        Func<ExecOutputChunk, Task> onOutput,
        Action<IProcessControl> onStarted,
        CancellationToken sessionCt)
    {
        bool elevated = spec.HostElevatedOverride ?? HostPrivilege.IsElevated();
        bool useRestricted = elevated && !spec.AdminModeEnabled;
        if (!useRestricted)
        {
            ExecProcessResult direct = await RunAttemptAsync(executor, spec, timeoutMs, maxOutputBytes, onOutput, onStarted, sessionCt, IntPtr.Zero).ConfigureAwait(false);
            direct.LaunchMode = spec.AdminModeEnabled && elevated ? "admin-full-token" : "standard-user";
            executor._log?.Invoke($"[executor] 尝试执行 job={spec.JobId} mode={direct.LaunchMode} admin={spec.AdminModeEnabled} restricted=false");
            return direct;
        }
        int launchMode = EnsureRestrictedLaunchMode(executor);
        if (launchMode == 2)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            executor._log?.Invoke($"[executor] job={spec.JobId} 受限令牌控制台初始化不可用且当前为交互会话，fail-closed（不自动回退、不重复执行）");
            return new ExecProcessResult
            {
                StartedAt = now,
                FinishedAt = now,
                StartError = "受限令牌当前会话无法无窗口启动且交互会话禁止回退（fail-closed，请以标准用户运行 Host）",
                LaunchMode = "restricted-fail-closed",
            };
        }
        IntPtr full = CreateRestrictedTokenFresh(true);
        if (full == IntPtr.Zero)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult
            {
                StartedAt = now,
                FinishedAt = now,
                StartError = "Host 以管理员权限运行且无法创建完整 UAC 过滤受限令牌（Administrators 拒绝组），已拒绝普通命令（fail-closed；请以标准用户运行 Host）",
                LaunchMode = "restricted-token-failed",
            };
        }
        try
        {
            bool inheritConsole = launchMode == 1;
            ExecProcessResult result = await RunAttemptAsync(
                executor,
                spec,
                timeoutMs,
                maxOutputBytes,
                onOutput,
                onStarted,
                sessionCt,
                full,
                inheritParentConsole: inheritConsole).ConfigureAwait(false);
            result.LaunchMode = inheritConsole ? "restricted-inherit" : "restricted-nowindow";
            executor._log?.Invoke($"[executor] 尝试执行 job={spec.JobId} mode={result.LaunchMode} restricted=true exit={result.ExitCode?.ToString() ?? "null"} startError={result.StartError ?? "无"}（最多执行一次，不按退出码重放）");
            return result;
        }
        finally
        {
            CloseHandle(full);
        }
    }

    private static async Task<ExecProcessResult> RunAttemptAsync(
        SystemProcessExecutor executor,
        ExecProcessSpec spec,
        int timeoutMs,
        int maxOutputBytes,
        Func<ExecOutputChunk, Task> onOutput,
        Action<IProcessControl> onStarted,
        CancellationToken sessionCt,
        IntPtr restrictedToken,
        bool inheritParentConsole = false)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool useRestricted = restrictedToken != IntPtr.Zero;
        string? cmdScriptFile = null;
        string workDir = string.IsNullOrWhiteSpace(spec.Cwd)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : spec.Cwd!;
        if (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult { StartedAt = startedAt, FinishedAt = now, StartError = $"工作目录不存在: {workDir}" };
        }
        // NEW-06：启动前取消检查必须在写临时 .cmd 之前，避免取消早退残留临时文件
        if (sessionCt.IsCancellationRequested)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ExecProcessResult { StartedAt = now, FinishedAt = now, StopKind = ExecStopKind.Cancelled };
        }
        string commandLine;
        if (spec.Shell == Channel4Protocol.ShellCmd)
        {
            // cmd 在 chcp 65001 生效前会用旧代码页解析命令行，中文会乱码；改为写入 UTF-8 批处理文件并先 chcp 65001
            cmdScriptFile = Path.Combine(Path.GetTempPath(), $"p2prm-cmd-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(cmdScriptFile, "@echo off\r\nchcp 65001>nul\r\n" + spec.FullCommandText + "\r\n", new UTF8Encoding(false));
            commandLine = "cmd.exe /d /s /c \"" + cmdScriptFile + "\"";
        }
        else
        {
            commandLine = SystemProcessExecutor.BuildWindowsCommandLine(spec);
        }

        IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero, errRead = IntPtr.Zero, errWrite = IntPtr.Zero;
        IntPtr nulIn = IntPtr.Zero;
        PROCESS_INFORMATION pi = default;
        try
        {
            if (!CreateInheritablePipe(out outRead, out outWrite) || !CreateInheritablePipe(out errRead, out errWrite))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                return new ExecProcessResult { StartedAt = startedAt, FinishedAt = now, StartError = $"创建管道失败 Win32={Marshal.GetLastWin32Error()}" };
            }
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
            nulIn = CreateFileW("NUL", GenericRead, FileShareReadWrite, ref sa, OpenExisting, 0, IntPtr.Zero);
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                dwFlags = StartfUseStdHandles,
                hStdInput = nulIn,
                hStdOutput = outWrite,
                hStdError = errWrite,
            };
            var sb = new StringBuilder(commandLine, 32768);
            uint flags = inheritParentConsole
                ? CreateNewProcessGroup | CreateUnicodeEnvironment | (spec.Shell == Channel4Protocol.ShellCmd ? DetachedProcess : 0u)
                : CreateNoWindow | CreateNewProcessGroup | CreateUnicodeEnvironment;
            bool created;
            if (restrictedToken != IntPtr.Zero)
            {
                EnablePrivilege("SeAssignPrimaryTokenPrivilege");
                EnablePrivilege("SeIncreaseQuotaPrivilege");
                created = CreateProcessAsUserW(restrictedToken, null, sb, IntPtr.Zero, IntPtr.Zero, true, flags, IntPtr.Zero, workDir, ref si, out pi);
                if (!created)
                {
                    int err = Marshal.GetLastWin32Error();
                    executor._log?.Invoke($"[executor] CreateProcessAsUser(restricted) 失败 Win32={err}");
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    return new ExecProcessResult
                    {
                        StartedAt = startedAt,
                        FinishedAt = now,
                        StartError = $"受限令牌启动失败 Win32={err}（fail-closed，未以管理员权限执行普通命令）",
                    };
                }
            }
            else
            {
                created = CreateProcessW(null, sb, IntPtr.Zero, IntPtr.Zero, true, flags, IntPtr.Zero, workDir, ref si, out pi);
                if (!created)
                {
                    int err = Marshal.GetLastWin32Error();
                    executor._log?.Invoke($"[executor] CreateProcess 失败 Win32={err}");
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    return new ExecProcessResult { StartedAt = startedAt, FinishedAt = now, StartError = $"CreateProcess 失败 Win32={err}" };
                }
            }
            // 父进程关闭写端与线程句柄，子进程读取端由管道持有
            CloseHandle(outWrite); outWrite = IntPtr.Zero;
            CloseHandle(errWrite); errWrite = IntPtr.Zero;
            CloseHandle(pi.hThread); pi.hThread = IntPtr.Zero;
            if (nulIn != IntPtr.Zero) { CloseHandle(nulIn); nulIn = IntPtr.Zero; }

            WindowsJobObject? job = TryAttachJobHandle(pi.hProcess, executor._log);
            var control = new NativeProcessControl(pi.dwProcessId, pi.hProcess, job, executor._log);
            onStarted(control);

            var outHandle = new SafeFileHandle(outRead, ownsHandle: true);
            outRead = IntPtr.Zero;
            var errHandle = new SafeFileHandle(errRead, ownsHandle: true);
            errRead = IntPtr.Zero;
            Stream stdoutStream = new FileStream(outHandle, FileAccess.Read, 4096, isAsync: false);
            Stream stderrStream = new FileStream(errHandle, FileAccess.Read, 4096, isAsync: false);

            using var outputCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
            var pump = new SystemProcessExecutor.OutputPump(maxOutputBytes, onOutput, outputCts.Token);
            Task stdoutPump = SystemProcessExecutor.PumpStreamAsync(stdoutStream, ExecOutputStream.Stdout, pump, outputCts.Token);
            Task stderrPump = SystemProcessExecutor.PumpStreamAsync(stderrStream, ExecOutputStream.Stderr, pump, outputCts.Token);

            Task exitTask = Task.Run(() => WaitForSingleObject(pi.hProcess, Infinite));
            ExecStopKind stopKind = ExecStopKind.None;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
            timeoutCts.CancelAfter(Math.Max(1, timeoutMs));
            var winner = await Task.WhenAny(exitTask, Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (winner != exitTask)
            {
                stopKind = sessionCt.IsCancellationRequested ? ExecStopKind.Cancelled : ExecStopKind.Timeout;
                await StopAsync(control, exitTask, forceImmediate: stopKind == ExecStopKind.Timeout, executor._cancelGraceMs).ConfigureAwait(false);
            }
            try
            {
                await exitTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }
            DateTimeOffset finishedAt = DateTimeOffset.UtcNow;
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
            if (GetExitCodeProcess(pi.hProcess, out uint code) && code != StillActive)
            {
                exitCode = unchecked((int)code);
            }
            bool killFailed = !control.LastKillSucceeded;
            stdoutStream.Dispose();
            stderrStream.Dispose();
            job?.Dispose();
            return new ExecProcessResult
            {
                ExitCode = exitCode,
                StartedAt = startedAt,
                FinishedAt = finishedAt,
                StopKind = stopKind,
                OutputBytesPumped = pump.TotalAccepted,
                Truncated = pump.Truncated,
                KillFailed = killFailed,
                UsedRestrictedToken = restrictedToken != IntPtr.Zero,
            };
        }
        finally
        {
            if (outRead != IntPtr.Zero) CloseHandle(outRead);
            if (outWrite != IntPtr.Zero) CloseHandle(outWrite);
            if (errRead != IntPtr.Zero) CloseHandle(errRead);
            if (errWrite != IntPtr.Zero) CloseHandle(errWrite);
            if (nulIn != IntPtr.Zero) CloseHandle(nulIn);
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (cmdScriptFile is not null)
            {
                try { File.Delete(cmdScriptFile); } catch { }
            }
        }
    }

    private static async Task StopAsync(NativeProcessControl control, Task exitTask, bool forceImmediate, int graceMs)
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
            await exitTask.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(100, graceMs))).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch
        {
        }
        control.KillTree();
        try
        {
            await exitTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private sealed class NativeProcessControl : IProcessControl
    {
        private readonly IntPtr _hProcess;
        private readonly WindowsJobObject? _job;
        private readonly Action<string>? _log;
        public bool LastKillSucceeded { get; private set; } = true;

        public NativeProcessControl(int pid, IntPtr hProcess, WindowsJobObject? job, Action<string>? log)
        {
            ProcessId = pid;
            _hProcess = hProcess;
            _job = job;
            _log = log;
        }

        public int ProcessId { get; }

        public void RequestGracefulStop()
        {
            if (!GenerateConsoleCtrlEvent(CtrlBreakEvent, (uint)ProcessId))
            {
                _log?.Invoke($"[executor] 优雅停止(Ctrl+Break)失败 Win32={Marshal.GetLastWin32Error()}");
            }
        }

        public bool KillTree()
        {
            bool ok = false;
            if (_job is not null && _job.Terminate())
            {
                ok = true;
            }
            if (!ok)
            {
                // 无 Job Object 时尽力按进程树终止
                try
                {
                    using Process? p = Process.GetProcessById(ProcessId);
                    p.Kill(entireProcessTree: true);
                    ok = true;
                }
                catch
                {
                    ok = TerminateProcess(_hProcess, 1);
                }
            }
            LastKillSucceeded = ok;
            if (!ok)
            {
                _log?.Invoke($"[executor] 终止进程树失败 pid={ProcessId}");
            }
            return ok;
        }
    }

    private static bool CreateInheritablePipe(out IntPtr read, out IntPtr write)
    {
        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
        if (!CreatePipe(out read, out write, ref sa, 0))
        {
            return false;
        }
        if (!SetHandleInformation(read, HandleFlagInherit, 0))
        {
            CloseHandle(read);
            CloseHandle(write);
            read = IntPtr.Zero;
            write = IntPtr.Zero;
            return false;
        }
        return true;
    }

    private static void EnablePrivilege(string name)
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out IntPtr token))
            {
                return;
            }
            try
            {
                if (LookupPrivilegeValueW(null, name, out LUID luid))
                {
                    var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x00000002 }; // SE_PRIVILEGE_ENABLED
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch
        {
        }
    }

    public static bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId)
    {
        try
        {
            return GenerateConsoleCtrlEventNative(ctrlEvent, processGroupId);
        }
        catch
        {
            return false;
        }
    }

    public static void KillUnix(int pid, int signal)
    {
        try
        {
            KillNative(pid, signal);
        }
        catch
        {
        }
    }

    public static bool TerminateJobObject(IntPtr job, uint exitCode) => TerminateJobObjectNative(job, exitCode);
    public static bool CloseHandle(IntPtr handle) => CloseHandleNative(handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public LUID Luid;
        public int Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, ref SECURITY_ATTRIBUTES lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateWellKnownSid(int wellKnownSidType, IntPtr domainSid, IntPtr pSid, ref int cbSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(
        IntPtr existingTokenHandle,
        uint flags,
        int disableSidsCount,
        IntPtr disableSids,
        int deletePrivilegeCount,
        IntPtr privilegesToDelete,
        int restrictedSidsCount,
        IntPtr restrictedSids,
        out IntPtr newTokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    private static extern bool CloseHandleNative(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", EntryPoint = "TerminateJobObject", SetLastError = true)]
    private static extern bool TerminateJobObjectNative(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", EntryPoint = "GenerateConsoleCtrlEvent", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEventNative(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillNative(int pid, int sig);
}
