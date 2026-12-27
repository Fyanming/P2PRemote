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
    public Func<VideoFormat, VideoStreamPolicy, IVideoEncoder>? PolicyEncoderFactory { get; init; }
    public int HostConfiguredBitrateKbps { get; init; } = 20_000;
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
    public InputHostOptions? Input { get; init; }
    public IHostChannel4Handler? Channel4Handler { get; init; }
    public HostChannel4Context? Channel4Context { get; init; }
    public TimeSpan StartVideoTimeout { get; init; } = TimeSpan.FromSeconds(15);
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
    private int _disposed;

    public HostSessionRunner(ArqConnection connection, HostSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        _connection = connection;
        _options = options;
    }

    public ClipboardSession? Clipboard { get; private set; }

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

            log?.Invoke($"[host] 会话模块就绪：路径={_options.Path} 认证={_options.AuthMode} 同账号={_options.SameAccount} 剪贴板={(_options.Clipboard is not null)} 文件={(_options.FileTransfer is not null)} 端口映射={(_options.PortMapping is not null)} 输入注入={(_options.InputInjector?.IsAvailable == true)} 信道4={(_options.Channel4Handler is not null)}");
            if (_options.Channel4Handler is not null && _options.Channel4Context is not null)
            {
                HostChannel4Context ctx = _options.Channel4Context;
                tasks.Add(Task.Run(() => _options.Channel4Handler.RunAsync(_connection, ctx, featureCts.Token), CancellationToken.None));
            }
            else
            {
                log?.Invoke("[host] 信道 4（Terminal/AgentExec）未配置处理器（仅保留编号）");
            }

            var remoteHost = new RemoteSessionHost(
                _connection,
                _options.Capture,
                _options.Encoder,
                log,
                new RemoteSessionHostOptions
                {
                    DisplayControl = _options.DisplayControl,
                    EncoderFactory = _options.EncoderFactory,
                    PolicyEncoderFactory = _options.PolicyEncoderFactory,
                    HostConfiguredBitrateKbps = _options.HostConfiguredBitrateKbps,
                    Path = _options.Path,
                    RestoreDisplayOnExit = true,
                    StartVideoTimeout = _options.StartVideoTimeout,
                },
                inputInjector: _options.InputInjector,
                inputOptions: _options.Input ?? new InputHostOptions { Enabled = _options.InputInjector?.IsAvailable == true });

            // P0-02：信道 4 等功能信道与视频生命周期解耦。
            // Agent-only 控制器只开信道 4、不会发 start_video；视频 15s 超时只能结束视频任务，绝不能取消信道 4 或杀作业。
            HostSessionStats videoStats = new();
            Task<HostSessionStats> videoTask = remoteHost.RunAsync(featureCts.Token);
            if (tasks.Count == 0)
            {
                try
                {
                    videoStats = await videoTask.ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    log?.Invoke($"[host] 视频未在限定时间内收到 start_video（无其它功能信道）: {ex.Message}");
                }
                finally
                {
                    featureCts.Cancel();
                }
            }
            else
            {
                Task first = await Task.WhenAny(tasks.Append(videoTask)).ConfigureAwait(false);
                if (!ReferenceEquals(first, videoTask))
                {
                    // 功能信道先结束（连接关闭/控制端 bye/处理器退出）：收尾视频任务
                    int endedIndex = tasks.IndexOf(first);
                    log?.Invoke($"[host] 功能信道先结束（index={endedIndex}/{tasks.Count}，状态={first.Status}），收尾视频任务");
                    featureCts.Cancel();
                    try
                    {
                        videoStats = await videoTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[host] 视频任务结束异常: {ex.Message}");
                    }
                }
                else
                {
                    try
                    {
                        videoStats = await videoTask.ConfigureAwait(false);
                        featureCts.Cancel();
                    }
                    catch (TimeoutException ex)
                    {
                        log?.Invoke($"[host] 视频未在 15s 内收到 start_video（可能为 Agent-only 会话），保持信道 4/其它功能信道: {ex.Message}");
                        await WaitRemainingFeaturesAsync(tasks, linked.Token, log).ConfigureAwait(false);
                        featureCts.Cancel();
                    }
                    catch (OperationCanceledException)
                    {
                        featureCts.Cancel();
                    }
                    catch (Exception ex)
                    {
                        // P0-02：视频异常只结束视频任务，不取消信道 4/其它功能信道（等连接关闭或用户停止）
                        log?.Invoke($"[host] 视频任务异常（保持信道 4/其它功能信道）: {ex.Message}");
                        await WaitRemainingFeaturesAsync(tasks, linked.Token, log).ConfigureAwait(false);
                        featureCts.Cancel();
                    }
                }
                await AwaitFeaturesAsync(tasks, log).ConfigureAwait(false);
            }
            InputHostStats inputStats = remoteHost.InputHost?.Stats ?? new InputHostStats();
            return new HostSessionRunResult
            {
                Video = videoStats,
                InputEventsReceived = (int)inputStats.EventsReceived,
                InputEventsInjected = (int)inputStats.EventsInjected,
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

    private static async Task WaitRemainingFeaturesAsync(List<Task> tasks, CancellationToken ct, Action<string>? log)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log?.Invoke($"[host] 功能信道任务结束异常: {ex.Message}");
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
