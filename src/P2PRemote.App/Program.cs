using P2PRemote.App.Autostart;
using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;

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
        DpiAwareness.EnsurePerMonitorV2();
        AppStartupOptions options = AppStartupOptions.Parse(args);
        if (options.Headless)
        {
            return HostHeadlessRunner.RunAsync(options.HostArgs).GetAwaiter().GetResult();
        }
        var app = new App(options);
        app.InitializeComponent();
        return app.Run();
    }
}
