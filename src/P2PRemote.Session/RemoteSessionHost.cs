using System.Diagnostics;
using P2PRemote.Session.Audio;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session;

public sealed class RemoteSessionHostOptions
{
    /// <summary>被控端显示控制器；为空时仅视频/控制会话，不响应显示控制请求。</summary>
    public IHostDisplayController? DisplayControl { get; init; }

    /// <summary>分辨率变化后重建编码器的工厂（传入抓屏新尺寸）；为空时保持原编码器。</summary>
    public Func<VideoFormat, IVideoEncoder>? EncoderFactory { get; init; }

    /// <summary>会话结束时自动恢复临时显示模式并重新点亮显示器。</summary>
    public bool RestoreDisplayOnExit { get; init; } = true;

    /// <summary>会话结束时还原被控端屏幕缩放（DPI 档位）；默认还原，可由配置关闭。</summary>
    public bool RestoreScaleOnExit { get; init; } = true;

    /// <summary>服务模式传给助手的视频管线参数；为空时使用 1920x1080@60 默认值。</summary>
    public VideoPipelineOptions? Pipeline { get; init; }

    /// <summary>与其它会话功能模块共享的暂停闸门（远控中更新暂停用）；为空时内部创建。</summary>
    public SessionPauseState? PauseState { get; init; }

    /// <summary>被控端程序版本（写入 hello 可选字段）。</summary>
    public string? Version { get; init; }

    /// <summary>最低兼容版本（写入 hello 可选字段）。</summary>
    public string? MinVersion { get; init; }

    /// <summary>音频采集源（WASAPI loopback）；为空时声明无音频能力并拒绝 audio.request（策略禁用/平台不支持）。</summary>
    public IAudioCaptureSource? AudioCaptureSource { get; init; }

    /// <summary>音频元数据分帧选项；为空使用默认 20ms/帧。</summary>
    public AudioHostOptions? AudioOptions { get; init; }

    /// <summary>被控端音频端点控制（IAudioEndpointVolume 静音）；为空时拒绝 host.mute。</summary>
    public IHostAudioControl? AudioControl { get; init; }

    /// <summary>会话结束自动还原静音（host.mute 开启时记录原状态并在结束时恢复；不还原则保持静音）。</summary>
    public bool RestoreAudioOnExit { get; init; } = true;

    /// <summary>键鼠锁控制器（低级钩子 + 看门狗）；为空时拒绝 host.lock（策略禁用/平台不支持）。</summary>
    public HostInputLockController? InputLock { get; init; }

    /// <summary>隐私屏 hook 点；为空时拒绝 privacy.screen。本轮为尽力而为策略（完整隐私屏需 IddCx，规划中）。</summary>
    public IHostPrivacyScreen? PrivacyScreen { get; init; }
}

/// <summary>
/// 被控端会话：等待控制端 start_video/client_hello 后，循环
/// 采集/编码（本地）或转发助手已编码帧（服务）→ mux 信道 1 发送，并处理关键帧请求、显示控制与 Ctrl+Alt+Del；
/// 支持 desktop_state 等待/切换状态：新控制端保持连接等待桌面恢复，旧控制端在无桌面时收到明确 error 后断开（不黑屏）。
/// </summary>
public sealed class RemoteSessionHost : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly VideoFrameChannel _video;
    private readonly ControlChannel _control;
    private readonly Action<string>? _log;
    private readonly RemoteSessionHostOptions _options;
    private readonly IHostDesktopMediaProvider _provider;
    private readonly IHostDesktopSession _desktopSession;
    private readonly bool _supportsDesktopState;
    private readonly bool _localMode;
    private readonly IHostDisplayController? _displayControl;
    private readonly IInputInjector? _inputInjector;
    private readonly InputHostOptions? _inputOptions;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _orchestratorSignal = new(0, int.MaxValue);
    private readonly object _sasGate = new();
    private readonly List<long> _sasTimes = new();
    private readonly SessionPauseState _pauseState;
    private bool? _controllerSupportsUpdateProtocol;
    private readonly object _hostPauseGate = new();
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _hostPauseAcks = new(StringComparer.Ordinal);
    private string? _hostUpdateResumeId;

    private InputHostSession? _inputHost;
    private CancellationTokenSource? _runCts;
    private IHostVideoSession? _videoSession;
    private AdaptiveBitrateController? _adaptiveBitrate;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private Task? _orchestratorTask;
    private AudioHostSession? _audioSession;
    private Task? _audioTask;
    private CancellationTokenSource? _audioSessionCts;
    private bool? _originalMute;
    private bool _mutedByController;
    private bool _privacyScreenApplied;
    private HostDesktopState _desktopState;
    private string _lastSentDesktopKey = string.Empty;
    private bool _clientHelloReceived;
    private string[] _clientCapabilities = Array.Empty<string>();
    private bool _startVideoRequested;
    private bool _helloSent;
    private bool _oldClientErrorSent;
    private string _streamingStateKey = string.Empty;
    private bool _temporaryDisplayApplied;
    private bool _monitorOffApplied;
    private bool _scaleApplied;
    private long _framesCaptured;
    private long _framesEncoded;
    private long _keyFrames;
    private long _encodedBytes;
    private readonly Stopwatch _sessionStopwatch = new();

    /// <summary>本地兼容构造：保留既有调用方式（采集+编码器）。</summary>
    public RemoteSessionHost(
        ArqConnection connection,
        IVideoCapture capture,
        IVideoEncoder encoder,
        Action<string>? log = null,
        RemoteSessionHostOptions? options = null,
        IInputInjector? inputInjector = null,
        InputHostOptions? inputOptions = null)
        : this(
            connection,
            CreateLocalAdapter(capture, encoder, options, log),
            null,
            options?.DisplayControl,
            log,
            options,
            inputInjector,
            inputOptions)
    {
    }

    private static IHostDesktopMediaProvider CreateLocalAdapter(
        IVideoCapture capture,
        IVideoEncoder encoder,
        RemoteSessionHostOptions? options,
        Action<string>? log)
    {
        return new LocalDesktopMediaAdapter(capture, encoder, options?.EncoderFactory, null, log);
    }

    /// <summary>服务模式构造：桌面能力由 IHostDesktopMediaProvider（助手 IPC）提供。</summary>
    public RemoteSessionHost(
        ArqConnection connection,
        IHostDesktopMediaProvider provider,
        IHostDesktopSession desktopSession,
        Action<string>? log = null,
        RemoteSessionHostOptions? options = null,
        IInputInjector? inputInjector = null,
        InputHostOptions? inputOptions = null)
        : this(connection, provider, desktopSession, options?.DisplayControl, log, options, inputInjector, inputOptions)
    {
    }

    private RemoteSessionHost(
        ArqConnection connection,
        IHostDesktopMediaProvider provider,
        IHostDesktopSession? desktopSessionOverride,
        IHostDisplayController? displayControlOverride,
        Action<string>? log,
        RemoteSessionHostOptions? options,
        IInputInjector? inputInjector,
        InputHostOptions? inputOptions)
    {
        _connection = connection;
        _provider = provider;
        _video = new VideoFrameChannel(connection);
        _control = new ControlChannel(connection);
        _log = log;
        _options = options ?? new RemoteSessionHostOptions();
        _localMode = provider is LocalDesktopMediaAdapter;
        _desktopSession = desktopSessionOverride ?? (IHostDesktopSession)provider;
        // 显式使用调用方传入的显示控制（null 表示策略禁用），不回退到 desktopSession.DisplayControl。
        _displayControl = displayControlOverride;
        _inputInjector = inputInjector ?? _desktopSession.InputInjector;
        _pauseState = _options.PauseState ?? new SessionPauseState();
        _inputOptions = inputOptions;
        _desktopState = provider.CurrentState;
        _supportsDesktopState = provider.Capabilities.Contains(HostCapabilities.DesktopState, StringComparer.Ordinal);
        _pauseState.Changed += _ => UpdateInputPaused();
        // 键鼠锁看门狗强制释放（心跳超时）时同步本地状态并通知控制端（host.lock.state）
        if (_options.InputLock is not null)
        {
            _options.InputLock.ReleasedByWatchdog += reason =>
            {
                _ = Task.Run(() => TrySendControlAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.HostLockState,
                    Reason = reason,
                    Code = "watchdog_release",
                    Enabled = false,
                }, _runCts?.Token ?? CancellationToken.None));
            };
        }
    }

    /// <summary>信道 2 输入注入会话（仅在构造时提供注入器后可用）。</summary>
    public InputHostSession? InputHost => _inputHost;

    public HostDesktopState CurrentDesktopState => _desktopState;

    /// <summary>控制端是否在 start_video 中声明 session.update.v1 能力。</summary>
    public bool ControllerSupportsUpdateProtocol => _controllerSupportsUpdateProtocol == true;

    public async Task<HostSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _runCts = runCts;
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? inputTask = null;
        if (_inputInjector is not null)
        {
            _inputHost = new InputHostSession(_connection, _inputInjector, _inputOptions, _log);
            UpdateInputPaused();
            inputTask = Task.Run(() => _inputHost.RunAsync(runCts.Token), CancellationToken.None);
        }

        _provider.DesktopStateChanged += OnProviderDesktopStateChanged;
        Task controlTask = Task.Run(() => ControlLoopAsync(startedTcs, runCts), CancellationToken.None);
        _orchestratorTask = Task.Run(() => OrchestratorLoopAsync(runCts.Token), CancellationToken.None);
        var sw = Stopwatch.StartNew();
        _sessionStopwatch.Restart();

        try
        {
            if (!_supportsDesktopState)
            {
                // 本地兼容模式保持既有顺序：先发送 hello，再等待控制端 start_video。
                try
                {
                    await _stateGate.WaitAsync(runCts.Token).ConfigureAwait(false);
                    try
                    {
                        await StartVideoSessionLockedAsync(runCts.Token).ConfigureAwait(false);
                        await SendHelloLockedAsync(runCts.Token).ConfigureAwait(false);
                        _helloSent = true;
                    }
                    finally
                    {
                        _stateGate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ConnectionClosedException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host] 初始化视频会话/发送 hello 失败: {ex.Message}");
                    throw;
                }
            }

            using (var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token))
            {
                startTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    await startedTcs.Task.WaitAsync(startTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!runCts.IsCancellationRequested)
                {
                    throw new TimeoutException("等待控制端 start_video 超时");
                }
            }

            try
            {
                await Task.Delay(Timeout.Infinite, runCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            runCts.Cancel();
            await StopStreamLoopAsync().ConfigureAwait(false);
            await StopVideoSessionAsync().ConfigureAwait(false);
            await AwaitTaskQuietAsync(controlTask).ConfigureAwait(false);
            await AwaitTaskQuietAsync(_orchestratorTask).ConfigureAwait(false);
            if (inputTask is not null)
            {
                await AwaitTaskQuietAsync(inputTask).ConfigureAwait(false);
            }

            await RestoreDisplayAsync().ConfigureAwait(false);
            await CleanupFeatureModulesAsync().ConfigureAwait(false);

            double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            if (Interlocked.Read(ref _framesEncoded) == 0 && controlTask.IsFaulted)
            {
                throw new TransportException("控制信道异常结束", controlTask.Exception!);
            }
            IVideoSessionMetadata metadata = CaptureMetadata();
            DiagnosticLog.Write("host", "video_session_end", $"0x{_connection.SessionId:X8}", null,
                ("frames_captured", Interlocked.Read(ref _framesCaptured)),
                ("frames_encoded", Interlocked.Read(ref _framesEncoded)),
                ("key_frames", Interlocked.Read(ref _keyFrames)),
                ("elapsed_s", elapsed),
                ("fps", Interlocked.Read(ref _framesEncoded) / elapsed),
                ("bitrate_mbps", Interlocked.Read(ref _encodedBytes) * 8.0 / elapsed / 1_000_000.0),
                ("encoder", metadata.EncoderName),
                ("hardware", metadata.IsHardware));
            return new HostSessionStats
            {
                FramesCaptured = (int)Interlocked.Read(ref _framesCaptured),
                FramesEncoded = (int)Interlocked.Read(ref _framesEncoded),
                KeyFrames = (int)Interlocked.Read(ref _keyFrames),
                EncodedBytes = Interlocked.Read(ref _encodedBytes),
                ElapsedSeconds = elapsed,
                Fps = Interlocked.Read(ref _framesEncoded) / elapsed,
                BitrateMbps = Interlocked.Read(ref _encodedBytes) * 8.0 / elapsed / 1_000_000.0,
                Encoder = metadata.EncoderName,
                HardwareEncoder = metadata.IsHardware,
                FallbackReason = metadata.FallbackReason,
            };
        }
        catch
        {
            runCts.Cancel();
            await StopStreamLoopAsync().ConfigureAwait(false);
            await StopVideoSessionAsync().ConfigureAwait(false);
            await AwaitTaskQuietAsync(controlTask).ConfigureAwait(false);
            await AwaitTaskQuietAsync(_orchestratorTask).ConfigureAwait(false);
            if (inputTask is not null)
            {
                await AwaitTaskQuietAsync(inputTask).ConfigureAwait(false);
            }
            await RestoreDisplayAsync().ConfigureAwait(false);
            await CleanupFeatureModulesAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _provider.DesktopStateChanged -= OnProviderDesktopStateChanged;
            _runCts = null;
            _orchestratorSignal.Dispose();
        }
    }

    private sealed record IVideoSessionMetadata(string EncoderName, bool IsHardware, string? FallbackReason);

    private IVideoSessionMetadata CaptureMetadata()
    {
        IHostVideoSession? session = _videoSession;
        if (session is not null)
        {
            return new IVideoSessionMetadata(session.EncoderName, session.IsHardware, session.FallbackReason);
        }
        return _localFallbackMetadata ?? new IVideoSessionMetadata("未初始化", false, null);
    }

    private IVideoSessionMetadata? _localFallbackMetadata;

    private void OnProviderDesktopStateChanged(HostDesktopState state)
    {
        _desktopState = state;
        try
        {
            if (_runCts is { IsCancellationRequested: false })
            {
                _orchestratorSignal.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void SignalOrchestrator()
    {
        try
        {
            if (_runCts is { IsCancellationRequested: false })
            {
                _orchestratorSignal.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task OrchestratorLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _orchestratorSignal.WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                try
                {
                    await ReconcileDesktopStateAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    CancelRun();
                    break;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host] 桌面状态协调异常: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string BuildActiveStateKey(HostDesktopState state)
    {
        return $"{state.Kind}|{state.DesktopKind}|{state.DesktopName}|{state.SecureDesktop}|{state.CaptureSource}|{state.HelperGeneration}|{state.Revision}";
    }

    private async Task ReconcileDesktopStateAsync(CancellationToken ct)
    {
        if (!_supportsDesktopState)
        {
            return;
        }
        await _stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }
            HostDesktopState state = _provider.CurrentState;
            _desktopState = state;
            bool active = state.IsActive;
            bool newClient = _clientHelloReceived;

            if (!_startVideoRequested)
            {
                if (newClient && !active)
                {
                    await SendDesktopStateIfChangedLockedAsync(state, ct, force: false).ConfigureAwait(false);
                }
                return;
            }

            if (active)
            {
                string activeKey = BuildActiveStateKey(state);
                bool sameStream = _helloSent
                    && _videoSession is not null
                    && string.Equals(_streamingStateKey, activeKey, StringComparison.Ordinal);
                if (!sameStream)
                {
                    // 桌面世代/类型/安全桌面/采集源/分辨率发生任何变化，或中间 switching 被合并丢失：
                    // 停止旧视频会话并重新 video_start + hello，保证控制端收到新状态、新关键帧且视频不冻结。
                    if (_helloSent || _videoSession is not null || _streamTask is not null)
                    {
                        bool hadStream = _helloSent;
                        _helloSent = false;
                        _streamingStateKey = string.Empty;
                        await StopStreamLoopAsync().ConfigureAwait(false);
                        await StopVideoSessionAsync().ConfigureAwait(false);
                        UpdateInputPaused();
                        SafeRequestInputRelease();
                        if (hadStream)
                        {
                            _log?.Invoke($"[host] 桌面状态变化（{activeKey}），已停止旧视频会话并准备重启");
                        }
                    }
                    try
                    {
                        await StartVideoSessionLockedAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[host] 启动助手视频会话失败: {ex.Message}");
                        HostDesktopState failed = HostDesktopState.NoDesktop("video_start_failed", state.HelperGeneration, 1000, state.Revision);
                        _desktopState = failed;
                        if (newClient)
                        {
                            await SendDesktopStateIfChangedLockedAsync(failed, ct, force: true).ConfigureAwait(false);
                        }
                        else if (!_oldClientErrorSent)
                        {
                            _oldClientErrorSent = true;
                            await SendErrorAndCancelAsync("desktop_unavailable", "等待用户登录 / 无可用桌面", retryable: true, ct).ConfigureAwait(false);
                        }
                        return;
                    }
                    if (newClient)
                    {
                        await SendDesktopStateIfChangedLockedAsync(state, ct, force: true).ConfigureAwait(false);
                    }
                    await SendHelloLockedAsync(ct).ConfigureAwait(false);
                    _helloSent = true;
                    _streamingStateKey = activeKey;
                    UpdateInputPaused();
                    StartStreamLoop(ct);
                }
                else
                {
                    if (_streamTask is null || _streamTask.IsCompleted)
                    {
                        StartStreamLoop(ct);
                    }
                }
            }
            else
            {
                if (_helloSent || _videoSession is not null || _streamTask is not null)
                {
                    _helloSent = false;
                    _streamingStateKey = string.Empty;
                    await StopStreamLoopAsync().ConfigureAwait(false);
                    await StopVideoSessionAsync().ConfigureAwait(false);
                    UpdateInputPaused();
                    SafeRequestInputRelease();
                    if (!newClient)
                    {
                        await SendErrorAndCancelAsync("desktop_unavailable", "被控端桌面暂不可用（正在切换或等待用户登录）", retryable: true, ct).ConfigureAwait(false);
                        return;
                    }
                }
                if (newClient)
                {
                    await SendDesktopStateIfChangedLockedAsync(state, ct, force: false).ConfigureAwait(false);
                    UpdateInputPaused();
                }
                else if (!_oldClientErrorSent)
                {
                    _oldClientErrorSent = true;
                    await SendErrorAndCancelAsync("desktop_unavailable", "等待用户登录 / 无可用桌面", retryable: true, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private void SafeRequestInputRelease()
    {
        try
        {
            _ = _provider.RequestInputReleaseAsync().ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch
        {
        }
    }

    private VideoPipelineOptions EffectivePipeline() => _options.Pipeline ?? new VideoPipelineOptions
    {
        Width = 1920,
        Height = 1080,
        FrameRate = 60,
        BitRate = 20_000_000,
        KeyFrameInterval = 120,
        PreferHardwareEncode = true,
        PreferHardwareDecode = true,
    };

    private async Task StartVideoSessionLockedAsync(CancellationToken ct)
    {
        if (_videoSession is not null)
        {
            return;
        }
        VideoPipelineOptions pipeline = EffectivePipeline();
        IHostVideoSession session = await _desktopSession.StartVideoAsync(pipeline, ct).ConfigureAwait(false);
        _videoSession = session;
        _adaptiveBitrate = new AdaptiveBitrateController((int)Math.Max(1_500_000, pipeline.BitRate) / 1000, _log);
        _log?.Invoke($"[host] 自适应码率已启用（初始 {pipeline.BitRate / 1_000_000.0:F1} Mbps，链路拥塞时自动降档）");
        _localFallbackMetadata = new IVideoSessionMetadata(session.EncoderName, session.IsHardware, session.FallbackReason);
        _log?.Invoke($"[host] 视频会话就绪: 编码器={session.EncoderName} 硬件={session.IsHardware} 回退={session.FallbackReason ?? "无"} 抓屏={session.CaptureSource} 格式={session.Format}");
    }

    private async Task StopVideoSessionAsync()
    {
        IHostVideoSession? session = _videoSession;
        _videoSession = null;
        if (session is not null)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _desktopSession.StopVideoAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void StartStreamLoop(CancellationToken runToken)
    {
        if (_streamTask is not null && !_streamTask.IsCompleted)
        {
            return;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        _streamCts = cts;
        _streamTask = Task.Run(() => StreamLoopAsync(cts.Token), CancellationToken.None);
    }

    private async Task StopStreamLoopAsync()
    {
        CancellationTokenSource? cts = _streamCts;
        Task? task = _streamTask;
        _streamCts = null;
        _streamTask = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }
        if (task is not null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        cts?.Dispose();
    }

    private async Task StreamLoopAsync(CancellationToken ct)
    {
        double frameIntervalTicks = Stopwatch.Frequency / (double)Math.Max(1, _videoSession?.Format.FrameRate ?? 60);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _pauseState.WaitWhilePausedAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            long frameStartTicks = Stopwatch.GetTimestamp();
            IHostVideoSession? session = _videoSession;
            if (session is null)
            {
                try
                {
                    await Task.Delay(20, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }
            EncodedVideoFrame? frame;
            try
            {
                frame = await session.ReadFrameAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConnectionClosedException)
            {
                CancelRun();
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 读取视频帧失败: {ex.Message}");
                try
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }
            if (frame is null)
            {
                continue;
            }
            Interlocked.Increment(ref _framesCaptured);
            long sendStartTicks = Stopwatch.GetTimestamp();
            try
            {
                await _pauseState.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                await _video.SendAsync(frame, ct).ConfigureAwait(false);
                await session.FrameSentAsync(frame, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConnectionClosedException)
            {
                CancelRun();
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 发送视频帧失败: {ex.Message}");
                continue;
            }
            long encodedCount = Interlocked.Increment(ref _framesEncoded);
            // 自适应码率：发送等待时间驱动拥塞降档/空闲回升（本地模式支持热重配）。
            double sendWaitMs = (Stopwatch.GetTimestamp() - sendStartTicks) * 1000.0 / Stopwatch.Frequency;
            double frameBudgetMs = frameIntervalTicks * 1000.0 / Stopwatch.Frequency;
            _adaptiveBitrate?.OnFrameSent(sendWaitMs, frameBudgetMs, session as IVideoSessionRenegotiation, ct);
            if (frame.IsKeyFrame)
            {
                Interlocked.Increment(ref _keyFrames);
            }
            Interlocked.Add(ref _encodedBytes, frame.WireSize);
            if (encodedCount == 1)
            {
                DiagnosticLog.Write("host", "first_frame_sent", $"0x{_connection.SessionId:X8}", null,
                    ("seq", frame.Sequence),
                    ("key_frame", frame.IsKeyFrame),
                    ("wire_bytes", frame.WireSize),
                    ("elapsed_ms", _sessionStopwatch.ElapsedMilliseconds));
            }

            // 服务模式下帧率由助手/管道节流；本地模式保持按采集帧率节流。
            if (_localMode)
            {
                long targetTicks = frameStartTicks + (long)frameIntervalTicks;
                try
                {
                    while (true)
                    {
                        long remainTicks = targetTicks - Stopwatch.GetTimestamp();
                        if (remainTicks <= 0)
                        {
                            break;
                        }
                        double remainMs = remainTicks * 1000.0 / Stopwatch.Frequency;
                        if (remainMs > 2.0)
                        {
                            await Task.Delay(1, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            Thread.SpinWait(200);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void CancelRun()
    {
        try
        {
            _runCts?.Cancel();
        }
        catch
        {
        }
    }

    private void UpdateInputPaused()
    {
        if (_inputHost is not null)
        {
            _inputHost.Paused = _pauseState.IsPaused || !_desktopState.IsActive;
        }
    }

    private async Task RestoreDisplayAsync()
    {
        if (_displayControl is null || !_options.RestoreDisplayOnExit)
        {
            return;
        }
        if (!_temporaryDisplayApplied && !_monitorOffApplied && !_scaleApplied)
        {
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            DisplayOperationResult? restored = null;
            if (_temporaryDisplayApplied)
            {
                restored = await _displayControl.RestoreModeAsync(cts.Token).ConfigureAwait(false);
                _temporaryDisplayApplied = false;
            }
            if (_scaleApplied && _options.RestoreScaleOnExit)
            {
                DisplayOperationResult scale = await _displayControl.RestoreScaleAsync(cts.Token).ConfigureAwait(false);
                restored = restored is null ? scale : restored;
            }
            _scaleApplied = false;
            if (_monitorOffApplied)
            {
                await _displayControl.SetMonitorOffAsync(false, cts.Token).ConfigureAwait(false);
                _monitorOffApplied = false;
            }
            _log?.Invoke(restored is { Ok: true }
                ? $"[host] 会话结束已恢复显示设置: {restored.State.Width}x{restored.State.Height}@{restored.State.RefreshHz}" + (_options.RestoreScaleOnExit ? "" : "（缩放按配置不还原）")
                : restored is not null ? $"[host] 恢复显示设置失败: {restored.Error}" : "[host] 会话结束恢复显示设置完成");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 恢复显示设置异常: {ex.Message}");
        }
    }

    private async Task ControlLoopAsync(TaskCompletionSource startedTcs, CancellationTokenSource runCts)
    {
        try
        {
            while (!runCts.IsCancellationRequested)
            {
                ControlMessage? msg;
                try
                {
                    msg = await _control.ReceiveAsync(runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (msg is null)
                {
                    startedTcs.TrySetException(new ConnectionClosedException());
                    runCts.Cancel();
                    return;
                }

                switch (msg.Type)
                {
                    case ControlMessageTypes.ClientHello:
                        _clientHelloReceived = true;
                        _clientCapabilities = msg.Capabilities ?? Array.Empty<string>();
                        _log?.Invoke($"[host] 收到 client_hello：protocolVersion={msg.ProtocolVersion} capabilities=[{string.Join(',', _clientCapabilities)}]");
                        SignalOrchestrator();
                        break;
                    case ControlMessageTypes.StartVideo:
                        _startVideoRequested = true;
                        _controllerSupportsUpdateProtocol = msg.Capabilities?.Contains(ControlChannel.UpdateCapability) == true;
                        startedTcs.TrySetResult();
                        if (!_supportsDesktopState)
                        {
                            // 本地兼容模式：hello 已在会话开始发送，收到 start_video 即开始转发编码帧。
                            StartStreamLoop(runCts.Token);
                        }
                        else
                        {
                            SignalOrchestrator();
                        }
                        break;
                    case ControlMessageTypes.RequestKeyFrame:
                        _log?.Invoke("[host] 控制端请求关键帧");
                        RequestKeyFrameSafe();
                        break;
                    case ControlMessageTypes.DisplayRequest:
                        await HandleDisplayRequestAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.VideoRenegotiate:
                        await HandleVideoRenegotiateAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.InputSas:
                        await HandleInputSasAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.SessionPause:
                        _pauseState.SetPaused(true);
                        if (_inputHost is not null)
                        {
                            UpdateInputPaused();
                        }
                        _log?.Invoke($"[host] 控制端请求暂停会话 reason={msg.Reason ?? "无"}（视频/输入/剪贴板/文件/端口映射暂停，信道 0 保活继续）");
                        await TrySendControlAsync(new ControlMessage
                        {
                            Type = ControlMessageTypes.SessionPaused,
                            RequestId = msg.RequestId,
                            Reason = msg.Reason,
                            ResumeId = msg.ResumeId,
                            Paused = true,
                            Accepted = true,
                        }, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.SessionPaused:
                        TaskCompletionSource<ControlMessage>? pendingHostAck = null;
                        lock (_hostPauseGate)
                        {
                            if (!string.IsNullOrEmpty(msg.ResumeId))
                            {
                                _hostPauseAcks.TryGetValue(msg.ResumeId, out pendingHostAck);
                                if (pendingHostAck is not null)
                                {
                                    _hostPauseAcks.Remove(msg.ResumeId);
                                }
                            }
                        }
                        if (msg.Accepted != false && pendingHostAck is not null)
                        {
                            _pauseState.SetPaused(true);
                            if (_inputHost is not null)
                            {
                                UpdateInputPaused();
                            }
                        }
                        _log?.Invoke($"[host] 控制端已确认暂停会话 reason={msg.Reason ?? "无"} resumeId={msg.ResumeId ?? "无"} accepted={msg.Accepted != false}");
                        pendingHostAck?.TrySetResult(msg);
                        break;
                    case ControlMessageTypes.SessionResume:
                        _pauseState.SetPaused(false);
                        if (_inputHost is not null)
                        {
                            UpdateInputPaused();
                        }
                        RequestKeyFrameSafe();
                        _log?.Invoke($"[host] 控制端恢复会话 reason={msg.Reason ?? "无"}");
                        break;
                    case ControlMessageTypes.SessionUpdating:
                        _log?.Invoke($"[host] 控制端通知正在更新 version={msg.Version ?? "未知"}");
                        break;
                    case ControlMessageTypes.AudioRequest:
                        await HandleAudioRequestAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.HostMute:
                        await HandleHostMuteAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.HostLock:
                        await HandleHostLockAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.PrivacyScreen:
                        await HandlePrivacyScreenAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.Bye:
                        _log?.Invoke($"[host] 控制端结束会话 reason={msg.Reason ?? "无"}");
                        runCts.Cancel();
                        return;
                }
            }
        }
        catch (ConnectionClosedException)
        {
            startedTcs.TrySetException(new ConnectionClosedException());
            runCts.Cancel();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 控制循环异常: {ex.Message}");
            runCts.Cancel();
        }
    }

    private void RequestKeyFrameSafe()
    {
        IHostVideoSession? session = _videoSession;
        if (session is null)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await session.RequestKeyFrameAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    // ===== 音频（信道 6）/ 静音 / 键鼠锁 / 隐私屏 控制信令处理 =====

    private async Task HandleAudioRequestAsync(ControlMessage msg, CancellationToken ct)
    {
        bool enabled = msg.Enabled ?? false;
        var result = new ControlMessage
        {
            Type = ControlMessageTypes.AudioResult,
            RequestId = msg.RequestId,
            Enabled = enabled,
            Ok = false,
        };
        IAudioCaptureSource? source = _options.AudioCaptureSource;
        if (source is null)
        {
            result.ErrorText = "被控端未启用音频采集（策略关闭或平台不支持）";
        }
        else if (enabled)
        {
            if (_audioSession is not null && _audioSession.Running)
            {
                result.Ok = true; // 幂等：重复启动请求视为成功
            }
            else
            {
                await StopAudioSessionAsync().ConfigureAwait(false);
                var session = new AudioHostSession(_connection, source, _options.AudioOptions, _log);
                var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_runCts?.Token ?? ct);
                bool started;
                try
                {
                    started = await session.StartAsync(sessionCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result.ErrorText = $"启动音频采集失败: {ex.Message}";
                    await session.DisposeAsync().ConfigureAwait(false);
                    sessionCts.Dispose();
                    session = null;
                    started = false;
                }
                if (started && session is not null)
                {
                    _audioSession = session;
                    _audioSessionCts = sessionCts;
                    _audioTask = Task.Run(() => session.SendLoopAsync(sessionCts.Token), CancellationToken.None);
                    result.Ok = true;
                    _log?.Invoke("[host] 音频采集已启动（信道 6，48kHz/16bit/20ms 分帧）");
                }
                else if (session is not null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    sessionCts.Dispose();
                    result.ErrorText ??= "启动音频采集失败（详见被控端日志）";
                }
            }
        }
        else
        {
            await StopAudioSessionAsync().ConfigureAwait(false);
            result.Ok = true;
            _log?.Invoke("[host] 音频采集已停止");
        }
        await TrySendControlAsync(result, ct).ConfigureAwait(false);
    }

    private async Task HandleHostMuteAsync(ControlMessage msg, CancellationToken ct)
    {
        bool muted = msg.Muted ?? false;
        var result = new ControlMessage
        {
            Type = ControlMessageTypes.HostMuteResult,
            RequestId = msg.RequestId,
            Muted = muted,
            Ok = false,
        };
        IHostAudioControl? control = _options.AudioControl;
        if (control is null)
        {
            result.ErrorText = "被控端未启用静音控制（策略关闭或平台不支持）";
        }
        else
        {
            try
            {
                if (muted && !_mutedByController)
                {
                    // 记录会话前原状态用于结束时还原（可经 RestoreAudioOnExit=false 配置为不还原）
                    AudioMuteResult before = await control.GetMuteAsync(ct).ConfigureAwait(false);
                    _originalMute = before.Ok ? before.Muted : null;
                }
                AudioMuteResult set = await control.SetMuteAsync(muted, ct).ConfigureAwait(false);
                result.Ok = set.Ok;
                result.Muted = set.Muted;
                result.ErrorText = set.Error;
                if (set.Ok)
                {
                    _mutedByController = muted;
                    _log?.Invoke($"[host] 被控端主输出静音={set.Muted}（会话结束{(_options.RestoreAudioOnExit ? "还原" : "不还原，保持当前状态")}）");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                result.ErrorText = $"设置静音失败: {ex.Message}";
            }
        }
        await TrySendControlAsync(result, ct).ConfigureAwait(false);
    }

    private async Task HandleHostLockAsync(ControlMessage msg, CancellationToken ct)
    {
        bool heartbeat = string.Equals(msg.Action, "heartbeat", StringComparison.Ordinal);
        HostInputLockController? controller = _options.InputLock;
        if (heartbeat)
        {
            // 心跳只刷新看门狗，不回执（避免信道 0 流量放大）
            if (controller is not null && controller.IsLocked)
            {
                controller.NotifyHeartbeat();
            }
            return;
        }
        bool enabled = msg.Enabled ?? false;
        var result = new ControlMessage
        {
            Type = ControlMessageTypes.HostLockResult,
            RequestId = msg.RequestId,
            Enabled = enabled,
            Ok = false,
        };
        if (controller is null)
        {
            result.ErrorText = "被控端未允许锁定键鼠（需在被控端设置中开启「允许远程锁定键鼠」）";
        }
        else
        {
            InputLockResult op = enabled ? controller.Lock() : controller.Unlock(msg.Reason);
            result.Ok = op.Ok;
            result.ErrorText = op.Error;
        }
        await TrySendControlAsync(result, ct).ConfigureAwait(false);
    }

    private async Task HandlePrivacyScreenAsync(ControlMessage msg, CancellationToken ct)
    {
        bool enabled = msg.Enabled ?? false;
        var result = new ControlMessage
        {
            Type = ControlMessageTypes.PrivacyScreenResult,
            RequestId = msg.RequestId,
            Enabled = enabled,
            Ok = false,
        };
        IHostPrivacyScreen? privacy = _options.PrivacyScreen;
        if (privacy is null)
        {
            result.ErrorText = "被控端未允许隐私屏（需在被控端设置中开启，且完整隐私屏需 IddCx 虚拟屏驱动支持，规划中）";
        }
        else
        {
            try
            {
                PrivacyScreenResult op = await privacy.ApplyAsync(enabled, null, ct).ConfigureAwait(false);
                result.Ok = op.Ok;
                result.Mode = op.Mode;
                result.Warning = op.Warning;
                result.ErrorText = op.Error;
                if (op.Ok)
                {
                    _privacyScreenApplied = enabled;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                result.ErrorText = $"隐私屏操作失败: {ex.Message}";
            }
        }
        await TrySendControlAsync(result, ct).ConfigureAwait(false);
    }

    private async Task StopAudioSessionAsync()
    {
        AudioHostSession? session = _audioSession;
        CancellationTokenSource? sessionCts = _audioSessionCts;
        Task? audioTask = _audioTask;
        _audioSession = null;
        _audioSessionCts = null;
        _audioTask = null;
        if (session is not null)
        {
            try
            {
                await session.StopAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        try
        {
            sessionCts?.Cancel();
        }
        catch
        {
        }
        if (audioTask is not null)
        {
            try
            {
                await audioTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (session is not null)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (sessionCts is not null)
        {
            try
            {
                sessionCts.Dispose();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 会话结束统一还原：停音频、还原静音、解锁键鼠、尽力关闭隐私屏。
    /// 断连/崩溃/取消均必须执行，防止把被控端锁死在静音/锁定/黑屏状态。
    /// </summary>
    private async Task CleanupFeatureModulesAsync()
    {
        try
        {
            await StopAudioSessionAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        if (_mutedByController && _options.AudioControl is not null && _options.RestoreAudioOnExit)
        {
            try
            {
                using var muteCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                bool restore = _originalMute ?? false;
                await _options.AudioControl.SetMuteAsync(restore, muteCts.Token).ConfigureAwait(false);
                _log?.Invoke($"[host] 会话结束已还原被控端静音状态={restore}");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 还原被控端静音状态失败: {ex.Message}");
            }
        }
        _mutedByController = false;
        _originalMute = null;
        HostInputLockController? inputLock = _options.InputLock;
        if (inputLock is not null && inputLock.IsLocked)
        {
            inputLock.Unlock("session_ended");
        }
        if (_privacyScreenApplied && _options.PrivacyScreen is not null)
        {
            try
            {
                using var privacyCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _options.PrivacyScreen.ApplyAsync(false, null, privacyCts.Token).ConfigureAwait(false);
                _log?.Invoke("[host] 会话结束已尽力还原隐私屏（显示器重新点亮；锁定工作站无法远程自动解锁）");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 还原隐私屏失败: {ex.Message}");
            }
        }
        _privacyScreenApplied = false;
    }

    private async Task HandleInputSasAsync(ControlMessage msg, CancellationToken ct)
    {
        bool ok = false;
        string? error = null;
        if (!_provider.Capabilities.Contains(HostCapabilities.Sas, StringComparer.Ordinal))
        {
            error = "当前被控端不支持 Ctrl+Alt+Del（未启用开机自启服务）";
        }
        else if (_inputOptions?.Enabled == false)
        {
            error = "被控端输入注入已禁用";
        }
        else if (_pauseState.IsPaused)
        {
            error = "会话已暂停，暂不支持 Ctrl+Alt+Del";
        }
        else if (_localMode == false && !_desktopState.IsActive)
        {
            error = "被控端桌面未就绪，暂不支持 Ctrl+Alt+Del";
        }
        else if (!AllowSasRequest())
        {
            error = "Ctrl+Alt+Del 请求过于频繁（限频 1 次/秒、10 次/分钟）";
        }
        else
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                SasResult result = await _provider.SendSasAsync(timeout.Token).ConfigureAwait(false);
                ok = result.Ok;
                error = result.Ok ? null : (result.Error ?? "SendSAS 调用失败");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                error = $"SendSAS 异常: {ex.Message}";
            }
        }
        _log?.Invoke($"[host] Ctrl+Alt+Del 请求 id={msg.RequestId ?? "-"} ok={ok} error={(error is null ? "无" : "已拒绝/失败")}");
        try
        {
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.InputSasResult,
                RequestId = msg.RequestId,
                Ok = ok,
                ErrorText = error,
                Code = ok ? null : "sas_failed",
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
    }

    private bool AllowSasRequest()
    {
        long now = Environment.TickCount64;
        lock (_sasGate)
        {
            if (_sasTimes.Count > 0 && now - _sasTimes[^1] < 1000)
            {
                return false;
            }
            _sasTimes.RemoveAll(t => now - t >= 60_000);
            if (_sasTimes.Count >= 10)
            {
                return false;
            }
            _sasTimes.Add(now);
            return true;
        }
    }

    private string[] BuildHelloCapabilities()
    {
        var caps = new List<string>(_provider.Capabilities);
        if (!caps.Contains(ControlChannel.UpdateCapability, StringComparer.Ordinal))
        {
            caps.Add(ControlChannel.UpdateCapability);
        }
        if (_options.AudioCaptureSource is not null && !caps.Contains(HostCapabilities.Audio, StringComparer.Ordinal))
        {
            caps.Add("audio");
        }
        if (_options.AudioControl is not null && !caps.Contains(HostCapabilities.Mute, StringComparer.Ordinal))
        {
            caps.Add("mute");
        }
        if (_options.InputLock is not null && !caps.Contains(HostCapabilities.InputLock, StringComparer.Ordinal))
        {
            caps.Add("input_lock");
        }
        if (_options.PrivacyScreen is not null && !caps.Contains(HostCapabilities.PrivacyScreen, StringComparer.Ordinal))
        {
            caps.Add("privacy_screen");
        }
        return caps.ToArray();
    }

    private async Task SendDesktopStateIfChangedLockedAsync(HostDesktopState state, CancellationToken ct, bool force)
    {
        DesktopStateWire wire = state.ToWire();
        string key = $"{wire.State}|{wire.Reason}|{wire.DesktopKind}|{wire.DesktopName}|{wire.SecureDesktop}|{wire.CaptureSource}|{wire.HelperGeneration}|{wire.InputAvailable}|{wire.ClipboardAvailable}|{state.Revision}";
        if (!force && string.Equals(key, _lastSentDesktopKey, StringComparison.Ordinal))
        {
            return;
        }
        _lastSentDesktopKey = key;
        try
        {
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.DesktopState,
                DesktopState = wire,
                Capabilities = BuildHelloCapabilities(),
            }, ct).ConfigureAwait(false);
            _log?.Invoke($"[host] 上报 desktop_state={wire.State} reason={wire.Reason ?? "无"} desktopKind={wire.DesktopKind} secure={wire.SecureDesktop} source={wire.CaptureSource} gen={wire.HelperGeneration}");
        }
        catch (ConnectionClosedException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    private async Task SendHelloLockedAsync(CancellationToken ct)
    {
        IHostVideoSession? session = _videoSession;
        if (session is null)
        {
            throw new InvalidOperationException("视频会话尚未就绪");
        }
        VideoFormat format = session.Format;
        HostDesktopState state = _desktopState.IsActive ? _desktopState : session.DesktopState;
        var hello = new ControlMessage
        {
            Type = ControlMessageTypes.Hello,
            ProtocolVersion = (_supportsDesktopState && _clientHelloReceived) ? ControlChannel.ExtendedProtocolVersion : ControlChannel.ProtocolVersion,
            Role = "host",
            Width = format.Width,
            Height = format.Height,
            Fps = format.FrameRate,
            Codec = session.Codec,
            Hardware = session.IsHardware,
            Encoder = session.EncoderName,
            Reason = session.FallbackReason,
            Version = _options.Version,
            AgentVersion = _options.Version,
            MinVersion = _options.MinVersion,
            Paused = _pauseState.IsPaused,
            DesktopState = state.ToWire(),
            Capabilities = BuildHelloCapabilities(),
        };
        if (_displayControl is not null)
        {
            try
            {
                using var stateCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stateCts.CancelAfter(TimeSpan.FromSeconds(1.5));
                hello.Display = await _displayControl.GetStateAsync(stateCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 读取初始显示状态失败: {ex.Message}");
            }
        }
        await _control.SendAsync(hello, ct).ConfigureAwait(false);
        DiagnosticLog.Write("host", "host_hello_sent", $"0x{_connection.SessionId:X8}", null,
            ("encoder", session.EncoderName),
            ("hardware", session.IsHardware),
            ("width", format.Width),
            ("height", format.Height),
            ("fps", format.FrameRate),
            ("elapsed_ms", _sessionStopwatch.ElapsedMilliseconds));
    }

    private async Task SendErrorAndCancelAsync(string code, string message, bool retryable, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1.5));
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.Error,
                Code = code,
                Message = message,
                Retryable = retryable,
            }, cts.Token).ConfigureAwait(false);
            await Task.Delay(200, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
        catch (Exception)
        {
        }
        CancelRun();
    }

    private async Task HandleDisplayRequestAsync(ControlMessage msg, CancellationToken ct)
    {
        var result = new ControlMessage
        {
            Type = ControlMessageTypes.DisplayResult,
            RequestId = msg.RequestId,
            Action = msg.Action,
            Ok = false,
        };
        if (_displayControl is null)
        {
            result.ErrorText = "被控端未启用显示控制";
            await TrySendDisplayResultAsync(result, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            DisplayOperationResult op;
            switch (msg.Action)
            {
                case DisplayActions.GetState:
                    op = new DisplayOperationResult(true, null, await _displayControl.GetStateAsync(ct).ConfigureAwait(false));
                    break;
                case DisplayActions.SetMode:
                    op = await _displayControl.SetModeAsync(msg.Width ?? 0, msg.Height ?? 0, msg.RefreshHz, ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _temporaryDisplayApplied = true;
                        RequestKeyFrameSafe();
                        _log?.Invoke($"[host] 应用临时分辨率 {op.State.Width}x{op.State.Height}@{op.State.RefreshHz}（不改永久设置）");
                    }
                    break;
                case DisplayActions.SetScale:
                    op = await _displayControl.SetScaleAsync(msg.ScalePercent ?? 100, ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _scaleApplied = true;
                        _log?.Invoke($"[host] 应用临时缩放 {op.State.ScalePercent}%");
                    }
                    break;
                case DisplayActions.Restore:
                    op = await _displayControl.RestoreAsync(ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _temporaryDisplayApplied = false;
                        _scaleApplied = false;
                        _log?.Invoke($"[host] 已恢复原始显示模式 {op.State.Width}x{op.State.Height}@{op.State.RefreshHz}");
                    }
                    break;
                case DisplayActions.MonitorOff:
                    bool off = msg.MonitorOff ?? msg.Enabled ?? false;
                    op = await _displayControl.SetMonitorOffAsync(off, ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _monitorOffApplied = off;
                        _log?.Invoke(off ? "[host] 已关闭被控端显示器（抓屏保持）" : "[host] 已重新点亮被控端显示器");
                    }
                    break;
                case DisplayActions.VirtualDisplay:
                    bool enabled = msg.Enabled ?? false;
                    op = await _displayControl.SetVirtualDisplayAsync(enabled, ct).ConfigureAwait(false);
                    _log?.Invoke($"[host] 虚拟屏请求 enabled={enabled} ok={op.Ok} error={op.Error ?? "无"}");
                    break;
                case DisplayActions.ListMonitors:
                    IReadOnlyList<DisplayMonitor> monitors = await _displayControl.ListMonitorsAsync(ct).ConfigureAwait(false);
                    result.Monitors = monitors.ToArray();
                    op = new DisplayOperationResult(true, null, await _displayControl.GetStateAsync(ct).ConfigureAwait(false));
                    _log?.Invoke($"[host] 上报显示器列表 {monitors.Count} 块");
                    break;
                case DisplayActions.SetMonitor:
                    op = await _displayControl.SwitchMonitorAsync(msg.MonitorIndex ?? -1, ct).ConfigureAwait(false);
                    _log?.Invoke($"[host] 切换采集显示器 #{msg.MonitorIndex} ok={op.Ok} error={op.Error ?? "无"}");
                    if (op.Ok)
                    {
                        // 新输出尺寸变化后按帧宽高重建编码器并请求关键帧，控制端以新 hello 知晓。
                        RequestKeyFrameSafe();
                    }
                    break;
                default:
                    op = new DisplayOperationResult(false, $"未知显示控制动作: {msg.Action}", await _displayControl.GetStateAsync(ct).ConfigureAwait(false));
                    break;
            }
            result.Ok = op.Ok;
            result.ErrorText = op.Error;
            result.Display = op.State;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.ErrorText = ex.Message;
        }
        await TrySendDisplayResultAsync(result, ct).ConfigureAwait(false);
    }

    private async Task TrySendDisplayResultAsync(ControlMessage result, CancellationToken ct)
    {
        await TrySendControlAsync(result, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 编码参数重新协商（video.renegotiate）：帧率/码率热重配由视频会话实现（本地模式支持；
    /// 服务/助手模式经 IPC 编码在助手进程内，暂不支持并如实回执）。失败时保持原参数并返回错误。
    /// </summary>
    private async Task HandleVideoRenegotiateAsync(ControlMessage msg, CancellationToken ct)
    {
        var result = new ControlMessage
        {
            Type = ControlMessageTypes.VideoRenegotiateResult,
            RequestId = msg.RequestId,
            Action = msg.Action,
            Ok = false,
        };
        try
        {
            IHostVideoSession? session = _videoSession;
            if (session is null)
            {
                result.ErrorText = "视频会话未启动，无法重配编码参数";
            }
            else if (session is not IVideoSessionRenegotiation renegotiable)
            {
                result.ErrorText = "当前会话模式暂不支持编码参数热重配（服务/助手模式待接入）";
                _log?.Invoke($"[host] video.renegotiate 拒绝：{result.ErrorText}");
            }
            else
            {
                VideoRenegotiateResult op = await renegotiable.RenegotiateAsync(
                    new VideoRenegotiateRequest(msg.TargetFps, msg.BitrateKbps), ct).ConfigureAwait(false);
                result.Ok = op.Ok;
                result.ErrorText = op.Error;
                result.AppliedFps = op.AppliedFps;
                result.AppliedBitrateKbps = op.AppliedBitrateKbps;
                _log?.Invoke($"[host] video.renegotiate fps={msg.TargetFps?.ToString() ?? "保持"} 码率={msg.BitrateKbps?.ToString() ?? "保持"}kbps ok={op.Ok} 生效fps={op.AppliedFps?.ToString() ?? "无"} 生效码率={op.AppliedBitrateKbps?.ToString() ?? "无"} error={op.Error ?? "无"}");
                if (op.Ok)
                {
                    RequestKeyFrameSafe();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.ErrorText = ex.Message;
        }
        await TrySendControlAsync(result, ct).ConfigureAwait(false);
    }

    private async Task TrySendControlAsync(ControlMessage result, CancellationToken ct)
    {
        try
        {
            await _control.SendAsync(result, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// 被控端即将更新：经信道 0 通知控制端 session.updating + bye(reason=updating, retryAfterMs)，
    /// 控制端据此显示「被控端正在更新」并自动重连，不呈现为断线报错。
    /// </summary>
    public async Task NotifyUpdatingAsync(TimeSpan retryAfter, CancellationToken ct = default)
    {
        if (_controllerSupportsUpdateProtocol != true)
        {
            _log?.Invoke("[host] 控制端未声明 session.update.v1 能力，不发送更新协议消息（按普通会话结束处理）");
            return;
        }
        int retryMs = (int)Math.Clamp(retryAfter.TotalMilliseconds, 500, 600000);
        _hostUpdateResumeId ??= Guid.NewGuid().ToString("N");
        await SendSessionUpdatingAsync("applying", null, _options.Version, retryMs, ct).ConfigureAwait(false);
        await SendByeUpdatingAsync(retryAfter, ct).ConfigureAwait(false);
    }

    /// <summary>被控端更新前暂停：经信道 0 发 session.pause 并等待控制端 session.paused 回执，然后暂停本地视频/输入/功能。</summary>
    public async Task<bool> SendSessionPauseAsync(
        string reason,
        TimeSpan grace,
        string? version,
        CancellationToken ct = default)
    {
        if (_controllerSupportsUpdateProtocol != true)
        {
            _log?.Invoke("[host] 控制端未声明 session.update.v1，跳过 session.pause 握手（best-effort）");
            return false;
        }
        string resumeId = Guid.NewGuid().ToString("N");
        _hostUpdateResumeId = resumeId;
        var ackTcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_hostPauseGate)
        {
            _hostPauseAcks[resumeId] = ackTcs;
        }
        int graceMs = (int)Math.Clamp(grace.TotalMilliseconds, 100, 30000);
        try
        {
            await TrySendControlAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionPause,
                Reason = reason,
                ResumeId = resumeId,
                GraceMs = graceMs,
                Version = version ?? _options.Version,
                AgentVersion = _options.Version,
            }, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(grace);
            ControlMessage ack = await ackTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!string.Equals(ack.ResumeId, resumeId, StringComparison.Ordinal))
            {
                _log?.Invoke($"[host] session.paused resumeId 不匹配（期望 {resumeId}，收到 {ack.ResumeId ?? "无"}），拒绝假成功");
                return false;
            }
            bool accepted = ack.Accepted != false;
            if (accepted)
            {
                _pauseState.SetPaused(true);
                if (_inputHost is not null)
                {
                    UpdateInputPaused();
                }
            }
            _log?.Invoke($"[host] 更新前暂停会话 handshake={(accepted ? "ok" : "rejected")} resumeId={resumeId}");
            return accepted;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke("[host] 等待控制端 session.paused 回执超时（继续 best-effort 更新流程）");
            return false;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 更新前暂停会话握手异常: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_hostPauseGate)
            {
                _hostPauseAcks.Remove(resumeId);
            }
        }
    }

    /// <summary>被控端更新失败/取消：恢复本地视频/输入并通知控制端 session.resume。</summary>
    public async Task SendSessionResumeAsync(string reason, CancellationToken ct = default)
    {
        _pauseState.SetPaused(false);
        if (_inputHost is not null)
        {
            UpdateInputPaused();
        }
        RequestKeyFrameSafe();
        if (_controllerSupportsUpdateProtocol != true)
        {
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        await TrySendControlAsync(new ControlMessage
        {
            Type = ControlMessageTypes.SessionResume,
            Reason = reason,
            ResumeId = _hostUpdateResumeId,
        }, cts.Token).ConfigureAwait(false);
        _log?.Invoke($"[host] 已发送 session.resume reason={reason}");
    }

    /// <summary>被控端广播更新状态（downloading/applying）给控制端。</summary>
    public async Task SendSessionUpdatingAsync(
        string updateState,
        int? progress,
        string? version,
        int? retryAfterMs,
        CancellationToken ct = default)
    {
        if (_controllerSupportsUpdateProtocol != true)
        {
            return;
        }
        _hostUpdateResumeId ??= Guid.NewGuid().ToString("N");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        await TrySendControlAsync(new ControlMessage
        {
            Type = ControlMessageTypes.SessionUpdating,
            Updating = true,
            UpdateRole = "host",
            UpdateState = updateState,
            UpdateVersion = version ?? _options.Version,
            Version = version ?? _options.Version,
            AgentVersion = _options.Version,
            UpdateProgress = progress,
            RetryAfterMs = retryAfterMs,
            Reason = "updating",
            ResumeId = _hostUpdateResumeId,
            Message = string.Equals(updateState, "downloading", StringComparison.OrdinalIgnoreCase)
                ? "被控端正在下载更新包"
                : "被控端正在切换版本",
        }, cts.Token).ConfigureAwait(false);
        _log?.Invoke($"[host] 已广播 session.updating state={updateState} progress={progress?.ToString() ?? "无"}");
    }

    /// <summary>被控端退出切换前发送 bye(byeReason=updating, updateRole=host, retryAfterMs)。</summary>
    public async Task SendByeUpdatingAsync(TimeSpan retryAfter, CancellationToken ct = default)
    {
        if (_controllerSupportsUpdateProtocol != true)
        {
            return;
        }
        int retryMs = (int)Math.Clamp(retryAfter.TotalMilliseconds, 500, 600000);
        _hostUpdateResumeId ??= Guid.NewGuid().ToString("N");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        await TrySendControlAsync(new ControlMessage
        {
            Type = ControlMessageTypes.Bye,
            Updating = true,
            UpdateRole = "host",
            UpdateVersion = _options.Version,
            Version = _options.Version,
            ByeReason = "updating",
            Reason = "updating",
            ResumeId = _hostUpdateResumeId,
            Message = "被控端正在更新，稍后自动重连",
            RetryAfterMs = retryMs,
        }, cts.Token).ConfigureAwait(false);
        _log?.Invoke($"[host] 已发送 bye(updating) retryAfterMs={retryMs}");
    }

    private static async Task AwaitTaskQuietAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            RestoreDisplayAsync().GetAwaiter().GetResult();
            CleanupFeatureModulesAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }
        return ValueTask.CompletedTask;
    }
}
