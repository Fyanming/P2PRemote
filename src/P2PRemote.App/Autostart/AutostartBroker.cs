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
                return Task.FromResult(RunUninstall());
            case AutostartMode.BrokerStatus:
                return RunStatusAsync(args);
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
            AutostartInstallResult result = AutostartServiceInstaller.Install(
                args.ConfigPath!,
                args.OwnerSid!,
                args.InstanceHash!,
                args.NoStage,
                msg => log.Write(msg));
            if (!result.Ok)
            {
                return Fail(result.Error ?? "服务安装/启动失败", log, result.Win32Error);
            }
            AutostartServiceInstaller.WriteLastBrokerError(null);
            log.Write($"[broker] 开机自启服务安装并启动成功 state={result.ServiceState}");
            Console.WriteLine($"OK state={result.ServiceState}");
            return 0;
        }
        catch (Exception ex)
        {
            return Fail($"安装异常: {ex.GetType().Name}: {ex.Message}", log);
        }
    }

    private static int RunUninstall()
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
                return Fail(result.Error ?? "服务停止/删除失败", log, result.Win32Error);
            }
            AutostartServiceInstaller.WriteLastBrokerError(null);
            log.Write($"[broker] 开机自启服务已停止并删除 state={result.ServiceState}");
            Console.WriteLine($"OK state={result.ServiceState}");
            return 0;
        }
        catch (Exception ex)
        {
            return Fail($"卸载异常: {ex.GetType().Name}: {ex.Message}", log);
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

    private static int Fail(string message, ServiceLog log, int win32 = 0)
    {
        string text = win32 != 0 ? $"{message} (Win32={win32})" : message;
        log.Write("[broker][error] " + text);
        AutostartServiceInstaller.WriteLastBrokerError(text);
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
