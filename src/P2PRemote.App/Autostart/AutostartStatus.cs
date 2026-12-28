using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace P2PRemote.App.Autostart;

public enum AutostartState
{
    Unknown = 0,
    Off = 1,
    Starting = 2,
    On = 3,
    NeedsAttention = 4,
    LegacyTaskPresent = 5,
    Misconfigured = 6,
}

public sealed class AutostartStatus
{
    public AutostartState State { get; init; } = AutostartState.Unknown;
    public bool ServiceInstalled { get; init; }
    public bool StartTypeAuto { get; init; }
    public bool LocalSystemAccount { get; init; }
    public bool Running { get; init; }
    public bool LegacyTaskPresent { get; init; }
    public bool Outdated { get; init; }
    public string ServiceStateName { get; init; } = "UNKNOWN";
    public string? BinaryPath { get; init; }
    public string? Error { get; init; }
    public ServiceStatusSnapshot? ServiceStatus { get; init; }
    public string StatusText { get; init; } = "状态未知";
    public string DetailText { get; init; } = string.Empty;
    public string PrimaryActionText => State is AutostartState.On or AutostartState.NeedsAttention or AutostartState.Misconfigured or AutostartState.Starting
        ? "关闭开机自启"
        : "开启开机自启";
    public bool IsEnabled => State is AutostartState.On;
}

public sealed class AutostartOperationResult
{
    public bool Ok { get; init; }
    public bool Cancelled { get; init; }
    public int ExitCode { get; init; }
    public string? Error { get; init; }

    public static AutostartOperationResult Success() => new() { Ok = true, ExitCode = 0 };
    public static AutostartOperationResult Cancel() => new() { Ok = false, Cancelled = true, Error = "已取消（UAC 未授权）" };
    public static AutostartOperationResult Fail(string error, int exitCode = -1) => new() { Ok = false, Error = error, ExitCode = exitCode };
}

public sealed record ServiceUpdateResult(bool Handled, bool Ok, bool Cancelled = false, string? Error = null);

public interface IAutostartService
{
    Task<AutostartStatus> ReadAsync(CancellationToken ct = default);
    Task<AutostartOperationResult> InstallAsync(CancellationToken ct = default);
    Task<AutostartOperationResult> UninstallAsync(CancellationToken ct = default);
}

/// <summary>非提权 UI 状态回读：SCM QueryServiceStatusEx/QueryServiceConfigW + 控制管道 + 旧任务检测，失败显示 Unknown 不假定成功。</summary>
public static class AutostartStatusReader
{
    public static async Task<AutostartStatus> ReadAsync(string instanceHash, string currentVersion, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new AutostartStatus
            {
                State = AutostartState.Unknown,
                StatusText = "状态未知（仅支持 Windows）",
                DetailText = "开机自启服务仅支持 Windows 客户端",
            };
        }
        bool legacy = LegacyTaskMigration.Exists();
        ServiceQueryResult query;
        try
        {
            query = AutostartServiceInstaller.Query();
        }
        catch (Exception ex)
        {
            return new AutostartStatus
            {
                State = AutostartState.Unknown,
                LegacyTaskPresent = legacy,
                Error = ex.Message,
                StatusText = "状态未知（查询服务失败）",
                DetailText = ex.Message,
            };
        }

        if (!query.Installed)
        {
            if (legacy)
            {
                return new AutostartStatus
                {
                    State = AutostartState.LegacyTaskPresent,
                    LegacyTaskPresent = true,
                    ServiceStateName = "NOT_INSTALLED",
                    StatusText = "检测到旧版登录自启任务",
                    DetailText = "旧计划任务 P2PRemote-HostAgent 仍存在；开启开机自启时将迁移删除并注册 LocalSystem 服务",
                };
            }
            string? err = query.Win32Error != 0 && query.Win32Error != ServiceConstants.ErrorServiceDoesNotExist
                ? $"服务查询失败 Win32={query.Win32Error}"
                : null;
            return new AutostartStatus
            {
                State = err is null ? AutostartState.Off : AutostartState.Unknown,
                ServiceStateName = "NOT_INSTALLED",
                Error = err,
                StatusText = err is null ? "未启用" : "状态未知",
                DetailText = err is null ? "开机自启服务未安装；当前由本机用户会话提供被控端能力" : err,
            };
        }

        bool startTypeAuto = query.StartType == ServiceConstants.ServiceAutoStart;
        bool localSystem = query.LocalSystemAccount;
        bool outdated = false;
        string? outdatedReason = null;
        if (!string.IsNullOrWhiteSpace(query.BinaryPath))
        {
            string? exe = ExtractExecutablePath(query.BinaryPath);
            if (!string.IsNullOrEmpty(exe) && !File.Exists(exe))
            {
                outdated = true;
                outdatedReason = "服务二进制路径不存在";
            }
            else if (!string.IsNullOrEmpty(exe))
            {
                string? serviceVersion = ExtractVersionFromPath(exe);
                if (!string.IsNullOrEmpty(serviceVersion) && !string.IsNullOrEmpty(currentVersion)
                    && !string.Equals(serviceVersion.TrimStart('v', 'V'), currentVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
                {
                    outdated = true;
                    outdatedReason = $"服务版本 v{serviceVersion} 与当前客户端 v{currentVersion} 不一致（需更新服务）";
                }
            }
        }
        string serviceDetail = $"SCM 状态：{query.StateName} · 启动类型：{(startTypeAuto ? "自动" : $"0x{query.StartType:X}")} · 账户：{(localSystem ? "LocalSystem" : query.AccountName ?? "未知")}";

        if (!startTypeAuto || !localSystem)
        {
            return new AutostartStatus
            {
                State = AutostartState.Misconfigured,
                ServiceInstalled = true,
                StartTypeAuto = startTypeAuto,
                LocalSystemAccount = localSystem,
                ServiceStateName = query.StateName,
                BinaryPath = query.BinaryPath,
                LegacyTaskPresent = legacy,
                StatusText = "服务配置异常",
                DetailText = serviceDetail + "（需以 LocalSystem + 自动启动配置；请关闭后重新开启）",
            };
        }
        if (query.State is ServiceConstants.StartPending or ServiceConstants.ContinuePending)
        {
            return new AutostartStatus
            {
                State = AutostartState.Starting,
                ServiceInstalled = true,
                StartTypeAuto = true,
                LocalSystemAccount = true,
                ServiceStateName = query.StateName,
                BinaryPath = query.BinaryPath,
                StatusText = "服务启动中…",
                DetailText = serviceDetail,
            };
        }
        if (!query.IsRunning)
        {
            if (legacy && query.IsStopped)
            {
                return new AutostartStatus
                {
                    State = AutostartState.LegacyTaskPresent,
                    ServiceInstalled = true,
                    StartTypeAuto = true,
                    LocalSystemAccount = true,
                    ServiceStateName = query.StateName,
                    BinaryPath = query.BinaryPath,
                    LegacyTaskPresent = true,
                    StatusText = "服务已停止且检测到旧版登录自启任务",
                    DetailText = serviceDetail + "；旧任务 P2PRemote-HostAgent 仍存在，请重新开启开机自启完成迁移",
                };
            }
            return new AutostartStatus
            {
                State = AutostartState.NeedsAttention,
                ServiceInstalled = true,
                StartTypeAuto = true,
                LocalSystemAccount = true,
                ServiceStateName = query.StateName,
                BinaryPath = query.BinaryPath,
                LegacyTaskPresent = legacy,
                Outdated = outdated,
                Error = outdatedReason,
                StatusText = "服务需要关注",
                DetailText = serviceDetail + (outdatedReason is null ? "；服务未运行" : $"；{outdatedReason}"),
            };
        }

        ServiceStatusSnapshot? serviceStatus = await ServiceControlClient
            .GetStatusAsync(instanceHash, TimeSpan.FromMilliseconds(800), ct)
            .ConfigureAwait(false);
        if (serviceStatus is null)
        {
            return new AutostartStatus
            {
                State = AutostartState.NeedsAttention,
                ServiceInstalled = true,
                StartTypeAuto = true,
                LocalSystemAccount = true,
                Running = true,
                ServiceStateName = query.StateName,
                BinaryPath = query.BinaryPath,
                LegacyTaskPresent = legacy,
                Outdated = outdated,
                Error = "服务控制管道无响应",
                StatusText = "服务需要关注（控制管道无响应）",
                DetailText = serviceDetail + "；无法读取助手状态",
            };
        }

        bool serviceStandby = string.Equals(serviceStatus.ServiceState, "STANDBY", StringComparison.OrdinalIgnoreCase)
            || string.Equals(serviceStatus.ServiceState, "STOPPING", StringComparison.OrdinalIgnoreCase);
        bool helperUnknown = string.Equals(serviceStatus.HelperState, "standby", StringComparison.OrdinalIgnoreCase)
            || string.Equals(serviceStatus.HelperState, "unknown", StringComparison.OrdinalIgnoreCase);
        bool helperFailed = serviceStandby
            || helperUnknown
            || string.Equals(serviceStatus.HelperState, "helper_unavailable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(serviceStatus.HelperState, "no_desktop", StringComparison.OrdinalIgnoreCase)
            || (!serviceStatus.HelperConnected && !string.Equals(serviceStatus.HelperState, "waiting_for_login", StringComparison.OrdinalIgnoreCase));
        string helperDetail = serviceStatus.HelperState switch
        {
            "active" => $"助手已就绪（{serviceStatus.DesktopKind} · {serviceStatus.CaptureSource} · 世代 {serviceStatus.HelperGeneration} · 会话 {serviceStatus.HelperSession}）",
            "waiting_for_login" => $"等待用户登录/无可用桌面（{serviceStatus.HelperReason ?? "无活动控制台会话"}）",
            "switching" => $"正在切换桌面/会话（{serviceStatus.HelperReason ?? "切换中"}）",
            "no_desktop" => $"无可用桌面（{serviceStatus.HelperReason ?? "抓屏不可用"}）",
            "helper_unavailable" => $"助手不可用（{serviceStatus.HelperReason ?? "启动/运行失败"}）",
            "standby" => $"服务待命中（{serviceStatus.LastError ?? "本地监听占用 Host 锁"}）",
            "unknown" => "服务状态未知/未就绪",
            _ => serviceStatus.HelperState,
        };
        if (serviceStandby)
        {
            helperDetail = $"服务待命中（{serviceStatus.LastError ?? "本地监听占用 Host 锁"}）";
        }
        else if (helperUnknown)
        {
            helperDetail = "服务状态未知/未就绪";
        }

        if (helperFailed || outdated)
        {
            return new AutostartStatus
            {
                State = AutostartState.NeedsAttention,
                ServiceInstalled = true,
                StartTypeAuto = true,
                LocalSystemAccount = true,
                Running = true,
                ServiceStateName = query.StateName,
                BinaryPath = query.BinaryPath,
                LegacyTaskPresent = legacy,
                Outdated = outdated,
                Error = outdatedReason,
                ServiceStatus = serviceStatus,
                StatusText = serviceStandby ? "服务待命中（本地监听占用）" : "服务需要关注",
                DetailText = serviceDetail + " · " + helperDetail,
            };
        }
        string legacyNote = legacy ? " · 检测到旧计划任务 P2PRemote-HostAgent（关闭自启时会一并清理）" : string.Empty;
        return new AutostartStatus
        {
            State = AutostartState.On,
            ServiceInstalled = true,
            StartTypeAuto = true,
            LocalSystemAccount = true,
            Running = true,
            ServiceStateName = query.StateName,
            BinaryPath = query.BinaryPath,
            LegacyTaskPresent = legacy,
            ServiceStatus = serviceStatus,
            StatusText = "已启用",
            DetailText = serviceDetail + " · " + helperDetail + legacyNote,
        };
    }

    private static string? ExtractVersionFromPath(string exePath)
    {
        string[] parts = exePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (string.Equals(parts[i], "versions", StringComparison.OrdinalIgnoreCase))
            {
                return parts[i + 1];
            }
        }
        return null;
    }

    private static string? ExtractExecutablePath(string binaryPath)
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
}

/// <summary>UI 侧自启服务实现：状态走 SCM+控制管道；安装/移除启动同 exe 的 UAC 提权 Broker（runas）。</summary>
public sealed class AutostartUacBrokerClient : IAutostartService
{
    private readonly string _configPath;
    private readonly string _ownerSid;
    private readonly string _instanceHash;
    private readonly string _version;

    public AutostartUacBrokerClient(string configPath)
    {
        _configPath = Path.GetFullPath(configPath);
        _instanceHash = AutostartArguments.ComputeInstanceHash(_configPath);
        _ownerSid = LegacyTaskMigration.CurrentUserSid();
        _version = typeof(AutostartUacBrokerClient).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";
    }

    public string InstanceHash => _instanceHash;

    public Task<AutostartStatus> ReadAsync(CancellationToken ct = default)
        => AutostartStatusReader.ReadAsync(_instanceHash, _version, ct);

    public Task<AutostartOperationResult> InstallAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(AutostartOperationResult.Fail("仅支持 Windows"));
        }
        if (string.IsNullOrWhiteSpace(_ownerSid))
        {
            return Task.FromResult(AutostartOperationResult.Fail("无法获取当前用户 SID"));
        }
        string args = $"--autostart-install --config \"{_configPath}\" --owner-sid \"{_ownerSid}\" --instance \"{_instanceHash}\"";
        return RunBrokerAsync(args, ct);
    }

    public Task<ServiceUpdateResult> UpdateServiceBinaryAsync(string packagePath, string version, string sha256, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || !AutostartServiceInstaller.IsServiceInstalled())
        {
            return Task.FromResult(new ServiceUpdateResult(false, true));
        }
        string args = $"--autostart-update --package \"{Path.GetFullPath(packagePath)}\" --version \"{version}\" --sha256 \"{sha256}\" --config \"{_configPath}\" --owner-sid \"{_ownerSid}\" --instance \"{_instanceHash}\"";
        return UpdateViaBrokerAsync(args, ct);
    }

    private async Task<ServiceUpdateResult> UpdateViaBrokerAsync(string arguments, CancellationToken ct)
    {
        AutostartOperationResult op = await RunBrokerAsync(arguments, ct).ConfigureAwait(false);
        return new ServiceUpdateResult(true, op.Ok, op.Cancelled, op.Error);
    }

    public Task<AutostartOperationResult> UninstallAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(AutostartOperationResult.Fail("仅支持 Windows"));
        }
        string args = $"--autostart-uninstall --owner-sid \"{_ownerSid}\" --instance \"{_instanceHash}\"";
        return RunBrokerAsync(args, ct);
    }

    private async Task<AutostartOperationResult> RunBrokerAsync(string arguments, CancellationToken ct)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            return AutostartOperationResult.Fail("无法定位当前可执行文件");
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using Process? process = Process.Start(psi);
            if (process is null)
            {
                return AutostartOperationResult.Fail("无法启动提权 Broker");
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode == 0)
            {
                return AutostartOperationResult.Success();
            }
            string? detail = null;
            try
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    string path = Path.Combine(root, "P2PRemote", "last-broker-error.txt");
                    if (File.Exists(path))
                    {
                        detail = File.ReadAllText(path).Trim();
                    }
                }
            }
            catch
            {
            }
            return AutostartOperationResult.Fail(
                string.IsNullOrEmpty(detail) ? $"提权 Broker 执行失败（退出码 {process.ExitCode}）" : detail,
                process.ExitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return AutostartOperationResult.Cancel();
        }
        catch (Win32Exception ex)
        {
            return AutostartOperationResult.Fail($"启动 UAC Broker 失败 Win32={ex.NativeErrorCode}: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return AutostartOperationResult.Fail("操作已取消");
        }
        catch (Exception ex)
        {
            return AutostartOperationResult.Fail($"提权操作异常: {ex.Message}");
        }
    }
}
