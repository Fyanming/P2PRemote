using System.IO;
using System.Runtime.CompilerServices;
using P2PRemote.App.Autostart;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using P2PRemote.Update;

namespace P2PRemote.App.Host;

/// <summary>
/// 更新进度窗口（辅助进程 UI 模式）：主程序点击更新后完全退出，由复制出来的辅助 exe 接管——
/// 置顶窗口显示"下载 → 校验 → 替换 → 启动新版"全程进度；远控会话已在主程序退出前暂停，
/// 本机屏幕始终可见更新状态。完成后启动新版本（带 --updated 参数，新版自动弹出主页面）。
/// 更新进行中窗口不可关闭，防止半途终止替换。
/// </summary>
public static class UpdateHelperGui
{
    private const int FailExitCode = 1;

    public static int Run(UpdateJob job, string helperPath)
    {
        try
        {
            global::P2PRemote.App.Infrastructure.DpiAwareness.EnsurePerMonitorV2();
        }
        catch
        {
        }

        Window? window;
        ProgressBar bar;
        TextBlock status;
        TextBlock title;
        Dispatcher dispatcher;
        try
        {
            window = BuildWindow(job, out bar, out status, out title);
            dispatcher = window.Dispatcher;
            window.Show();
        }
        catch (Exception ex)
        {
            // 窗口创建失败（无桌面会话等）：退化为无 UI 替换，保证更新仍可完成。
            try { ServiceLog.Create("helper.log").Write($"[update-ui] 窗口创建失败，退化为无 UI 替换: {ex.Message}"); }
            catch { }
            return RunHeadless(job);
        }

        var exitCode = new StrongBox<int>(0);
        var allowClose = new StrongBox<bool>(false);
        window.Closing += (_, e) => e.Cancel = !allowClose.Value;

        var ui = new UpdateUiAccess(dispatcher, bar, status, title, window);
        ui.SetStatus($"准备更新到 v{job.ToVersion}…", indeterminate: true);

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteAsync(job, ui);
                exitCode.Value = 0;
                ui.Finish("更新完成，正在启动新版本…", success: true);
                allowClose.Value = true;
                ScheduleShutdown(dispatcher, 1800);
            }
            catch (Exception ex)
            {
                exitCode.Value = FailExitCode;
                ui.Finish($"更新失败：{ex.Message}", success: false);
                allowClose.Value = true;
                ScheduleShutdown(dispatcher, 15000);
                try { ServiceLog.Create("helper.log").Write($"[update-ui] 更新失败: {ex}"); }
                catch { }
            }
        });

        Dispatcher.Run();
        return exitCode.Value;
    }

    private static void ScheduleShutdown(Dispatcher dispatcher, int delayMs)
    {
        var timer = new System.Threading.Timer(
            _ => TryQuietly(() => dispatcher.BeginInvoke(new Action(() => { try { dispatcher.InvokeShutdown(); } catch { } }))),
            null, delayMs, System.Threading.Timeout.Infinite);
        GC.KeepAlive(timer);
    }

    private static void TryQuietly(Action action)
    {
        try
        {
            action();
        }
        catch
        {
        }
    }

    private static int RunHeadless(UpdateJob job)
    {
        try
        {
            UpdateInstallResult result = SelfReplaceEngine.RunAsync(job).GetAwaiter().GetResult();
            return result.Ok ? 0 : 1;
        }
        catch
        {
            return FailExitCode;
        }
    }

    private static async Task ExecuteAsync(UpdateJob job, UpdateUiAccess ui)
    {
        bool stagedReady = File.Exists(job.StagedExe);
        if (!stagedReady && string.IsNullOrWhiteSpace(job.DownloadUrl))
        {
            throw new InvalidOperationException("更新包不存在且无下载地址");
        }
        if (!stagedReady)
        {
            await DownloadAsync(job, ui);
        }
        else
        {
            ui.SetStatus("更新包已就绪，正在校验…", indeterminate: true);
        }
        await Task.Delay(200);
        ui.SetStatus("正在替换程序文件（等待当前版本退出）…", indeterminate: true);
        UpdateInstallResult result = await SelfReplaceEngine.RunAsync(job);
        if (!result.Ok)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error) ? "替换失败（详见 helper.log）" : result.Error);
        }
    }

    private static async Task DownloadAsync(UpdateJob job, UpdateUiAccess ui)
    {
        ui.SetStatus("正在连接更新服务…", indeterminate: true);
        UpdateTrustConfig trust = UpdateTrustConfig.Default;
        if (Uri.TryCreate(job.TrustBaseUri, UriKind.Absolute, out Uri? baseUri))
        {
            trust = trust.WithManifestBaseUri(baseUri);
        }
        using var client = new UpdateClient(trust);
        var manifest = new UpdateManifest
        {
            Ok = true,
            UpdateAvailable = true,
            Version = job.ToVersion,
            Url = job.DownloadUrl ?? string.Empty,
            Sha256 = job.ExpectedSha256,
            SizeBytes = job.DownloadSizeBytes,
        };
        long total = job.DownloadSizeBytes ?? 0;
        await client.DownloadAsync(
            manifest,
            job.StagedExe,
            progressAsync: (p, _) =>
            {
                double pct = Math.Max(0, Math.Min(100, p));
                ui.SetProgress(pct);
                if (total > 0)
                {
                    ui.SetStatus($"正在下载更新包… {pct:0}%（{pct / 100.0 * total / 1048576:0.0} / {total / 1048576:0.0} MB）", indeterminate: false);
                }
                else
                {
                    ui.SetStatus($"正在下载更新包… {pct:0}%", indeterminate: false);
                }
                return Task.CompletedTask;
            });
        ui.SetStatus("下载完成，正在校验哈希…", indeterminate: true);
    }

    private static Window BuildWindow(UpdateJob job, out ProgressBar bar, out TextBlock status, out TextBlock title)
    {
        bar = new ProgressBar
        {
            Height = 10,
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            Margin = new Thickness(0, 18, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x22, 0x62, 0xEC)),
            Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xF2)),
        };
        status = new TextBlock
        {
            Text = "准备更新…",
            FontSize = 13,
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x44, 0x4A, 0x55)),
        };
        title = new TextBlock
        {
            Text = $"P2PRemote 更新：v{job.FromVersion} → v{job.ToVersion}",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x24)),
        };
        var icon = TryLoadIconImage();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon is not null)
        {
            head.Children.Add(new Image { Source = icon, Width = 34, Height = 34, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        }
        head.Children.Add(title);
        var root = new StackPanel { Margin = new Thickness(30, 26, 30, 24) };
        root.Children.Add(head);
        root.Children.Add(bar);
        root.Children.Add(status);

        return new Window
        {
            Title = "P2PRemote 更新",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = true,
            Background = new SolidColorBrush(Colors.White),
            Content = root,
        };
    }

    private static ImageSource? TryLoadIconImage()
    {
        try
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            foreach (string candidate in new[]
                     {
                         Path.Combine(exeDir, "Assets", "app.ico"),
                         Path.Combine(exeDir, "app.ico"),
                     })
            {
                if (File.Exists(candidate))
                {
                    var decoder = new IconBitmapDecoder(
                        new Uri(candidate, UriKind.Absolute),
                        BitmapCreateOptions.None,
                        BitmapCacheOption.OnLoad);
                    return decoder.Frames[0];
                }
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>跨线程 UI 访问封装：后台任务经 Dispatcher 投递进度与状态。</summary>
    private sealed class UpdateUiAccess
    {
        private readonly Dispatcher _dispatcher;
        private readonly ProgressBar? _bar;
        private readonly TextBlock? _status;
        private readonly TextBlock? _title;
        private readonly Window _window;

        public UpdateUiAccess(Dispatcher dispatcher, ProgressBar? bar, TextBlock? status, TextBlock? title, Window window)
        {
            _dispatcher = dispatcher;
            _bar = bar;
            _status = status;
            _title = title;
            _window = window;
        }

        public void SetStatus(string text, bool indeterminate)
        {
            void Apply()
            {
                if (_status is not null)
                {
                    _status.Text = text;
                }
                if (_bar is not null)
                {
                    if (indeterminate)
                    {
                        _bar.IsIndeterminate = true;
                    }
                    else if (_bar.IsIndeterminate)
                    {
                        _bar.IsIndeterminate = false;
                        _bar.Value = 0;
                    }
                }
            }
            TryInvoke(Apply);
        }

        public void SetProgress(double pct)
        {
            void Apply()
            {
                if (_bar is not null && !_bar.IsIndeterminate)
                {
                    _bar.Value = pct;
                }
            }
            TryInvoke(Apply);
        }

        public void Finish(string text, bool success)
        {
            void Apply()
            {
                if (_status is not null)
                {
                    _status.Text = text;
                    _status.Foreground = new SolidColorBrush(success
                        ? Color.FromRgb(0x18, 0x7A, 0x43)
                        : Color.FromRgb(0xB4, 0x2E, 0x2E));
                }
                if (_bar is not null)
                {
                    _bar.IsIndeterminate = false;
                    _bar.Value = success ? 100 : _bar.Value;
                }
            }
            TryInvoke(Apply);
        }

        private void TryInvoke(Action action)
        {
            try
            {
                if (_dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    _dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
                }
            }
            catch
            {
            }
        }
    }
}
