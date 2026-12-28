using System.Security.Principal;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 提权 Broker 入口（--autostart-install / --autostart-uninstall / --autostart-status）：
/// 固定白名单动作、要求管理员权限、失败回滚并写入可读错误；不打印/记录密码/密钥。
/// </summary>
internal static class AutostartBroker
{
    public static Task<int> RunAsync(AutostartArguments args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("仅支持 Windows");
            return Task.FromResult(2);
        }
        switch (args.Mode)
        {
            case AutostartMode.BrokerInstall:
                return Task.FromResult(RunInstall(args));
            case AutostartMode.BrokerUninstall:
                return Task.FromResult(RunUninstall(args));
            case AutostartMode.BrokerStatus:
                return RunStatusAsync(args);
            case AutostartMode.BrokerUpdate:
                return Task.FromResult(RunUpdate(args));
            default:
                return Task.FromResult(2);
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static int RunInstall(AutostartArguments args)
    {
        ServiceLog log = ServiceLog.Create("service.log");
        if (!IsElevated())
        {
            return Fail("需要管理员权限（UAC 提权）", log);
        }
        if (string.IsNullOrWhiteSpace(args.ConfigPath) || string.IsNullOrWhiteSpace(args.OwnerSid) || string.IsNullOrWhiteSpace(args.InstanceHash))
        {
            return Fail("安装参数不完整", log);
        }
        try
        {
            if (AutostartServiceInstaller.HasLegacyHostMutex(args.ConfigPath!))
            {
                return Fail("检测到旧版 P2PRemote 本机监听进程仍在运行（占用旧 Host 互斥锁）；请先退出旧版程序后重试，避免新旧双 Host 监听", log, 0, args.OwnerSid);
            }
            AutostartInstallResult result = AutostartServiceInstaller.Install(
                args.ConfigPath!,
                args.OwnerSid!,
                args.InstanceHash!,
                args.NoStage,
                msg => log.Write(msg));
            if (!result.Ok)
            {
                return Fail(result.Error ?? "服务安装/启动失败", log, result.Win32Error, args.OwnerSid);
            }
            AutostartServiceInstaller.WriteLastBrokerError(null, args.OwnerSid);
            log.Write($"[broker] 开机自启服务安装并启动成功 state={result.ServiceState}");
            Console.WriteLine($"OK state={result.ServiceState}");
            return 0;
        }
        catch (Exception ex)
        {
            return Fail($"安装异常: {ex.GetType().Name}: {ex.Message}", log);
        }
    }

    private static int RunUninstall(AutostartArguments args)
    {
        ServiceLog log = ServiceLog.Create("service.log");
        if (!IsElevated())
        {
            return Fail("需要管理员权限（UAC 提权）", log);
        }
        try
        {
            AutostartInstallResult result = AutostartServiceInstaller.Uninstall(msg => log.Write(msg));
            if (!result.Ok)
            {
                return Fail(result.Error ?? "服务停止/删除失败", log, result.Win32Error, args.OwnerSid);
            }
            AutostartServiceInstaller.WriteLastBrokerError(null, args.OwnerSid);
            log.Write($"[broker] 开机自启服务已停止并删除 state={result.ServiceState}");
            Console.WriteLine($"OK state={result.ServiceState}");
            return 0;
        }
        catch (Exception ex)
        {
            return Fail($"卸载异常: {ex.GetType().Name}: {ex.Message}", log);
        }
    }

    private static int RunUpdate(AutostartArguments args)
    {
        ServiceLog log = ServiceLog.Create("service.log");
        if (!IsElevated())
        {
            return Fail("更新服务需要管理员权限（UAC 提权）", log, 0, args.OwnerSid);
        }
        if (string.IsNullOrWhiteSpace(args.PackagePath) || string.IsNullOrWhiteSpace(args.UpdateVersion)
            || string.IsNullOrWhiteSpace(args.PackageSha256) || string.IsNullOrWhiteSpace(args.ConfigPath)
            || string.IsNullOrWhiteSpace(args.OwnerSid) || string.IsNullOrWhiteSpace(args.InstanceHash))
        {
            return Fail("服务更新参数不完整", log, 0, args.OwnerSid);
        }
        try
        {
            AutostartInstallResult result = AutostartServiceInstaller.UpdateServiceBinary(
                args.PackagePath!, args.UpdateVersion!, args.PackageSha256!, args.ConfigPath!, args.OwnerSid!, args.InstanceHash!,
                msg => log.Write(msg));
            if (!result.Ok)
            {
                return Fail(result.Error ?? "服务版本更新失败", log, result.Win32Error, args.OwnerSid);
            }
            AutostartServiceInstaller.WriteLastBrokerError(null, args.OwnerSid);
            log.Write($"[broker][update] 服务更新完成 state={result.ServiceState}");
            Console.WriteLine($"OK state={result.ServiceState}");
            return 0;
        }
        catch (Exception ex)
        {
            return Fail($"服务更新异常: {ex.GetType().Name}: {ex.Message}", log, 0, args.OwnerSid);
        }
    }

    private static async Task<int> RunStatusAsync(AutostartArguments args)
    {
        string instance = args.InstanceHash ?? AutostartArguments.ComputeInstanceHash(args.ConfigPath ?? Session.Host.HostConfigStore.DefaultPath());
        string version = typeof(AutostartBroker).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";
        AutostartStatus status = await AutostartStatusReader.ReadAsync(instance, version).ConfigureAwait(false);
        Console.WriteLine($"{status.State} {status.StatusText} | {status.DetailText}");
        return 0;
    }

    private static int Fail(string message, ServiceLog log, int win32 = 0, string? ownerSid = null)
    {
        string text = win32 != 0 ? $"{message} (Win32={win32})" : message;
        log.Write("[broker][error] " + text);
        AutostartServiceInstaller.WriteLastBrokerError(text, ownerSid);
        try
        {
            Console.Error.WriteLine(text);
        }
        catch
        {
        }
        return 1;
    }
}
