using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

public sealed class HelperLaunchResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public int Win32Error { get; init; }
    public LaunchedHelper? Helper { get; init; }

    public static HelperLaunchResult Fail(string error, int win32Error = 0) => new() { Ok = false, Error = error, Win32Error = win32Error };
}

/// <summary>服务启动的 SYSTEM 桌面助手进程句柄与 Job 对象；Dispose 关闭 Job（KILL_ON_JOB_CLOSE 兜底杀助手）。</summary>
public sealed class LaunchedHelper : IAsyncDisposable
{
    private IntPtr _jobHandle;
    private Process? _process;
    private int _disposed;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    internal LaunchedHelper(Process process, IntPtr jobHandle, int sessionId)
    {
        _process = process;
        _jobHandle = jobHandle;
        SessionId = sessionId;
    }

    public int Pid => _process?.Id ?? 0;
    public int SessionId { get; }
    public Process? Process => _process;
    public bool HasExited
    {
        get
        {
            try
            {
                return _process is null || _process.HasExited;
            }
            catch
            {
                return true;
            }
        }
    }

    public void Terminate()
    {
        try
        {
            if (_process is not null && !_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        Process? process = _process;
        if (process is null)
        {
            return true;
        }
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        IntPtr job = Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
        if (job != IntPtr.Zero)
        {
            CloseHandle(job);
        }
        Process? process = Interlocked.Exchange(ref _process, null);
        try
        {
            process?.Dispose();
        }
        catch
        {
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 硬约束核心：LocalSystem 服务启用特权 → 复制自身 SYSTEM 主令牌 → SetTokenInformation(TokenSessionId=活动控制台会话)
/// → CreateProcessAsUserW 在目标会话 WinSta0\Default 启动 --desktop-helper，并放入 KILL_ON_JOB_CLOSE Job 对象。
/// 失败不会退而在 Session 0 启动助手。
/// </summary>
internal static class HelperProcessLauncher
{
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenAdjustSessionId = 0x0100;
    private const uint MaximumAllowed = 0x02000000;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int ErrorNotAllAssigned = 1300;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInfoClass = 9;
    private const int JobObjectBasicAccountingInformation = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes
    {
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public LuidAndAttributes Privileges;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int Cb;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Ptr;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    public static uint GetActiveConsoleSessionId()
    {
        uint sid = NativeMethods.WTSGetActiveConsoleSessionId();
        return sid == 0xFFFFFFFF ? 0 : sid;
    }

    public static HelperLaunchResult Launch(string exePath, string pipeName, uint generation, int sessionId, int servicePid,
        string pipeNonce, string displayJournalPath, Action<string>? log, CancellationToken ct = default)
    {
        if (sessionId <= 0)
        {
            return HelperLaunchResult.Fail("no_active_console_session");
        }
        if (!OperatingSystem.IsWindows())
        {
            return HelperLaunchResult.Fail("仅支持 Windows");
        }
        try
        {
            EnablePrivileges(log);
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                    TokenDuplicate | TokenQuery | TokenAssignPrimary | TokenAdjustSessionId, out IntPtr selfToken))
            {
                int err = Marshal.GetLastWin32Error();
                return HelperLaunchResult.Fail($"OpenProcessToken 失败 Win32={err}", err);
            }
            IntPtr sessionToken = IntPtr.Zero;
            try
            {
                if (!NativeMethods.DuplicateTokenEx(selfToken, MaximumAllowed, IntPtr.Zero,
                        SecurityImpersonation, TokenPrimary, out sessionToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    return HelperLaunchResult.Fail($"DuplicateTokenEx 失败 Win32={err}", err);
                }
                uint sid = (uint)sessionId;
                if (!NativeMethods.SetTokenInformation(sessionToken, TokenSessionId, ref sid, sizeof(uint)))
                {
                    int err = Marshal.GetLastWin32Error();
                    return HelperLaunchResult.Fail($"SetTokenInformation(TokenSessionId={sessionId}) 失败 Win32={err}", err);
                }

                string commandLine =
                    $"\"{exePath}\" --desktop-helper --pipe \"{pipeName}\" --generation {generation} --session {sessionId} --service-pid {servicePid} --nonce \"{pipeNonce}\" --journal \"{displayJournalPath}\"";
                var commandLineBuffer = new StringBuilder(commandLine, commandLine.Length + 1);
                var si = new StartupInfoW
                {
                    Cb = Marshal.SizeOf<StartupInfoW>(),
                    Desktop = @"WinSta0\Default",
                };
                IntPtr environment = IntPtr.Zero;
                string? workingDir = Path.GetDirectoryName(exePath);
                if (!NativeMethods.CreateProcessAsUserW(
                        sessionToken,
                        exePath,
                        commandLineBuffer,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        false,
                        CreateUnicodeEnvironment | CreateNoWindow,
                        environment,
                        workingDir,
                        ref si,
                        out ProcessInformation pi))
                {
                    int err = Marshal.GetLastWin32Error();
                    return HelperLaunchResult.Fail($"CreateProcessAsUserW 失败 Win32={err} ({new Win32Exception(err).Message})", err);
                }
                try
                {
                    NativeMethods.CloseHandle(pi.Thread);
                    Process? process = null;
                    try
                    {
                        process = Process.GetProcessById(pi.ProcessId);
                    }
                    catch
                    {
                    }
                    if (process is null)
                    {
                        NativeMethods.CloseHandle(pi.Process);
                        return HelperLaunchResult.Fail("CreateProcessAsUserW 后无法打开助手进程句柄");
                    }
                    if (process.SessionId != sessionId)
                    {
                        int actualSession = process.SessionId;
                        NativeMethods.CloseHandle(pi.Process);
                        try
                        {
                            process.Kill();
                        }
                        catch
                        {
                        }
                        process.Dispose();
                        return HelperLaunchResult.Fail($"助手会话校验失败: {actualSession} != {sessionId}");
                    }
                    if (!WindowsSecurity.VerifySystemProcess(pi.ProcessId, sessionId, out string? tokenError))
                    {
                        NativeMethods.CloseHandle(pi.Process);
                        try
                        {
                            process.Kill();
                        }
                        catch
                        {
                        }
                        process.Dispose();
                        return HelperLaunchResult.Fail("助手令牌校验失败: " + tokenError);
                    }

                    IntPtr job = IntPtr.Zero;
                    try
                    {
                        job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
                        if (job == IntPtr.Zero)
                        {
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        }
                        var limits = new JobObjectExtendedLimitInformation();
                        limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                        int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
                        IntPtr limitsPtr = Marshal.AllocHGlobal(size);
                        try
                        {
                            Marshal.StructureToPtr(limits, limitsPtr, false);
                            if (!NativeMethods.SetInformationJobObject(job, JobObjectExtendedLimitInfoClass, limitsPtr, (uint)size))
                            {
                                throw new Win32Exception(Marshal.GetLastWin32Error());
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(limitsPtr);
                        }
                        if (!NativeMethods.AssignProcessToJobObject(job, pi.Process))
                        {
                            // 服务本身位于受限 Job 时 Assign 可能失败；助手管道断开即退出作为第二重保险。
                            log?.Invoke($"[service][helper] AssignProcessToJobObject 失败（依赖管道断开兜底）Win32={Marshal.GetLastWin32Error()}");
                        }
                    }
                    catch (Exception jobEx)
                    {
                        log?.Invoke($"[service][helper] 创建/设置 Job 对象失败（依赖管道断开兜底）: {jobEx.Message}");
                        if (job != IntPtr.Zero)
                        {
                            NativeMethods.CloseHandle(job);
                            job = IntPtr.Zero;
                        }
                    }
                    NativeMethods.CloseHandle(pi.Process);
                    log?.Invoke($"[service][helper] 已启动 SYSTEM 助手 pid={pi.ProcessId} session={sessionId} generation={generation}");
                    return new HelperLaunchResult
                    {
                        Ok = true,
                        Helper = new LaunchedHelper(process, job, sessionId),
                    };
                }
                catch
                {
                    NativeMethods.CloseHandle(pi.Process);
                    throw;
                }
            }
            finally
            {
                if (sessionToken != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(sessionToken);
                }
                NativeMethods.CloseHandle(selfToken);
            }
        }
        catch (Exception ex)
        {
            return HelperLaunchResult.Fail($"启动助手异常: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void EnableServicePrivileges(Action<string>? log) => EnablePrivileges(log);

    private static void EnablePrivileges(Action<string>? log)
    {
        string[] privileges = { "SeTcbPrivilege", "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege" };
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out IntPtr token))
        {
            int err = Marshal.GetLastWin32Error();
            log?.Invoke($"[service][helper] OpenProcessToken(Adjust) 失败 Win32={err}");
            return;
        }
        try
        {
            foreach (string name in privileges)
            {
                if (!NativeMethods.LookupPrivilegeValueW(null, name, out Luid luid))
                {
                    int err = Marshal.GetLastWin32Error();
                    log?.Invoke($"[service][helper] 查找特权 {name} 失败 Win32={err}");
                    continue;
                }
                var tp = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Privileges = new LuidAndAttributes { Luid = luid, Attributes = SePrivilegeEnabled },
                };
                if (!NativeMethods.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    log?.Invoke($"[service][helper] 启用特权 {name} 失败 Win32={err}");
                }
                else if (Marshal.GetLastWin32Error() == ErrorNotAllAssigned)
                {
                    log?.Invoke($"[service][helper] 特权 {name} 未授予（ERROR_NOT_ALL_ASSIGNED）");
                }
            }
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        public static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes,
            int impersonationLevel, int tokenType, out IntPtr newToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool LookupPrivilegeValueW(string? systemName, string name, out Luid luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState,
            int bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcessAsUserW(
            IntPtr token,
            string? applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string? currentDirectory,
            ref StartupInfoW startupInfo,
            out ProcessInformation processInformation);
    }
}
