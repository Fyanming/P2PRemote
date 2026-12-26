using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using P2PRemote.Session.Host;

namespace P2PRemote.Host;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private HostViewModel? _vm;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            if (!e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
            {
                System.Windows.MessageBox.Show(args.Exception.Message, "P2PRemote Host", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            args.Handled = true;
        };

        HostArguments args = HostArguments.Parse(e.Args);
        if (args.SmokeTest)
        {
            await RunSmokeTestAsync(args).ConfigureAwait(true);
            return;
        }

        var store = new HostConfigStore(args.ConfigPath);
        string key = "P2PRemote.Host." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(store.FilePath)))[..12];
        _mutex = new Mutex(true, key, out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("P2PRemote 被控端 Host 已在运行。", "P2PRemote", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        _vm = new HostViewModel(args);
        var window = new HostWindow { DataContext = _vm };
        MainWindow = window;
        bool startMinimized = args.Minimized || _vm.Config.StartMinimized;
        window.EnsureTray();
        if (!startMinimized || !window.TrayAvailable)
        {
            window.Show();
        }
        await Task.CompletedTask.ConfigureAwait(true);
    }

    private async Task RunSmokeTestAsync(HostArguments args)
    {
        string logPath = string.IsNullOrWhiteSpace(args.SmokeLogPath)
            ? Path.Combine(AppContext.BaseDirectory, "host-smoke.log")
            : Path.GetFullPath(args.SmokeLogPath!);
        void Step(string message)
        {
            try
            {
                File.AppendAllText(logPath, message + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
            }
        }
        string tempDir = Path.Combine(Path.GetTempPath(), "p2p-host-smoke-" + Guid.NewGuid().ToString("N"));
        HostViewModel? vm1 = null;
        HostViewModel? vm2 = null;
        try
        {
            Step("host smoke start");
            Directory.CreateDirectory(tempDir);
            string configPath = Path.Combine(tempDir, "host.json");
            File.WriteAllText(configPath,
                "{\"device_id\":\"123456789\",\"device_secret\":\"smoke-secret\",\"connection_password\":\"Smoke#12345\",\"access_policy\":\"ask\"}",
                Encoding.UTF8);
            vm1 = new HostViewModel(HostArguments.Parse(new[] { "--config", configPath, "--no-autostart" }), autoStart: false);
            var window1 = new HostWindow { DataContext = vm1 };
            Measure(window1.Content as FrameworkElement, 880, 720);
            Step("HostWindow provisioned OK");

            string config2 = Path.Combine(tempDir, "host-empty.json");
            vm2 = new HostViewModel(HostArguments.Parse(new[] { "--config", config2, "--no-autostart" }), autoStart: false);
            var window2 = new HostWindow { DataContext = vm2 };
            Measure(window2.Content as FrameworkElement, 880, 720);
            Step("HostWindow setup OK");

            var approval = new ApprovalWindow("测试确认", "来自测试设备的远程连接请求", TimeSpan.FromSeconds(3), CancellationToken.None);
            Measure(approval.Content as FrameworkElement, 470, 260);
            Step("ApprovalWindow OK");

            await vm1.DisposeAsync().ConfigureAwait(true);
            await vm2.DisposeAsync().ConfigureAwait(true);
            vm1 = null;
            vm2 = null;
            Step("HOST_SMOKE PASS");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Step("HOST_SMOKE FAIL: " + ex);
            Shutdown(1);
        }
        finally
        {
            try
            {
                if (vm1 is not null)
                {
                    await vm1.DisposeAsync().ConfigureAwait(true);
                }
                if (vm2 is not null)
                {
                    await vm2.DisposeAsync().ConfigureAwait(true);
                }
            }
            catch
            {
            }
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
            }
        }
    }

    private static void Measure(FrameworkElement? element, double width, double height)
    {
        if (element is null)
        {
            return;
        }
        element.ApplyTemplate();
        element.Measure(new System.Windows.Size(width, height));
        element.Arrange(new System.Windows.Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_vm is not null)
        {
            try
            {
                _vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
            }
            _vm = null;
        }
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch
        {
        }
        _mutex?.Dispose();
        _mutex = null;
        base.OnExit(e);
    }
}
