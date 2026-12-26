namespace P2PRemote.Host;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        HostArguments parsed = HostArguments.Parse(args);
        if (parsed.Headless)
        {
            return HostHeadlessRunner.RunAsync(parsed).GetAwaiter().GetResult();
        }
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
