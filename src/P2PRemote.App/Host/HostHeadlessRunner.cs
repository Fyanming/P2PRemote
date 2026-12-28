using System.Net;
using System.Net.Sockets;
using P2PRemote.Media.Windows;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;

namespace P2PRemote.App.Host;

/// <summary>无头 Host 运行器：用于计划任务/服务形态与联调（不创建窗口，日志写控制台/文件）。</summary>
public static class HostHeadlessRunner
{
    public static async Task<int> RunAsync(HostArguments args)
    {
        DpiAwareness.EnsurePerMonitorAware();
        var store = new HostConfigStore(args.ConfigPath);
        HostConfig config = store.Load();
        if (!string.IsNullOrWhiteSpace(args.PolicyOverride))
        {
            config.AccessPolicy = args.PolicyOverride.Trim().ToLowerInvariant();
        }
        HostLog log = new(args.ResolveLogPath(store.DirectoryPath));
        using var hostLock = new CrossSessionHostLock(store.FilePath, P2PRemote.App.Autostart.LegacyTaskMigration.CurrentUserSid());
        if (!hostLock.Acquired)
        {
            log.Write($"[host] 另一个 P2PRemote 实例已占用配置 {store.FilePath}，不再重复监听；本进程退出");
            return 2;
        }
        log.Write($"[host] 启动无头模式 配置={store.FilePath} 设备={config.DeviceId} 策略={config.AccessPolicy} 账号={config.Username}");

        using var cts = new CancellationTokenSource();
        if (args.Seconds > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(args.Seconds));
        }
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        try
        {
            Console.CancelKeyPress += cancelHandler;
        }
        catch
        {
        }

        var media = new WindowsHostMediaFactory(msg => log.Write(msg));
        IInputInjector? injector = args.RecordInput ? new RecordingInputInjector() : null;

        Func<HostApprovalRequest, CancellationToken, Task<bool>>? approval = null;
        if (!string.IsNullOrWhiteSpace(args.AskAnswer))
        {
            bool allow = string.Equals(args.AskAnswer, "allow", StringComparison.OrdinalIgnoreCase);
            approval = (request, ct) =>
            {
                log.Write($"[host][ask] 入站请求：{request.Summary.Replace(Environment.NewLine, " | ")} -> {(allow ? "allow" : "reject")}");
                return Task.FromResult(allow);
            };
        }

        string lastState = string.Empty;
        void OnStatus(HostRuntimeInfo status)
        {
            string state = $"{status.Listening}|{status.CurrentSession?.StartedAt.Ticks ?? 0}|{status.SessionsServed}|{status.LastError}";
            if (state == lastState)
            {
                return;
            }
            lastState = state;
            string session = status.CurrentSession is null
                ? "无"
                : $"{status.CurrentSession.DisplayController} path={status.CurrentSession.Path} auth={status.CurrentSession.AuthMode} same={status.CurrentSession.SameAccount}";
            log.Write($"[host][status] listening={status.Listening} busy={status.Busy} sessions={status.SessionsServed} current={session} error={status.LastError ?? "无"}");
        }

        TcpListener? echoListener = null;
        CancellationTokenSource? echoCts = null;
        if (args.TestEchoPort > 0)
        {
            echoListener = new TcpListener(IPAddress.Loopback, args.TestEchoPort);
            echoListener.Start();
            echoCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            log.Write($"[host][test] 回显服务监听 127.0.0.1:{args.TestEchoPort}");
            _ = Task.Run(() => EchoLoopAsync(echoListener, echoCts.Token));
        }

        await using var agent = new HostAgent(new HostAgentOptions
        {
            ConfigStore = store,
            Config = config,
            Media = media,
            InputInjector = injector,
            ApprovalCallback = approval,
            Log = msg => log.Write(msg),
            StatusChanged = OnStatus,
        });

        Task agentTask = agent.RunAsync(cts.Token);
        Task clipboardHookTask = Task.CompletedTask;
        if (!string.IsNullOrWhiteSpace(args.TestClipboardText))
        {
            clipboardHookTask = Task.Run(() => ClipboardTestHookAsync(agent, args.TestClipboardText!, log, cts.Token), CancellationToken.None);
        }

        try
        {
            await agentTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log.Write($"[host] 运行异常: {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            await clipboardHookTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        if (echoCts is not null)
        {
            try
            {
                echoCts.Cancel();
            }
            catch
            {
            }
            echoCts.Dispose();
        }
        echoListener?.Stop();
        try
        {
            Console.CancelKeyPress -= cancelHandler;
        }
        catch
        {
        }
        if (injector is RecordingInputInjector recording)
        {
            log.Write($"[host][test] 记录型输入注入器共收到 {recording.Count} 条事件（未注入真实键鼠）");
        }
        log.Write("[host] 已退出");
        try
        {
            MediaFoundationRuntime.Shutdown();
        }
        catch
        {
        }
        return 0;
    }

    private static async Task ClipboardTestHookAsync(HostAgent agent, string text, HostLog log, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                if (agent.Status.CurrentSession is null)
                {
                    continue;
                }
                await Task.Delay(1500, ct).ConfigureAwait(false);
                bool ok = WindowsClipboardBridge.TrySetLocalTextForTest(text);
                log.Write($"[host][test] 写入本机剪贴板测试文本 ok={ok}，等待剪贴板桥同步到控制端");
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task EchoLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleEchoClientAsync(client, ct), CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private static async Task HandleEchoClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var buffer = new byte[4096];
                while (!ct.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }
}
