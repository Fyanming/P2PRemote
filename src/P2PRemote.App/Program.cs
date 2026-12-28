using P2PRemote.App.Host;
using P2PRemote.App.Infrastructure;

namespace P2PRemote.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 辅助替换进程：不初始化 DPI/WPF、不联网、不弹窗，尽早直接执行自替换任务。
        if (UpdateHelper.IsHelperInvocation(args))
        {
            return UpdateHelper.Run(args);
        }
        DpiAwareness.EnsurePerMonitorV2();
        AppStartupOptions options = AppStartupOptions.Parse(args);
        if (options.Headless)
        {
            return HostHeadlessRunner.RunAsync(options.HostArgs, options.RawArgs).GetAwaiter().GetResult();
        }
        var app = new App(options);
        app.InitializeComponent();
        return app.Run();
    }
}
