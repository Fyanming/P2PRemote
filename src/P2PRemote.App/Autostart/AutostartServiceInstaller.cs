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
        string binaryPath = $"\"{serviceExe}\" --service --config \"{configPath}\" --owner-sid \"{ownerSid}\" --instance \"{instanceHash}\"";
        log?.Invoke($"[broker] 注册服务 {ServiceConstants.ServiceName}: exe={serviceExe} config={configPath}");

        IntPtr scm = OpenSCManagerW(null, null, ServiceConstants.ScManagerConnect | ServiceConstants.ScManagerCreateService);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return AutostartInstallResult.Fail($"OpenSCManager 失败 Win32={err} ({new Win32Exception(err).Message})", err);
        }
        IntPtr service = IntPtr.Zero;
        try
        {
            service = CreateServiceW(
                scm, ServiceConstants.ServiceName, ServiceConstants.DisplayName, ServiceConstants.ServiceAllAccess,
                ServiceConstants.ServiceWin32OwnProcess, ServiceConstants.ServiceAutoStart, ServiceConstants.ServiceErrorNormal,
                binaryPath, null, IntPtr.Zero, null, "LocalSystem", null);
            if (service == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ServiceConstants.ErrorServiceExists)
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
                        return AutostartInstallResult.Fail($"ChangeServiceConfig 失败 Win32={cfgErr}", cfgErr);
                    }
                }
                else
                {
                    return AutostartInstallResult.Fail($"CreateService 失败 Win32={err} ({new Win32Exception(err).Message})", err);
                }
            }
            SetDescription(service);
            SetFailureActions(service);
            if (!StartServiceW(service, 0, IntPtr.Zero))
            {
                int startErr = Marshal.GetLastWin32Error();
                if (startErr != ServiceConstants.ErrorServiceAlreadyRunning)
                {
                    RollbackService(scm, service, log);
                    return AutostartInstallResult.Fail($"StartService 失败 Win32={startErr} ({new Win32Exception(startErr).Message})", startErr, "STOPPED");
                }
            }
            string? runningError = WaitForState(service, ServiceConstants.Running, TimeSpan.FromSeconds(15), out uint state);
            if (runningError is not null)
            {
                RollbackService(scm, service, log);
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
        bool legacyRemoved = LegacyTaskMigration.Delete();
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
                    return new AutostartInstallResult { Ok = true, ServiceState = "NOT_INSTALLED" };
                }
                return AutostartInstallResult.Fail($"OpenService 失败 Win32={err}", err);
            }
            try
            {
                int statusSize = Marshal.SizeOf<ServiceStatusProcess>();
                IntPtr statusPtr = Marshal.AllocHGlobal(statusSize);
                try
                {
                    if (QueryServiceStatusEx(service, ServiceConstants.ScStatusProcessInfo, statusPtr, statusSize, out _))
                    {
                        var ssp = Marshal.PtrToStructure<ServiceStatusProcess>(statusPtr);
                        if (ssp.CurrentState != ServiceConstants.Stopped)
                        {
                            IntPtr controlStatus = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceStatus>());
                            try
                            {
                                ControlService(service, ServiceConstants.ControlStop, controlStatus);
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(controlStatus);
                            }
                            string? stopError = WaitForState(service, ServiceConstants.Stopped, TimeSpan.FromSeconds(10), out uint state);
                            if (stopError is not null)
                            {
                                return AutostartInstallResult.Fail(stopError, 0, StateName(state));
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(statusPtr);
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

    private static void RollbackService(IntPtr scm, IntPtr service, Action<string>? log)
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
            DeleteService(service);
            log?.Invoke("[broker] 安装失败已回滚（停止并删除服务）");
        }
        catch
        {
        }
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
        string sourceDir = Path.GetDirectoryName(sourceExe) ?? AppContext.BaseDirectory;
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string targetDir = Path.Combine(programFiles, "P2PRemote", "versions", version);
        if (string.Equals(Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(sourceExe);
        }
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDir, file);
            string dest = Path.Combine(targetDir, relative);
            string? destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }
            File.Copy(file, dest, overwrite: true);
        }
        log?.Invoke($"[broker] 已部署到稳定目录 {targetDir}");
        return Path.Combine(targetDir, Path.GetFileName(sourceExe));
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
            string json = JsonSerializer.Serialize(new ServiceMetadata
            {
                ConfigPath = configPath,
                OwnerSid = ownerSid,
                Version = version,
                InstanceHash = instanceHash,
            }, new JsonSerializerOptions { WriteIndented = true });
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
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

    public static string? WriteLastBrokerError(string? message)
    {
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            string dir = Path.Combine(root, "P2PRemote");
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
