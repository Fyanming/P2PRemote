using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Input;
using P2PRemote.Session.PortMapping;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

public sealed class HostSessionOptions
{
    public required string HostDeviceId { get; init; }
    public required IVideoCapture Capture { get; init; }
    public required IVideoEncoder Encoder { get; init; }
    public Func<VideoFormat, IVideoEncoder>? EncoderFactory { get; init; }
    public IHostDisplayController? DisplayControl { get; init; }
    public bool SameAccount { get; init; } = true;
    public string? ControllerDeviceId { get; init; }
    public string? ControllerName { get; init; }
    public string Path { get; init; } = "unknown";
    public string AuthMode { get; init; } = string.Empty;

    public ClipboardSessionOptions? Clipboard { get; init; }
    public Func<ClipboardOffer, Task<bool>>? ClipboardApproval { get; init; }
    public IHostClipboardBridge? ClipboardBridge { get; init; }

    public FileTransferHostOptions? FileTransfer { get; init; }
    public PortMappingHostOptions? PortMapping { get; init; }
    public IInputInjector? InputInjector { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>
/// 被控端单次会话整合：信道 0/1 视频与控制（RemoteSessionHost）+ 信道 2 输入接收 +
/// 信道 3 剪贴板 + 信道 5 文件传输 + 信道 7 端口映射。信道 4 终端尚未实现（仅保留编号）。
/// 任一功能信道异常不影响其它模块；会话结束（控制端 bye/连接关闭/取消）统一收尾。
/// </summary>
public sealed class HostSessionRunner : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly HostSessionOptions _options;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _inputReceived;
    private int _inputInjected;
    private int _disposed;

    public HostSessionRunner(ArqConnection connection, HostSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        _connection = connection;
        _options = options;
    }

    public ClipboardSession? Clipboard { get; private set; }

    public int InputEventsReceived => Volatile.Read(ref _inputReceived);
    public int InputEventsInjected => Volatile.Read(ref _inputInjected);

    public async Task<HostSessionRunResult> RunAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        using var featureCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        Action<string>? log = _options.Log;
        var tasks = new List<Task>();
        ClipboardSession? clipboard = null;
        IHostClipboardBridge? bridge = null;
        FileTransferHost? fileHost = null;
        PortMappingHost? portHost = null;
        try
        {
            if (_options.Clipboard is not null)
            {
                clipboard = new ClipboardSession(
                    _connection,
                    string.IsNullOrEmpty(_options.HostDeviceId) ? "host" : _options.HostDeviceId,
                    _options.Clipboard);
                clipboard.ApprovalCallback = _options.ClipboardApproval;
                Clipboard = clipboard;
                bridge = _options.ClipboardBridge;
                if (bridge is not null)
                {
                    try
                    {
                        bridge.Attach(clipboard);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[host][clipboard] 本机剪贴板桥接初始化失败: {ex.Message}");
                        bridge = null;
                    }
                }
                tasks.Add(Task.Run(() => clipboard.RunAsync(featureCts.Token), CancellationToken.None));
            }

            if (_options.FileTransfer is not null)
            {
                fileHost = new FileTransferHost(_connection, _options.FileTransfer, log);
                tasks.Add(Task.Run(() => fileHost.RunAsync(featureCts.Token), CancellationToken.None));
            }

            if (_options.PortMapping is not null)
            {
                portHost = new PortMappingHost(_connection, _options.PortMapping, log);
                tasks.Add(Task.Run(() => portHost.RunAsync(featureCts.Token), CancellationToken.None));
            }

            tasks.Add(Task.Run(() => InputLoopAsync(featureCts.Token), CancellationToken.None));

            log?.Invoke($"[host] 会话模块就绪：路径={_options.Path} 认证={_options.AuthMode} 同账号={_options.SameAccount} 剪贴板={(_options.Clipboard is not null)} 文件={(_options.FileTransfer is not null)} 端口映射={(_options.PortMapping is not null)} 输入注入={(_options.InputInjector?.IsAvailable == true)}");
            log?.Invoke("[host] 信道 4 终端（Terminal/AgentExec）尚未实现，仅保留编号");

            var remoteHost = new RemoteSessionHost(
                _connection,
                _options.Capture,
                _options.Encoder,
                log,
                new RemoteSessionHostOptions
                {
                    DisplayControl = _options.DisplayControl,
                    EncoderFactory = _options.EncoderFactory,
                    RestoreDisplayOnExit = true,
                });

            HostSessionStats videoStats;
            try
            {
                videoStats = await remoteHost.RunAsync(featureCts.Token).ConfigureAwait(false);
            }
            finally
            {
                featureCts.Cancel();
            }

            await AwaitFeaturesAsync(tasks, log).ConfigureAwait(false);
            return new HostSessionRunResult
            {
                Video = videoStats,
                InputEventsReceived = InputEventsReceived,
                InputEventsInjected = InputEventsInjected,
            };
        }
        finally
        {
            featureCts.Cancel();
            if (bridge is not null)
            {
                try
                {
                    bridge.Detach();
                }
                catch
                {
                }
            }
            await AwaitFeaturesAsync(tasks, null).ConfigureAwait(false);
            if (clipboard is not null)
            {
                try
                {
                    await clipboard.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (fileHost is not null)
            {
                try
                {
                    await fileHost.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (portHost is not null)
            {
                try
                {
                    await portHost.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (bridge is not null)
            {
                try
                {
                    await bridge.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            Clipboard = null;
        }
    }

    private async Task InputLoopAsync(CancellationToken ct)
    {
        MuxChannel channel = _connection.GetChannel(MuxChannelIds.Input);
        bool loggedNoInjector = false;
        while (!ct.IsCancellationRequested)
        {
            byte[]? message;
            try
            {
                message = await channel.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConnectionClosedException)
            {
                break;
            }
            if (message is null)
            {
                break;
            }
            if (message.Length < InputEvent.WireSize)
            {
                continue;
            }
            InputEvent evt;
            try
            {
                evt = InputEvent.Deserialize(message);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            Interlocked.Increment(ref _inputReceived);
            IInputInjector? injector = _options.InputInjector;
            if (injector is null || !injector.IsAvailable)
            {
                if (!loggedNoInjector)
                {
                    loggedNoInjector = true;
                    _options.Log?.Invoke("[host][input] 输入注入后端未接入（依赖并行输入注入任务），输入事件已接收但不注入");
                }
                continue;
            }
            try
            {
                injector.Inject(evt);
                Interlocked.Increment(ref _inputInjected);
            }
            catch (Exception ex)
            {
                _options.Log?.Invoke($"[host][input] 注入失败: {ex.Message}");
            }
        }
    }

    private static async Task AwaitFeaturesAsync(List<Task> tasks, Action<string>? log)
    {
        foreach (Task task in tasks)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                log?.Invoke("[host] 功能信道任务超时未退出");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log?.Invoke($"[host] 功能信道任务异常: {ex.Message}");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
