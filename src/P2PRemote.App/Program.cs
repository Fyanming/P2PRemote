using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;

namespace P2PRemote.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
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
