using P2PRemote.App.Autostart;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;

namespace P2PRemote.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (AutostartArguments.IsAutostartInvocation(args))
        {
            try
            {
                AutostartArguments autostart = AutostartArguments.Parse(args);
                switch (autostart.Mode)
                {
                    case AutostartMode.Service:
                        return AutostartServiceBase.Run(autostart);
                    case AutostartMode.DesktopHelper:
                        return HelperDesktopHost.RunAsync(autostart, msg => ServiceLog.Create("helper.log").Write(msg))
                            .GetAwaiter().GetResult();
                    case AutostartMode.BrokerInstall:
                    case AutostartMode.BrokerUninstall:
                    case AutostartMode.BrokerStatus:
                    case AutostartMode.BrokerUpdate:
                        return AutostartBroker.RunAsync(autostart).GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                try
                {
                    ServiceLog.Create("service.log").Write($"[autostart] 入口异常: {ex.GetType().Name}: {ex.Message}");
                }
                catch
                {
                }
                return 2;
            }
        }
        // 辅助替换进程：不初始化 DPI/WPF、不联网、不弹窗，尽早直接执行自替换任务。
        if (UpdateHelper.IsHelperInvocation(args))
        {
            return UpdateHelper.Run(args);
        }
        // 启动对账（先于 UI/Host）：目标 exe 缺失/换位半完成时还原 .old 备份。
        try
        {
            string? startupExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(startupExe))
            {
                P2PRemote.Update.UpdateRecovery.ReconcileOnStartup(startupExe, message =>
                {
                    try
                    {
                        string logDir = System.IO.Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2PRemote");
                        System.IO.Directory.CreateDirectory(logDir);
                        System.IO.File.AppendAllText(
                            System.IO.Path.Combine(logDir, "update.log"),
                            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
                    }
                    catch
                    {
                    }
                });
            }
        }
        catch
        {
        }
        DpiAwareness.EnsurePerMonitorV2();
        AppStartupOptions options = AppStartupOptions.Parse(args);
        if (options.ExportDiagnosticsPath is not null)
        {
            return DiagnosticsCommand.Run(options.ExportDiagnosticsPath, options.HostArgs.ConfigPath);
        }
        if (options.Headless)
        {
            return HostHeadlessRunner.RunAsync(options.HostArgs, options.RawArgs).GetAwaiter().GetResult();
        }
        var app = new App(options);
        app.InitializeComponent();
        return app.Run();
    }
}
