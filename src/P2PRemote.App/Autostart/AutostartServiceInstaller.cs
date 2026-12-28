using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.App.Autostart;

public sealed class AutostartInstallResult
{
    public bool Ok { get; init; }
    public int Win32Error { get; init; }
    public string? Error { get; init; }
    public string? ServiceState { get; init; }
    public string? BinaryPath { get; init; }

    public static AutostartInstallResult Fail(string error, int win32Error = 0, string? state = null) =>
        new() { Ok = false, Error = error, Win32Error = win32Error, ServiceState = state };
}

public sealed class ServiceQueryResult
{
    public bool Installed { get; init; }
    public int Win32Error { get; init; }
    public uint State { get; init; }
    public uint StartType { get; init; }
    public uint ServiceType { get; init; }
    public bool LocalSystemAccount { get; init; }
    public string? AccountName { get; init; }
    public string? BinaryPath { get; init; }
    public string? DisplayName { get; init; }
    public int ProcessId { get; init; }

    public bool IsRunning => State == ServiceConstants.Running;
    public bool IsStopped => State == ServiceConstants.Stopped;
    public string StateName => State switch
    {
        ServiceConstants.Stopped => "STOPPED",
        ServiceConstants.StartPending => "START_PENDING",
        ServiceConstants.StopPending => "STOP_PENDING",
        ServiceConstants.Running => "RUNNING",
        ServiceConstants.ContinuePending => "CONTINUE_PENDING",
        ServiceConstants.PausePending => "PAUSE_PENDING",
        ServiceConstants.Paused => "PAUSED",
        _ => $"UNKNOWN({State})",
    };
}

internal static class ServiceConstants
{
    public const string ServiceName = "P2PRemoteAutostart";
    public const string DisplayName = "P2PRemote 开机自启服务";
    public const string Description = "P2PRemote 开机自启网络服务：无登录上线、设备鉴权与桌面会话助手管理";

    public const uint ScManagerConnect = 0x0001;
    public const uint ScManagerCreateService = 0x0002;
    public const uint ServiceQueryConfig = 0x0001;
    public const uint ServiceChangeConfig = 0x0002;
    public const uint ServiceQueryStatus = 0x0004;
    public const uint ServiceStart = 0x0010;
    public const uint ServiceStop = 0x0020;
    public const uint Delete = 0x00010000;
    public const uint ServiceAllAccess = 0xF01FF;

    public const uint ServiceWin32OwnProcess = 0x00000010;
    public const uint ServiceAutoStart = 0x00000002;
    public const uint ServiceErrorNormal = 0x00000001;
    public const uint NoChange = 0xFFFFFFFF;

    public const uint Stopped = 1;
    public const uint StartPending = 2;
    public const uint StopPending = 3;
    public const uint Running = 4;
    public const uint ContinuePending = 5;
    public const uint PausePending = 6;
    public const uint Paused = 7;
    public const uint ControlStop = 0x00000001;

    public const int ServiceConfigDescription = 1;
    public const int ServiceConfigFailureActions = 2;
    public const int ServiceConfigFailureActionsFlag = 4;
    public const int ScStatusProcessInfo = 0;

    public const int ErrorServiceDoesNotExist = 1060;
    public const int ErrorServiceExists = 1073;
    public const int ErrorServiceMarkedForDelete = 1072;
    public const int ErrorServiceAlreadyRunning = 1056;
    public const int ErrorInsufficientBuffer = 122;
    public const int ErrorAccessDenied = 5;
}

/// <summary>
/// SCM 安装/移除/状态查询（advapi32 P/Invoke，不解析本地化 sc.exe 文本）：
/// 服务名固定 P2PRemoteAutostart，LocalSystem、AutoStart、失败重启 5s/15s/30s、描述/元数据写入，
/// 安装成功后清理旧 AtLogOn 计划任务 P2PRemote-HostAgent。
/// </summary>
internal static class AutostartServiceInstaller
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryServiceConfig
    {
        public uint ServiceType;
        public uint StartType;
        public uint ErrorControl;
        public IntPtr BinaryPathName;
        public IntPtr LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies;
        public IntPtr ServiceStartName;
        public IntPtr DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceDescription
    {
        public IntPtr Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction
    {
        public int Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActions
    {
        public uint ResetPeriod;
        public IntPtr RebootMsg;
        public IntPtr Command;
        public uint ActionsCount;
        public IntPtr Actions;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(
        IntPtr scManager, string serviceName, string displayName, uint desiredAccess,
        uint serviceType, uint startType, uint errorControl, string? binaryPathName,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(
        IntPtr service, uint serviceType, uint startType, uint errorControl,
        string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies,
        string? serviceStartName, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, int infoLevel, IntPtr info);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, IntPtr status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceConfigW(IntPtr service, IntPtr buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public static ServiceQueryResult Query(string serviceName = ServiceConstants.ServiceName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ServiceQueryResult { Installed = false, Win32Error = 50 };
        }
        IntPtr scm = OpenSCManagerW(null, null, ServiceConstants.ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return new ServiceQueryResult { Installed = false, Win32Error = Marshal.GetLastWin32Error() };
        }
        try
        {
            IntPtr service = OpenServiceW(scm, serviceName, ServiceConstants.ServiceQueryStatus | ServiceConstants.ServiceQueryConfig);
            if (service == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return new ServiceQueryResult
                {
                    Installed = err != ServiceConstants.ErrorServiceDoesNotExist,
                    Win32Error = err,
                };
            }
            try
            {
                uint state = 0;
                int processId = 0;
                int statusSize = Marshal.SizeOf<ServiceStatusProcess>();
                IntPtr statusPtr = Marshal.AllocHGlobal(statusSize);
                try
                {
                    if (QueryServiceStatusEx(service, ServiceConstants.ScStatusProcessInfo, statusPtr, statusSize, out _))
                    {
                        var ssp = Marshal.PtrToStructure<ServiceStatusProcess>(statusPtr);
                        state = ssp.CurrentState;
                        processId = (int)ssp.ProcessId;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(statusPtr);
                }

                uint startType = 0;
                uint serviceType = 0;
                string? account = null;
                string? binaryPath = null;
                string? displayName = null;
                QueryServiceConfigW(service, IntPtr.Zero, 0, out int needed);
                if (needed > 0)
                {
                    IntPtr configPtr = Marshal.AllocHGlobal(needed);
                    try
                    {
                        if (QueryServiceConfigW(service, configPtr, needed, out _))
                        {
                            var cfg = Marshal.PtrToStructure<QueryServiceConfig>(configPtr);
                            startType = cfg.StartType;
                            serviceType = cfg.ServiceType;
                            binaryPath = ReadString(cfg.BinaryPathName);
                            account = ReadString(cfg.ServiceStartName);
                            displayName = ReadString(cfg.DisplayName);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(configPtr);
                    }
                }
                bool localSystem = string.IsNullOrWhiteSpace(account)
                    || string.Equals(account, "LocalSystem", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(account, @"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase);
                return new ServiceQueryResult
                {
                    Installed = true,
                    State = state,
                    StartType = startType,
                    ServiceType = serviceType,
                    LocalSystemAccount = localSystem,
                    AccountName = account,
                    BinaryPath = binaryPath,
                    DisplayName = displayName,
                    ProcessId = processId,
                };
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static string? ReadString(IntPtr pointer) => pointer == IntPtr.Zero ? null : Marshal.PtrToStringUni(pointer);

    public static AutostartInstallResult Install(
        string configPath,
        string ownerSid,
        string instanceHash,
        bool noStage,
        Action<string>? log)
    {
        if (!OperatingSystem.IsWindows())
        {
            return AutostartInstallResult.Fail("仅支持 Windows");
        }
        string sourceExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
        if (string.IsNullOrEmpty(sourceExe) || !File.Exists(sourceExe))
        {
            return AutostartInstallResult.Fail("无法定位当前可执行文件");
        }
        if (noStage && !string.Equals(Environment.GetEnvironmentVariable("P2PREMOTE_ALLOW_NOSTAGE"), "1", StringComparison.Ordinal))
        {
            return AutostartInstallResult.Fail("生产版本禁止 --no-stage（仅开发调试可设置 P2PREMOTE_ALLOW_NOSTAGE=1）");
        }
        ProgramDataSecurity.EnsureRoot(ownerSid);
        string version = typeof(AutostartServiceInstaller).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";
        string serviceExe;
        try
        {
            serviceExe = noStage ? Path.GetFullPath(sourceExe) : StageExecutable(sourceExe, version, log);
        }
        catch (Exception ex)
        {
            return AutostartInstallResult.Fail($"部署到稳定目录失败: {ex.Message}");
        }
        if (!IsSafeServiceBinaryPath(serviceExe, out string? pathError))
        {
            return AutostartInstallResult.Fail(pathError ?? "服务二进制路径不安全");
        }
        string binaryPath = $"\"{serviceExe}\" --service --config \"{configPath}\" --owner-sid \"{ownerSid}\" --instance \"{instanceHash}\"";
        log?.Invoke($"[broker] 注册服务 {ServiceConstants.ServiceName}: exe={serviceExe} config={configPath}");

        ServiceQueryResult prior = Query();
        if (prior.Installed && prior.Win32Error != 0)
        {
            return AutostartInstallResult.Fail($"查询已有服务配置失败 Win32={prior.Win32Error}", prior.Win32Error);
        }
        bool existed = prior.Installed;
        bool wasRunning = existed && prior.IsRunning;
        if (wasRunning)
        {
            log?.Invoke($"[broker] 检测到运行中的已有服务，先停止以切换到新版本二进制（旧路径={prior.BinaryPath}）");
            string? stopError = StopExistingService(TimeSpan.FromSeconds(15), out uint stateAfterStop);
            if (stopError is not null)
            {
                return AutostartInstallResult.Fail($"停止旧服务失败，未修改配置: {stopError}", 0, StateName(stateAfterStop));
            }
        }

        IntPtr scm = OpenSCManagerW(null, null, ServiceConstants.ScManagerConnect | ServiceConstants.ScManagerCreateService);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return AutostartInstallResult.Fail($"OpenSCManager 失败 Win32={err} ({new Win32Exception(err).Message})", err);
        }
        IntPtr service = IntPtr.Zero;
        bool createdNew = false;
        try
        {
            if (!existed)
            {
                service = CreateServiceW(
                    scm, ServiceConstants.ServiceName, ServiceConstants.DisplayName, ServiceConstants.ServiceAllAccess,
                    ServiceConstants.ServiceWin32OwnProcess, ServiceConstants.ServiceAutoStart, ServiceConstants.ServiceErrorNormal,
                    binaryPath, null, IntPtr.Zero, null, "LocalSystem", null);
                if (service != IntPtr.Zero)
                {
                    createdNew = true;
                }
                else
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ServiceConstants.ErrorServiceExists)
                    {
                        existed = true;
                        wasRunning = false;
                    }
                    else
                    {
                        return AutostartInstallResult.Fail($"CreateService 失败 Win32={err} ({new Win32Exception(err).Message})", err);
                    }
                }
            }
            if (!createdNew)
            {
                service = OpenServiceW(scm, ServiceConstants.ServiceName, ServiceConstants.ServiceAllAccess);
                if (service == IntPtr.Zero)
                {
                    int openErr = Marshal.GetLastWin32Error();
                    return AutostartInstallResult.Fail($"OpenService 失败 Win32={openErr}", openErr);
                }
                if (!ChangeServiceConfigW(service,
                        ServiceConstants.ServiceWin32OwnProcess,
                        ServiceConstants.ServiceAutoStart,
                        ServiceConstants.ServiceErrorNormal,
                        binaryPath,
                        null,
                        IntPtr.Zero,
                        null,
                        "LocalSystem",
                        null,
                        ServiceConstants.DisplayName))
                {
                    int cfgErr = Marshal.GetLastWin32Error();
                    RollbackInstall(createdNew, service, prior, wasRunning, log);
                    return AutostartInstallResult.Fail($"ChangeServiceConfig 失败 Win32={cfgErr}", cfgErr);
                }
            }
            SetDescription(service);
            SetFailureActions(service);
            if (!StartServiceW(service, 0, IntPtr.Zero))
            {
                int startErr = Marshal.GetLastWin32Error();
                if (startErr != ServiceConstants.ErrorServiceAlreadyRunning)
                {
                    RollbackInstall(createdNew, service, prior, wasRunning, log);
                    return AutostartInstallResult.Fail($"StartService 失败 Win32={startErr} ({new Win32Exception(startErr).Message})", startErr, "STOPPED");
                }
            }
            string? runningError = WaitForState(service, ServiceConstants.Running, TimeSpan.FromSeconds(15), out uint state);
            if (runningError is not null)
            {
                RollbackInstall(createdNew, service, prior, wasRunning, log);
                return AutostartInstallResult.Fail(runningError, 0, StateName(state));
            }
            WriteMetadata(configPath, ownerSid, instanceHash, version);
            bool legacyRemoved = LegacyTaskMigration.Delete();
            if (legacyRemoved)
            {
                log?.Invoke("[broker] 已清理旧计划任务 P2PRemote-HostAgent");
            }
            return new AutostartInstallResult { Ok = true, ServiceState = "RUNNING", BinaryPath = binaryPath };
        }
        finally
        {
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
            }
            CloseServiceHandle(scm);
        }
    }

    /// <summary>检测旧版 P2PRemote 本机 Host 互斥锁（Local\P2PRemote.Host.&lt;hash12&gt;）是否仍被占用。</summary>
    public static bool HasLegacyHostMutex(string configPath)
    {
        try
        {
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(configPath))))[..12];
            string name = "P2PRemote.Host." + hash;
            if (Mutex.TryOpenExisting(name, out Mutex? existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsServiceInstalled()
    {
        ServiceQueryResult q = Query();
        return q.Installed && q.Win32Error == 0;
    }

    /// <summary>
    /// 服务版本原子更新：校验并部署新版本单文件到受保护 versions 目录 → 停服务 → 切换 binaryPath → 启动 →
    /// 等待控制管道健康检查（15s）→ 失败回滚旧 binaryPath 并重启旧版本；不触碰用户目录、不删除服务对象。
    /// </summary>
    public static AutostartInstallResult UpdateServiceBinary(
        string packagePath,
        string version,
        string expectedSha256,
        string configPath,
        string ownerSid,
        string instanceHash,
        Action<string>? log)
    {
        if (!OperatingSystem.IsWindows())
        {
            return AutostartInstallResult.Fail("仅支持 Windows");
        }
        try
        {
            packagePath = Path.GetFullPath(packagePath);
            if (!File.Exists(packagePath) || ProgramDataSecurity.IsPathReparsePoint(packagePath))
            {
                return AutostartInstallResult.Fail("更新包不存在或为非法重解析点");
            }
            var sha = System.Security.Cryptography.SHA256.Create();
            string actual;
            using (sha)
            {
                actual = Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(packagePath))).ToLowerInvariant();
            }
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return AutostartInstallResult.Fail("更新包 SHA-256 与清单不一致");
            }
            ProgramDataSecurity.EnsureRoot(ownerSid);
            ServiceQueryResult prior = Query();
            if (!prior.Installed)
            {
                return new AutostartInstallResult { Ok = true, ServiceState = "NOT_INSTALLED" };
            }
            if (string.IsNullOrWhiteSpace(prior.BinaryPath))
            {
                return AutostartInstallResult.Fail("既有服务缺少 binaryPath，拒绝更新");
            }
            string oldExe = ExtractExecutablePathFromCommandLine(prior.BinaryPath);
            string oldArgs = prior.BinaryPath.StartsWith('"') && prior.BinaryPath.IndexOf('"', 1) is int end && end > 0
                ? prior.BinaryPath[(end + 1)..].TrimStart()
                : (prior.BinaryPath.IndexOf(' ') is int sp && sp > 0 ? prior.BinaryPath[sp..].TrimStart() : string.Empty);
            string newExe;
            try
            {
                newExe = StageSingleFile(packagePath, version, log);
            }
            catch (Exception ex)
            {
                return AutostartInstallResult.Fail($"部署新版本失败: {ex.Message}");
            }
            if (!IsSafeServiceBinaryPath(newExe, out string? pathError))
            {
                return AutostartInstallResult.Fail(pathError ?? "新版本二进制路径不安全");
            }
            string newBinaryPath = $"\"{newExe}\" {oldArgs}".TrimEnd();
            log?.Invoke($"[broker][update] 更新服务二进制: {oldExe} -> {newExe}");

            string? stopError = StopExistingService(TimeSpan.FromSeconds(15), out uint stateAfterStop);
            if (stopError is not null)
            {
                return AutostartInstallResult.Fail($"停止服务失败: {stopError}", 0, StateName(stateAfterStop));
            }
            IntPtr scm = OpenSCManagerW(null, null, ServiceConstants.ScManagerConnect);
            if (scm == IntPtr.Zero)
            {
                return AutostartInstallResult.Fail($"OpenSCManager 失败 Win32={Marshal.GetLastWin32Error()}");
            }
            IntPtr service = IntPtr.Zero;
            try
            {
                service = OpenServiceW(scm, ServiceConstants.ServiceName, ServiceConstants.ServiceAllAccess);
                if (service == IntPtr.Zero)
                {
                    return AutostartInstallResult.Fail($"OpenService 失败 Win32={Marshal.GetLastWin32Error()}");
                }
                if (!ChangeServiceConfigW(service, ServiceConstants.ServiceWin32OwnProcess, ServiceConstants.ServiceAutoStart,
                        ServiceConstants.ServiceErrorNormal, newBinaryPath, null, IntPtr.Zero, null, "LocalSystem", null, null))
                {
                    int err = Marshal.GetLastWin32Error();
                    TryRestartOldService(service, prior.BinaryPath, log);
                    return AutostartInstallResult.Fail($"切换服务二进制失败 Win32={err}，已保持/重启旧版本", err);
                }
                if (!StartServiceW(service, 0, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ServiceConstants.ErrorServiceAlreadyRunning)
                    {
                        TryRestartOldService(service, prior.BinaryPath, log);
                        return AutostartInstallResult.Fail($"启动新版本服务失败 Win32={err}，已回滚旧版本", err);
                    }
                }
                string? runError = WaitForState(service, ServiceConstants.Running, TimeSpan.FromSeconds(15), out uint state);
                if (runError is not null)
                {
                    TryRestartOldService(service, prior.BinaryPath, log);
                    return AutostartInstallResult.Fail($"新版本服务未进入 RUNNING: {runError}，已回滚旧版本", 0, StateName(state));
                }
                // 应用层健康检查：控制管道可读且服务已接管（非 STANDBY/UNKNOWN）。
                ServiceStatusSnapshot? health = null;
                for (int i = 0; i < 15; i++)
                {
                    health = ServiceControlClient.GetStatusAsync(instanceHash, TimeSpan.FromMilliseconds(800)).GetAwaiter().GetResult();
                    if (health is not null
                        && !string.Equals(health.ServiceState, "STANDBY", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(health.ServiceState, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    Thread.Sleep(1000);
                }
                if (health is null)
                {
                    log?.Invoke("[broker][update] 新版本服务健康检查失败（控制管道无响应），回滚旧版本");
                    TryRestartOldService(service, prior.BinaryPath, log);
                    return AutostartInstallResult.Fail("新版本服务健康检查失败，已回滚旧版本");
                }
                try
                {
                    string? dir = Path.GetDirectoryName(ProgramDataSecurity.RootDirectory + Path.DirectorySeparatorChar + "service.json");
                    WriteMetadata(configPath, ownerSid, instanceHash, version);
                }
                catch
                {
                }
                log?.Invoke($"[broker][update] 服务更新成功 v{version}，健康状态 service={health.ServiceState} helper={health.HelperState}");
                return new AutostartInstallResult { Ok = true, ServiceState = "RUNNING", BinaryPath = newBinaryPath };
            }
            finally
            {
                if (service != IntPtr.Zero)
                {
                    CloseServiceHandle(service);
                }
                CloseServiceHandle(scm);
            }
        }
        catch (Exception ex)
        {
            return AutostartInstallResult.Fail($"服务更新异常: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TryRestartOldService(IntPtr service, string? oldBinaryPath, Action<string>? log)
    {
        try
        {
            IntPtr status = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceStatus>());
            try
            {
                ControlService(service, ServiceConstants.ControlStop, status);
            }
            finally
            {
                Marshal.FreeHGlobal(status);
            }
            WaitForState(service, ServiceConstants.Stopped, TimeSpan.FromSeconds(8), out _);
            if (!string.IsNullOrWhiteSpace(oldBinaryPath))
            {
                ChangeServiceConfigW(service, ServiceConstants.ServiceWin32OwnProcess, ServiceConstants.ServiceAutoStart,
                    ServiceConstants.ServiceErrorNormal, oldBinaryPath, null, IntPtr.Zero, null, "LocalSystem", null, null);
            }
            StartServiceW(service, 0, IntPtr.Zero);
            log?.Invoke("[broker][update] 已回滚并重启旧版本服务");
        }
        catch (Exception ex)
        {
            log?.Invoke($"[broker][update] 回滚旧版本失败: {ex.Message}");
        }
    }

    private static string ExtractExecutablePathFromCommandLine(string binaryPath)
    {
        string trimmed = binaryPath.Trim();
        if (trimmed.StartsWith('"'))
        {
            int end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : trimmed.Trim('"');
        }
        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    private static string StageSingleFile(string packagePath, string version, Action<string>? log)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string versionsRoot = Path.Combine(programFiles, "P2PRemote", "versions");
        ProgramDataSecurity.EnsureRoot(null);
        ProgramDataSecurity.EnsureDirectory(Path.Combine(programFiles, "P2PRemote"), null, false);
        ProgramDataSecurity.EnsureDirectory(versionsRoot, null, false);
        string targetDir = Path.Combine(versionsRoot, version);
        string targetExe = Path.Combine(targetDir, Path.GetFileName(packagePath));
        if (Directory.Exists(targetDir))
        {
            string existingExe = Path.Combine(targetDir, "P2PRemote.App.exe");
            if (File.Exists(existingExe) && Sha256Match(packagePath, existingExe))
            {
                return existingExe;
            }
            throw new InvalidOperationException($"目标版本目录已存在且二进制不一致: {targetDir}");
        }
        string stagingDir = Path.Combine(versionsRoot, $"{version}.staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        ProgramDataSecurity.EnsureDirectory(stagingDir, null, false);
        try
        {
            string stagedExe = Path.Combine(stagingDir, Path.GetFileName(packagePath));
            File.Copy(packagePath, stagedExe, overwrite: true);
            ProgramDataSecurity.SecureFile(stagedExe);
            if (!Sha256Match(packagePath, stagedExe))
            {
                throw new InvalidOperationException("复制后哈希校验失败");
            }
            Directory.Move(stagingDir, targetDir);
            ProgramDataSecurity.EnsureDirectory(targetDir, null, false);
            log?.Invoke($"[broker][update] 已部署新版本到 {targetDir}");
            return Path.Combine(targetDir, Path.GetFileName(packagePath));
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    private static string? StopExistingService(TimeSpan timeout, out uint lastState)
    {
        lastState = 0;
        IntPtr scm = OpenSCManagerW(null, null, ServiceConstants.ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return $"OpenSCManager 失败 Win32={Marshal.GetLastWin32Error()}";
        }
        try
        {
            IntPtr service = OpenServiceW(scm, ServiceConstants.ServiceName, ServiceConstants.ServiceStop | ServiceConstants.ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return $"OpenService(停止) 失败 Win32={Marshal.GetLastWin32Error()}";
            }
            try
            {
                int statusSize = Marshal.SizeOf<ServiceStatus>();
                IntPtr statusPtr = Marshal.AllocHGlobal(statusSize);
                try
                {
                    if (!ControlService(service, ServiceConstants.ControlStop, statusPtr))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 1062 && err != 1061)
                        {
                            return $"ControlService(STOP) 失败 Win32={err}";
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(statusPtr);
                }
                return WaitForState(service, ServiceConstants.Stopped, timeout, out lastState);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static AutostartInstallResult Uninstall(Action<string>? log)
    {
        if (!OperatingSystem.IsWindows())
        {
            return AutostartInstallResult.Fail("仅支持 Windows");
        }
        IntPtr scm = OpenSCManagerW(null, null, ServiceConstants.ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return AutostartInstallResult.Fail($"OpenSCManager 失败 Win32={err}", err);
        }
        try
        {
            IntPtr service = OpenServiceW(scm, ServiceConstants.ServiceName,
                ServiceConstants.ServiceStop | ServiceConstants.ServiceQueryStatus | ServiceConstants.Delete);
            if (service == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ServiceConstants.ErrorServiceDoesNotExist)
                {
                    DeleteMetadata();
                    LegacyTaskMigration.Delete();
                    return new AutostartInstallResult { Ok = true, ServiceState = "NOT_INSTALLED" };
                }
                return AutostartInstallResult.Fail($"OpenService 失败 Win32={err}", err);
            }
            try
            {
                int statusSize = Marshal.SizeOf<ServiceStatusProcess>();
                IntPtr statusPtr = Marshal.AllocHGlobal(statusSize);
                uint currentState = 0;
                bool queried = false;
                try
                {
                    if (QueryServiceStatusEx(service, ServiceConstants.ScStatusProcessInfo, statusPtr, statusSize, out _))
                    {
                        currentState = Marshal.PtrToStructure<ServiceStatusProcess>(statusPtr).CurrentState;
                        queried = true;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(statusPtr);
                }
                if (!queried)
                {
                    int qErr = Marshal.GetLastWin32Error();
                    return AutostartInstallResult.Fail($"QueryServiceStatusEx 失败 Win32={qErr}，不执行删除", qErr);
                }
                if (currentState != ServiceConstants.Stopped)
                {
                    if (currentState != ServiceConstants.StopPending)
                    {
                        IntPtr controlStatus = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceStatus>());
                        try
                        {
                            if (!ControlService(service, ServiceConstants.ControlStop, controlStatus))
                            {
                                int stopErr = Marshal.GetLastWin32Error();
                                if (stopErr != 1062 && stopErr != 1061)
                                {
                                    return AutostartInstallResult.Fail($"ControlService(STOP) 失败 Win32={stopErr}", stopErr, StateName(currentState));
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(controlStatus);
                        }
                    }
                    string? stopError = WaitForState(service, ServiceConstants.Stopped, TimeSpan.FromSeconds(10), out uint state);
                    if (stopError is not null)
                    {
                        return AutostartInstallResult.Fail($"停止服务失败，未删除服务: {stopError}", 0, StateName(state));
                    }
                }
                if (!DeleteService(service))
                {
                    int delErr = Marshal.GetLastWin32Error();
                    string hint = delErr == ServiceConstants.ErrorServiceMarkedForDelete
                        ? "服务已标记待删除（请重启或关闭仍占用服务的进程后重试）"
                        : new Win32Exception(delErr).Message;
                    return AutostartInstallResult.Fail($"DeleteService 失败 Win32={delErr} ({hint})", delErr);
                }
                DeleteMetadata();
                bool legacyRemoved = LegacyTaskMigration.Delete();
                if (legacyRemoved)
                {
                    log?.Invoke("[broker] 已清理旧计划任务 P2PRemote-HostAgent");
                }
                return new AutostartInstallResult { Ok = true, ServiceState = "STOPPED" };
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static void RollbackInstall(bool createdNew, IntPtr service, ServiceQueryResult prior, bool wasRunning, Action<string>? log)
    {
        try
        {
            IntPtr status = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceStatus>());
            try
            {
                ControlService(service, ServiceConstants.ControlStop, status);
            }
            finally
            {
                Marshal.FreeHGlobal(status);
            }
            WaitForState(service, ServiceConstants.Stopped, TimeSpan.FromSeconds(5), out _);
            if (createdNew)
            {
                DeleteService(service);
                log?.Invoke("[broker] 安装失败已回滚：停止并删除本次新建服务");
                return;
            }
            string startName = string.IsNullOrWhiteSpace(prior.AccountName) || prior.LocalSystemAccount ? "LocalSystem" : prior.AccountName!;
            uint startType = prior.StartType == 0 ? ServiceConstants.ServiceAutoStart : prior.StartType;
            uint serviceType = prior.ServiceType == 0 ? ServiceConstants.ServiceWin32OwnProcess : prior.ServiceType;
            ChangeServiceConfigW(service, serviceType, startType, ServiceConstants.ServiceErrorNormal,
                prior.BinaryPath, null, IntPtr.Zero, null, startName, null, prior.DisplayName);
            if (wasRunning)
            {
                StartServiceW(service, 0, IntPtr.Zero);
            }
            log?.Invoke($"[broker] 安装失败已回滚：恢复既有服务配置（旧路径={prior.BinaryPath}, wasRunning={wasRunning}）");
        }
        catch (Exception ex)
        {
            log?.Invoke($"[broker] 回滚既有服务配置失败: {ex.Message}");
        }
    }

    public static bool IsSafeServiceBinaryPath(string exePath, out string? error)
    {
        error = null;
        string full;
        try
        {
            full = Path.GetFullPath(exePath);
        }
        catch (Exception ex)
        {
            error = $"服务二进制路径非法: {ex.Message}";
            return false;
        }
        if (!File.Exists(full))
        {
            error = $"服务二进制不存在: {full}";
            return false;
        }
        if (ProgramDataSecurity.IsPathReparsePoint(full))
        {
            error = "服务二进制不能是重解析点/符号链接";
            return false;
        }
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string versionsRoot = Path.Combine(programFiles, "P2PRemote", "versions") + Path.DirectorySeparatorChar;
        if (!full.StartsWith(versionsRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = $"服务二进制必须位于受保护目录 {versionsRoot}（拒绝用户可写路径）";
            return false;
        }
        string? directory = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(directory) || !ProgramDataSecurity.IsDirectoryAdminOnlyWritable(directory))
        {
            error = $"服务二进制目录 ACL 允许非管理员/SYSTEM 写入: {directory}";
            return false;
        }
        if (!ProgramDataSecurity.IsFileSafeForSystemRead(full))
        {
            error = "服务二进制文件所有者/ACL 不安全（仅 Administrators/SYSTEM 可写）";
            return false;
        }
        return true;
    }

    private static string? WaitForState(IntPtr service, uint desiredState, TimeSpan timeout, out uint lastState)
    {
        lastState = 0;
        var sw = Stopwatch.StartNew();
        int statusSize = Marshal.SizeOf<ServiceStatusProcess>();
        IntPtr statusPtr = Marshal.AllocHGlobal(statusSize);
        try
        {
            while (true)
            {
                if (QueryServiceStatusEx(service, ServiceConstants.ScStatusProcessInfo, statusPtr, statusSize, out _))
                {
                    var ssp = Marshal.PtrToStructure<ServiceStatusProcess>(statusPtr);
                    lastState = ssp.CurrentState;
                    if (lastState == desiredState)
                    {
                        return null;
                    }
                }
                if (sw.Elapsed >= timeout)
                {
                    return $"等待服务状态 {StateName(desiredState)} 超时（当前 {StateName(lastState)}）";
                }
                Thread.Sleep(250);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(statusPtr);
        }
    }

    private static string StateName(uint state) => state switch
    {
        ServiceConstants.Stopped => "STOPPED",
        ServiceConstants.StartPending => "START_PENDING",
        ServiceConstants.StopPending => "STOP_PENDING",
        ServiceConstants.Running => "RUNNING",
        ServiceConstants.ContinuePending => "CONTINUE_PENDING",
        ServiceConstants.PausePending => "PAUSE_PENDING",
        ServiceConstants.Paused => "PAUSED",
        _ => $"UNKNOWN({state})",
    };

    private static void SetDescription(IntPtr service)
    {
        IntPtr text = Marshal.StringToHGlobalUni(ServiceConstants.Description);
        IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceDescription>());
        try
        {
            var desc = new ServiceDescription { Description = text };
            Marshal.StructureToPtr(desc, buffer, false);
            ChangeServiceConfig2W(service, ServiceConstants.ServiceConfigDescription, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(text);
        }
    }

    private static void SetFailureActions(IntPtr service)
    {
        uint[] delays = { 5000, 15000, 30000 };
        int actionSize = Marshal.SizeOf<ScAction>();
        IntPtr actions = Marshal.AllocHGlobal(actionSize * delays.Length);
        IntPtr fields = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceFailureActions>());
        IntPtr flag = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            for (int i = 0; i < delays.Length; i++)
            {
                var action = new ScAction { Type = 1, Delay = delays[i] }; // SC_ACTION_RESTART
                Marshal.StructureToPtr(action, actions + i * actionSize, false);
            }
            var sfa = new ServiceFailureActions
            {
                ResetPeriod = 86400,
                RebootMsg = IntPtr.Zero,
                Command = IntPtr.Zero,
                ActionsCount = (uint)delays.Length,
                Actions = actions,
            };
            Marshal.StructureToPtr(sfa, fields, false);
            ChangeServiceConfig2W(service, ServiceConstants.ServiceConfigFailureActions, fields);
            Marshal.WriteInt32(flag, 0);
            ChangeServiceConfig2W(service, ServiceConstants.ServiceConfigFailureActionsFlag, flag);
        }
        finally
        {
            Marshal.FreeHGlobal(fields);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(flag);
        }
    }

    private static string StageExecutable(string sourceExe, string version, Action<string>? log)
    {
        sourceExe = Path.GetFullPath(sourceExe);
        string sourceDir = Path.GetDirectoryName(sourceExe) ?? AppContext.BaseDirectory;
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string root = Path.Combine(programFiles, "P2PRemote");
        string versionsRoot = Path.Combine(root, "versions");
        string targetDir = Path.Combine(versionsRoot, version);
        if (string.Equals(Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            return sourceExe;
        }
        ProgramDataSecurity.EnsureDirectory(root, null, allowOwnerWriteToDirectory: false);
        ProgramDataSecurity.EnsureDirectory(versionsRoot, null, allowOwnerWriteToDirectory: false);
        List<string> files = CollectPublishFiles(sourceExe, sourceDir);
        if (files.Count == 0)
        {
            throw new InvalidOperationException("未识别到可部署的发布文件");
        }
        string stagingDir = Path.Combine(versionsRoot, $"{version}.staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        ProgramDataSecurity.EnsureDirectory(stagingDir, null, allowOwnerWriteToDirectory: false);
        try
        {
            foreach (string file in files)
            {
                string relative = Path.GetRelativePath(sourceDir, file);
                string dest = Path.Combine(stagingDir, relative);
                string? destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }
                File.Copy(file, dest, overwrite: true);
                ProgramDataSecurity.SecureFile(dest);
            }
            string stagedExe = Path.Combine(stagingDir, Path.GetFileName(sourceExe));
            if (!File.Exists(stagedExe) || !Sha256Match(sourceExe, stagedExe))
            {
                throw new InvalidOperationException("部署校验失败：复制后的可执行文件哈希与源文件不一致");
            }
            if (Directory.Exists(targetDir))
            {
                string existingExe = Path.Combine(targetDir, Path.GetFileName(sourceExe));
                if (File.Exists(existingExe) && Sha256Match(sourceExe, existingExe))
                {
                    TryDeleteDirectory(stagingDir);
                    return existingExe;
                }
                TryDeleteDirectory(stagingDir);
                throw new InvalidOperationException($"目标版本目录已存在且二进制不一致: {targetDir}（请升级版本号，避免覆盖运行中的服务二进制）");
            }
            Directory.Move(stagingDir, targetDir);
            ProgramDataSecurity.EnsureDirectory(targetDir, null, allowOwnerWriteToDirectory: false);
            log?.Invoke($"[broker] 已原子部署到稳定目录 {targetDir}（文件数 {files.Count}）");
            return Path.Combine(targetDir, Path.GetFileName(sourceExe));
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    private static List<string> CollectPublishFiles(string sourceExe, string sourceDir)
    {
        var result = new List<string> { sourceExe };
        bool singleFile = string.IsNullOrEmpty(typeof(AutostartServiceInstaller).Assembly.Location);
        if (singleFile)
        {
            // 单文件自包含发布：仅复制当前 exe，绝不递归复制所在目录（避免把用户文件带入 Program Files）。
            return result;
        }
        string baseName = Path.GetFileNameWithoutExtension(sourceExe);
        string depsPath = Path.Combine(sourceDir, baseName + ".deps.json");
        string runtimeConfigPath = Path.Combine(sourceDir, baseName + ".runtimeconfig.json");
        if (File.Exists(depsPath))
        {
            result.Add(depsPath);
        }
        if (File.Exists(runtimeConfigPath))
        {
            result.Add(runtimeConfigPath);
        }
        if (File.Exists(depsPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(depsPath));
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (doc.RootElement.TryGetProperty("targets", out JsonElement targets))
                {
                    foreach (JsonProperty target in targets.EnumerateObject())
                    {
                        foreach (JsonProperty lib in target.Value.EnumerateObject())
                        {
                            if (lib.Value.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }
                            foreach (string section in new[] { "runtime", "native" })
                            {
                                if (!lib.Value.TryGetProperty(section, out JsonElement files) || files.ValueKind != JsonValueKind.Object)
                                {
                                    continue;
                                }
                                foreach (JsonProperty file in files.EnumerateObject())
                                {
                                    string rel = file.Name.Replace('/', Path.DirectorySeparatorChar);
                                    string candidate = Path.Combine(sourceDir, rel);
                                    if (File.Exists(candidate))
                                    {
                                        names.Add(candidate);
                                    }
                                    else
                                    {
                                        string flat = Path.Combine(sourceDir, Path.GetFileName(rel));
                                        if (File.Exists(flat))
                                        {
                                            names.Add(flat);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                result.AddRange(names);
            }
            catch
            {
                // 解析失败时仅复制主 exe 与已知配置文件（不递归目录）。
            }
        }
        return result.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool Sha256Match(string a, string b)
    {
        try
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] ha = sha.ComputeHash(File.ReadAllBytes(a));
            byte[] hb = sha.ComputeHash(File.ReadAllBytes(b));
            return ha.AsSpan().SequenceEqual(hb);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    public sealed class ServiceMetadata
    {
        [JsonPropertyName("configPath")] public string ConfigPath { get; set; } = string.Empty;
        [JsonPropertyName("ownerSid")] public string OwnerSid { get; set; } = string.Empty;
        [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
        [JsonPropertyName("instanceHash")] public string InstanceHash { get; set; } = string.Empty;
        [JsonPropertyName("installedAt")] public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
    }

    private static string MetadataPath
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            return Path.Combine(root, "P2PRemote", "service.json");
        }
    }

    private static void WriteMetadata(string configPath, string ownerSid, string instanceHash, string version)
    {
        try
        {
            string path = MetadataPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            ProgramDataSecurity.EnsureRoot(ownerSid);
            string json = JsonSerializer.Serialize(new ServiceMetadata
            {
                ConfigPath = configPath,
                OwnerSid = ownerSid,
                Version = version,
                InstanceHash = instanceHash,
            }, new JsonSerializerOptions { WriteIndented = true });
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            ProgramDataSecurity.SecureFile(tmp);
            File.Move(tmp, path, overwrite: true);
            ProgramDataSecurity.SecureFile(path);
        }
        catch
        {
        }
    }

    private static void DeleteMetadata()
    {
        try
        {
            if (File.Exists(MetadataPath))
            {
                File.Delete(MetadataPath);
            }
        }
        catch
        {
        }
    }

    public static string? WriteLastBrokerError(string? message, string? ownerSid = null)
    {
        try
        {
            string dir = ProgramDataSecurity.RootDirectory;
            ProgramDataSecurity.EnsureRoot(ownerSid);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "last-broker-error.txt");
            if (string.IsNullOrEmpty(message))
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            else
            {
                File.WriteAllText(path, message, Encoding.UTF8);
                ProgramDataSecurity.SecureFile(path, ownerSid);
            }
            return path;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>旧 AtLogOn 计划任务 P2PRemote-HostAgent 检测/清理（Task Scheduler COM，不解析本地化 schtasks 文本）。</summary>
internal static class LegacyTaskMigration
{
    public const string TaskName = "P2PRemote-HostAgent";

    public static bool Exists()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            Type? type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is not null)
            {
                dynamic service = Activator.CreateInstance(type)!;
                service.Connect();
                dynamic folder = service.GetFolder("\\");
                try
                {
                    dynamic _ = folder.GetTask(TaskName);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }
        catch
        {
        }
        try
        {
            string taskFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks", TaskName);
            return File.Exists(taskFile);
        }
        catch
        {
            return false;
        }
    }

    public static bool Delete()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            Type? type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                return false;
            }
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            try
            {
                folder.DeleteTask(TaskName, 0);
                return true;
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public static string CurrentUserSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
