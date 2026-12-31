using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Input;
using P2PRemote.Session.PortMapping;
using P2PRemote.Session.Shell;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

public sealed class HostSessionOptions
{
    public required string HostDeviceId { get; init; }
    public IVideoCapture? Capture { get; init; }
    public IVideoEncoder? Encoder { get; init; }
    public Func<VideoFormat, IVideoEncoder>? EncoderFactory { get; init; }
    public IHostDisplayController? DisplayControl { get; init; }

    /// <summary>会话结束是否还原被控端屏幕缩放（DPI 档位）；默认还原（HostConfig restore_display_scaling）。</summary>
    public bool RestoreScaleOnExit { get; init; } = true;
    /// <summary>服务模式：桌面上游提供者（IPC 助手）；非空时忽略 Capture/Encoder。</summary>
    public IHostDesktopMediaProvider? DesktopMedia { get; init; }
    public IHostDesktopSession? DesktopSession { get; init; }
    public VideoPipelineOptions? Pipeline { get; init; }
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
    public ShellHostOptions? Shell { get; init; }
    public IInputInjector? InputInjector { get; init; }
    public InputHostOptions? Input { get; init; }

    /// <summary>音频采集源（WASAPI loopback）；null = 策略关闭/平台不支持（拒绝 audio.request）。</summary>
    public P2PRemote.Session.Audio.IAudioCaptureSource? AudioCaptureSource { get; init; }

    /// <summary>音频元数据分帧选项；null = 默认 20ms/帧。</summary>
    public P2PRemote.Session.Audio.AudioHostOptions? AudioOptions { get; init; }

    /// <summary>被控端音频端点控制（静音）；null = 策略关闭/平台不支持（拒绝 host.mute）。</summary>
    public P2PRemote.Session.Audio.IHostAudioControl? AudioControl { get; init; }

    /// <summary>会话结束自动还原静音。</summary>
    public bool RestoreAudioOnExit { get; init; } = true;

    /// <summary>键鼠锁控制器（含看门狗）；null = 策略关闭/平台不支持（拒绝 host.lock）。</summary>
    public P2PRemote.Session.Audio.HostInputLockController? InputLock { get; init; }

    /// <summary>隐私屏 hook 点；null = 策略关闭/平台不支持（拒绝 privacy.screen）。</summary>
    public P2PRemote.Session.Audio.IHostPrivacyScreen? PrivacyScreen { get; init; }

    public Action<string>? Log { get; init; }
    public string? AppVersion { get; init; }
}

/// <summary>
/// 被控端单次会话整合：信道 0/1 视频与控制（RemoteSessionHost）+ 信道 2 输入接收 +
/// 信道 3 剪贴板 + 信道 4 远程命令行 + 信道 5 文件传输 + 信道 7 端口映射。
/// 任一功能信道异常不影响其它模块；会话结束（控制端 bye/连接关闭/取消）统一收尾。
/// </summary>
public sealed class HostSessionRunner : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly HostSessionOptions _options;
    private readonly CancellationTokenSource _disposeCts = new();
    private RemoteSessionHost? _remoteHost;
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
        var pauseState = new SessionPauseState();
        var tasks = new List<Task>();
        ClipboardSession? clipboard = null;
        IHostClipboardBridge? bridge = null;
        FileTransferHost? fileHost = null;
        PortMappingHost? portHost = null;
        ShellHost? shellHost = null;
        LocalDesktopMediaAdapter? localProvider = null;
        try
        {
            if (_options.Clipboard is not null)
            {
                clipboard = new ClipboardSession(
                    _connection,
                    string.IsNullOrEmpty(_options.HostDeviceId) ? "host" : _options.HostDeviceId,
                    _options.Clipboard,
                    pause: pauseState);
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
                fileHost = new FileTransferHost(_connection, _options.FileTransfer, log, pauseState);
                tasks.Add(Task.Run(() => fileHost.RunAsync(featureCts.Token), CancellationToken.None));
            }

            if (_options.PortMapping is not null)
            {
                portHost = new PortMappingHost(_connection, _options.PortMapping, log, pauseState);
                tasks.Add(Task.Run(() => portHost.RunAsync(featureCts.Token), CancellationToken.None));
            }

            if (_options.Shell is not null)
            {
                shellHost = new ShellHost(_connection, _options.Shell, log, pauseState);
                tasks.Add(Task.Run(() => shellHost.RunAsync(featureCts.Token), CancellationToken.None));
            }

            log?.Invoke($"[host] 会话模块就绪：路径={_options.Path} 认证={_options.AuthMode} 同账号={_options.SameAccount} 剪贴板={(_options.Clipboard is not null)} 文件={(_options.FileTransfer is not null)} 端口映射={(_options.PortMapping is not null)} 命令行={(_options.Shell is not null && _options.Shell.Policy != ShellPolicy.Off)} 输入注入={(_options.InputInjector?.IsAvailable == true)}");

            var sessionOptions = new RemoteSessionHostOptions
            {
                DisplayControl = _options.DisplayControl,
                EncoderFactory = _options.EncoderFactory,
                RestoreDisplayOnExit = true,
                RestoreScaleOnExit = _options.RestoreScaleOnExit,
                Pipeline = _options.Pipeline,
                PauseState = pauseState,
                Version = _options.AppVersion,
                AudioCaptureSource = _options.AudioCaptureSource,
                AudioOptions = _options.AudioOptions,
                AudioControl = _options.AudioControl,
                RestoreAudioOnExit = _options.RestoreAudioOnExit,
                InputLock = _options.InputLock,
                PrivacyScreen = _options.PrivacyScreen,
            };
            RemoteSessionHost remoteHost;
            IInputInjector? injector = _options.InputInjector;
            if (_options.DesktopMedia is not null && _options.DesktopSession is not null)
            {
                IHostDesktopSession desktopSession = _options.DesktopSession;
                injector ??= desktopSession.InputInjector;
                remoteHost = new RemoteSessionHost(
                    _connection,
                    _options.DesktopMedia,
                    desktopSession,
                    log,
                    sessionOptions,
                    inputInjector: injector,
                    inputOptions: _options.Input ?? new InputHostOptions { Enabled = injector?.IsAvailable == true });
            }
            else
            {
                if (_options.Capture is null || _options.Encoder is null)
                {
                    throw new InvalidOperationException("本地模式缺少 Capture/Encoder，且未提供服务模式 DesktopMedia/DesktopSession");
                }
                localProvider = new LocalDesktopMediaAdapter(
                    _options.Capture,
                    _options.Encoder,
                    _options.EncoderFactory,
                    _options.DisplayControl,
                    log);
                remoteHost = new RemoteSessionHost(
                    _connection,
                    localProvider,
                    localProvider,
                    log,
                    sessionOptions,
                    inputInjector: injector,
                    inputOptions: _options.Input ?? new InputHostOptions { Enabled = injector?.IsAvailable == true });
            }
            _remoteHost = remoteHost;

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
            if (shellHost is not null)
            {
                try
                {
                    await shellHost.DisposeAsync().ConfigureAwait(false);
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
            if (localProvider is not null)
            {
                try
                {
                    await localProvider.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (_options.InputLock is not null)
            {
                // 键鼠锁控制器终结：内部强制释放钩子（防把被控端键鼠锁死）
                try
                {
                    _options.InputLock.Dispose();
                }
                catch
                {
                }
            }
            Clipboard = null;
            _remoteHost = null;
        }
    }

    /// <summary>被控端即将更新时通知控制端 session.updating + bye(reason=updating)。</summary>
    public async Task NotifyUpdatingAsync(TimeSpan retryAfter, CancellationToken ct = default)
    {
        RemoteSessionHost? host = _remoteHost;
        if (host is not null)
        {
            await host.NotifyUpdatingAsync(retryAfter, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1.5));
            var control = new ControlChannel(_connection);
            int retryMs = (int)Math.Clamp(retryAfter.TotalMilliseconds, 500, 600000);
            await control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionUpdating,
                Updating = true,
                Reason = "updating",
                Message = "被控端正在更新，稍后自动恢复",
                RetryAfterMs = retryMs,
                Version = _options.AppVersion,
            }, cts.Token).ConfigureAwait(false);
            await control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.Bye,
                Updating = true,
                Reason = "updating",
                Message = "被控端正在更新，稍后自动重连",
                RetryAfterMs = retryMs,
                Version = _options.AppVersion,
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    /// <summary>被控端更新前暂停会话（session.pause → session.paused），不结束当前会话。</summary>
    public async Task<bool> PauseForUpdateAsync(TimeSpan grace, CancellationToken ct = default)
    {
        RemoteSessionHost? host = _remoteHost;
        if (host is null)
        {
            return false;
        }
        return await host.SendSessionPauseAsync("update", grace, _options.AppVersion, ct).ConfigureAwait(false);
    }

    public async Task ResumeForUpdateAsync(string reason, CancellationToken ct = default)
    {
        RemoteSessionHost? host = _remoteHost;
        if (host is not null)
        {
            await host.SendSessionResumeAsync(reason, ct).ConfigureAwait(false);
        }
    }

    public async Task SendUpdatingAsync(string state, int? progress, string? version, int? retryAfterMs, CancellationToken ct = default)
    {
        RemoteSessionHost? host = _remoteHost;
        if (host is not null)
        {
            await host.SendSessionUpdatingAsync(state, progress, version, retryAfterMs, ct).ConfigureAwait(false);
        }
    }

    public async Task SendByeUpdatingAsync(TimeSpan retryAfter, CancellationToken ct = default)
    {
        RemoteSessionHost? host = _remoteHost;
        if (host is not null)
        {
            await host.SendByeUpdatingAsync(retryAfter, ct).ConfigureAwait(false);
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(1.5));
        int retryMs = (int)Math.Clamp(retryAfter.TotalMilliseconds, 500, 600000);
        var control = new ControlChannel(_connection);
        await control.SendAsync(new ControlMessage
        {
            Type = ControlMessageTypes.Bye,
            Updating = true,
            ByeReason = "updating",
            Reason = "updating",
            UpdateRole = "host",
            UpdateVersion = _options.AppVersion,
            RetryAfterMs = retryMs,
            Message = "被控端正在更新，稍后自动重连",
        }, cts.Token).ConfigureAwait(false);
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
