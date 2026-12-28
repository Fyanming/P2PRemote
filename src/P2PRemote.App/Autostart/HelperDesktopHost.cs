using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using System.IO;
using System.Threading;
using P2PRemote.Media.Windows.Desktop;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Video;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 桌面助手入口（控制台会话 SYSTEM 令牌、WinSta0\Default）：只连接服务命名管道，
/// 运行 WindowsDesktopMediaService 提供抓屏编码/输入/剪贴板/显示能力；
/// 不读取 host.json、不打开网络端口、不接触设备密钥/密码/token/票据；管道断开或会话不符立即退出。
/// </summary>
internal sealed class HelperDesktopHost
{
    private readonly AutostartArguments _args;
    private readonly Action<string>? _log;
    private HelperPipeClient? _client;
    private WindowsDesktopMediaService? _media;
    private VideoPipelineOptions _pipeline = new();
    private readonly object _videoGate = new();
    private readonly SemaphoreSlim _videoSignal = new(0, int.MaxValue);
    private readonly Channel<HelperPipeFrame> _controlCommands = Channel.CreateUnbounded<HelperPipeFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Channel<ControlOutgoing> _controlOutgoing = Channel.CreateUnbounded<ControlOutgoing>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _videoActive;
    private bool _videoReadySent;
    private int _creditFrames;
    private long _creditBytes;
    private EncodedVideoFrame? _pendingFrame;
    private ulong _videoSequence;
    private Task? _videoSendTask;
    private Task? _heartbeatTask;
    private Task? _controlCommandTask;
    private Task? _controlSendTask;
    private bool _videoStarted;
    private long _lastStatusDesktopGeneration = -1;
    private bool _mediaSessionActive;

    private sealed record ControlOutgoing(HelperMessageType Type, byte[] Payload, ulong RequestId, HelperPipeFlags Flags, TaskCompletionSource? Done);
    private long _clipboardOffers;
    private long _videoFramesSent;
    private long _videoFramesDropped;

    public HelperDesktopHost(AutostartArguments args, Action<string>? log = null)
    {
        _args = args;
        _log = log;
    }

    public static async Task<int> RunAsync(AutostartArguments args, Action<string>? log = null)
    {
        var host = new HelperDesktopHost(args, log);
        return await host.RunCoreAsync().ConfigureAwait(false);
    }

    private async Task<int> RunCoreAsync()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            return 2;
        }
        int currentSession = Process.GetCurrentProcess().SessionId;
        if (currentSession == 0 || currentSession != _args.SessionId)
        {
            _log?.Invoke($"[helper] 会话校验失败: 当前={currentSession} 参数={_args.SessionId}（拒绝在 Session 0 或错误会话运行）");
            return 2;
        }
        try
        {
            string appVersion = typeof(HelperDesktopHost).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";
            var hello = new HelperHelloPayload
            {
                IpcVersion = HelperPipeProtocol.CurrentVersion,
                AppVersion = appVersion,
                SessionId = currentSession,
                Generation = _args.Generation,
                PipeNonce = _args.Nonce ?? string.Empty,
                TokenUser = "SYSTEM",
                Capabilities = new[] { HostCapabilities.DesktopState, HostCapabilities.Sas, HostCapabilities.Dxgi, HostCapabilities.Gdi },
            };
            _client = await HelperPipeClient.ConnectAsync(
                _args.PipeName!,
                _args.ServicePid,
                _args.Generation,
                currentSession,
                hello,
                TimeSpan.FromSeconds(10),
                _log,
                _cts.Token).ConfigureAwait(false);
            ServiceHelloAckPayload? ack = _client.ServerAck;
            HelperOptionsPayload options = ack?.Options ?? new HelperOptionsPayload();
            _pipeline = new VideoPipelineOptions
            {
                Width = 1920,
                Height = 1080,
                FrameRate = options.Fps > 0 ? options.Fps : 60,
                BitRate = (int)Math.Clamp(options.BitrateBps > 0 ? options.BitrateBps : 20_000_000L, 100_000L, 500_000_000L),
                KeyFrameInterval = options.KeyFrameInterval > 0 ? options.KeyFrameInterval : 120,
                PreferHardwareEncode = options.PreferHardware,
                PreferHardwareDecode = true,
            };
            string journal = ack?.DisplayJournalPath;
            if (string.IsNullOrWhiteSpace(journal))
            {
                journal = _args.JournalPath;
            }
            _media = new WindowsDesktopMediaService(
                _pipeline,
                _args.Generation,
                journal,
                ack?.InputEnabled ?? true,
                ack?.ClipboardEnabled ?? true,
                _log);
            _media.StatusChanged += OnMediaStatusChanged;
            _media.MetadataChanged += OnMediaMetadataChanged;
            _media.FrameEncoded += OnMediaFrameEncoded;
            _media.ClipboardOffer += OnMediaClipboardOffer;
            _client.Connection.FrameReceived += OnServiceFrame;
            _client.Connection.Closed += OnPipeClosed;
            _media.Start();
            _videoSendTask = Task.Run(() => VideoSendLoopAsync(_cts.Token), CancellationToken.None);
            _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token), CancellationToken.None);
            _controlCommandTask = Task.Run(() => ControlCommandLoopAsync(_cts.Token), CancellationToken.None);
            _controlSendTask = Task.Run(() => ControlSendLoopAsync(_cts.Token), CancellationToken.None);
            _log?.Invoke($"[helper] 启动完成 session={currentSession} generation={_args.Generation} servicePid={_args.ServicePid}");

            using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            monitorCts.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await _exit.Task.WaitAsync(monitorCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (_client.Connection.LastReceivedAgeMs < 12_000)
                {
                    await _exit.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                }
                else
                {
                    _log?.Invoke("[helper] 服务心跳超时，退出");
                }
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[helper] 运行失败: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            await CleanupAsync().ConfigureAwait(false);
        }
    }

    private void OnPipeClosed(Exception? error)
    {
        _log?.Invoke($"[helper] 服务管道断开（{error?.Message ?? "EOF"}），准备退出");
        _exit.TrySetResult();
        RequestExit();
    }

    private void RequestExit()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        _exit.TrySetResult();
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            try
            {
                if (_client is not null && !_client.Connection.IsClosed)
                {
                    await EnqueueControlAsync(HelperMessageType.Heartbeat, HelperPipeProtocol.EncodeJson(new HeartbeatPayload
                    {
                        TimestampMs = Environment.TickCount64,
                    }), 0, HelperPipeFlags.None).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
            if (_client is not null && _client.Connection.LastReceivedAgeMs > 12_000)
            {
                _log?.Invoke("[helper] 服务心跳超时，退出");
                RequestExit();
                break;
            }
        }
    }

    private void OnMediaStatusChanged(WindowsDesktopMediaService media)
    {
        if (_client is null)
        {
            return;
        }
        DesktopStatePayload payload = media.ToDesktopStatePayload();
        long desktopGen = payload.DesktopGeneration;
        bool generationChanged = desktopGen != _lastStatusDesktopGeneration;
        _lastStatusDesktopGeneration = desktopGen;
        if (!string.Equals(payload.State, "active", StringComparison.OrdinalIgnoreCase) || generationChanged)
        {
            // 切换/无桌面/桌面世代变化（含 active→active 的 Default↔Winlogon、分辨率/采集源变化）：
            // 停止发送旧帧，等待服务根据新 desktop_state 下发 video_stop/video_start + 新 hello。
            lock (_videoGate)
            {
                _videoActive = false;
                _videoReadySent = false;
                _pendingFrame = null;
                _creditFrames = 0;
                _creditBytes = 0;
            }
        }
        _ = EnqueueControlAsync(HelperMessageType.DesktopState, HelperPipeProtocol.EncodeJson(payload), 0, HelperPipeFlags.None);
    }

    private void OnMediaMetadataChanged(WindowsDesktopMediaService media)
    {
        if (_client is null)
        {
            return;
        }
        var ready = new VideoReadyPayload
        {
            Generation = media.HelperGeneration,
            Width = media.Format.Width,
            Height = media.Format.Height,
            Fps = media.Format.FrameRate,
            Codec = media.Codec,
            Encoder = media.EncoderName,
            Hardware = media.IsHardware,
            FallbackReason = media.FallbackReason,
            CaptureSource = media.CaptureSource,
            DesktopKind = media.DesktopKind,
        };
        _ = EnqueueControlAsync(HelperMessageType.VideoReady, HelperPipeProtocol.EncodeJson(ready), 0, HelperPipeFlags.None);
    }

    private void OnMediaFrameEncoded(WindowsDesktopMediaService media, EncodedVideoFrame frame)
    {
        lock (_videoGate)
        {
            if (!_videoActive || !_videoReadySent)
            {
                Interlocked.Increment(ref _videoFramesDropped);
                return;
            }
            // 无 credit 时保留单帧：关键帧优先，非关键帧只保留最新。
            if (_pendingFrame is null)
            {
                _pendingFrame = frame;
            }
            else if (frame.IsKeyFrame || !_pendingFrame.IsKeyFrame)
            {
                _pendingFrame = frame;
            }
            else
            {
                Interlocked.Increment(ref _videoFramesDropped);
                return;
            }
        }
        SignalVideo();
    }

    private void OnMediaClipboardOffer(WindowsDesktopMediaService media, Session.Clipboard.ClipboardPayload payload)
    {
        if (_client is null)
        {
            return;
        }
        Interlocked.Increment(ref _clipboardOffers);
        byte[] encoded = HelperClipboardPayload.Encode(payload);
        _ = SendFireAndForgetAsync(HelperMessageType.ClipboardOffer, encoded);
    }

    private void OnServiceFrame(HelperPipeFrame frame)
    {
        switch (frame.Type)
        {
            case HelperMessageType.Heartbeat:
            case HelperMessageType.ServiceHelloAck:
                break;
            case HelperMessageType.SessionConfig:
            case HelperMessageType.VideoStart:
            case HelperMessageType.VideoStop:
            case HelperMessageType.Shutdown:
                // 控制面命令单消费者顺序执行，避免 VideoStop/VideoStart/SessionConfig 乱序。
                _controlCommands.Writer.TryWrite(frame);
                break;
            case HelperMessageType.VideoKeyframe:
                _media?.RequestKeyFrame();
                break;
            case HelperMessageType.VideoCredit:
            {
                VideoCreditPayload? credit = HelperPipeProtocol.DecodeJson<VideoCreditPayload>(frame.Payload);
                if (credit is not null)
                {
                    lock (_videoGate)
                    {
                        _creditFrames += Math.Max(0, credit.Frames);
                        _creditBytes += Math.Max(0, credit.Bytes);
                    }
                    SignalVideo();
                }
                break;
            }
            case HelperMessageType.InputEvent:
            {
                if (InputEvent.TryDeserialize(frame.Payload, out InputEvent ev, out string? error))
                {
                    _media?.EnqueueInput(ev);
                }
                else
                {
                    _log?.Invoke($"[helper] 输入事件非法: {error}");
                }
                break;
            }
            case HelperMessageType.InputRelease:
                _media?.ReleaseInput();
                break;
            case HelperMessageType.DisplayRequest:
            {
                DisplayRequestPayload? request = HelperPipeProtocol.DecodeJson<DisplayRequestPayload>(frame.Payload);
                if (request is not null)
                {
                    _ = HandleDisplayRequestAsync(request, frame.RequestId);
                }
                break;
            }
            case HelperMessageType.ClipboardApply:
            {
                _ = HandleClipboardApplyAsync(frame.Payload, frame.RequestId);
                break;
            }
            case HelperMessageType.Error:
                _log?.Invoke("[helper] 收到服务 error 帧");
                break;
        }
    }

    private async Task HandleVideoStartAsync(VideoStartPayload payload, ulong requestId)
    {
        try
        {
            _media?.TriggerDesktopRefresh();
            lock (_videoGate)
            {
                _videoStarted = true;
                _videoActive = true;
                _videoReadySent = false;
                _pendingFrame = null;
                _creditFrames = 8;
                _creditBytes = 32L * 1024 * 1024;
            }
            VideoReadyPayload ready = await _media!.HandleVideoStartAsync(payload.Options, _cts.Token).ConfigureAwait(false);
            ready.Generation = _args.Generation;
            // 保证 video_ready 严格先于后续 video_frame 写入管道。
            await EnqueueControlAsync(HelperMessageType.VideoReady, HelperPipeProtocol.EncodeJson(ready), requestId, HelperPipeFlags.None).ConfigureAwait(false);
            lock (_videoGate)
            {
                _videoReadySent = true;
            }
            SignalVideo();
            _log?.Invoke($"[helper] video_start 就绪 {ready.Width}x{ready.Height}@{ready.Fps} 编码器={ready.Encoder} 硬件={ready.Hardware} 源={ready.CaptureSource}");
        }
        catch (Exception ex)
        {
            lock (_videoGate)
            {
                _videoStarted = false;
                _videoActive = false;
                _videoReadySent = false;
                _pendingFrame = null;
            }
            _log?.Invoke($"[helper] video_start 失败: {ex.Message}");
            await EnqueueControlAsync(HelperMessageType.Error, HelperPipeProtocol.EncodeJson(new ErrorPayload
            {
                Code = "video_start_failed",
                Message = ex.Message,
                Fatal = false,
            }), requestId, HelperPipeFlags.None).ConfigureAwait(false);
        }
    }

    private async Task HandleVideoStopAsync(string reason)
    {
        lock (_videoGate)
        {
            _videoStarted = false;
            _videoActive = false;
            _videoReadySent = false;
            _pendingFrame = null;
            _creditFrames = 0;
            _creditBytes = 0;
        }
        if (_media is not null)
        {
            try
            {
                await _media.HandleVideoStopAsync(reason).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task HandleDisplayRequestAsync(DisplayRequestPayload request, ulong requestId)
    {
        DisplayResultPayload result;
        try
        {
            if (_media is null)
            {
                result = new DisplayResultPayload { RequestId = requestId.ToString(), Ok = false, Error = "桌面媒体服务未就绪" };
            }
            else
            {
                result = await _media.HandleDisplayRequestAsync(request, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            result = new DisplayResultPayload { RequestId = requestId.ToString(), Ok = false, Error = ex.Message };
        }
        result.RequestId = requestId.ToString();
        try
        {
            if (_client is not null && !_client.Connection.IsClosed)
            {
                await EnqueueControlAsync(HelperMessageType.DisplayResult, HelperPipeProtocol.EncodeJson(result), requestId, HelperPipeFlags.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private async Task HandleClipboardApplyAsync(byte[] payloadBytes, ulong requestId)
    {
        bool applied = false;
        string status = "rejected";
        string? reason = null;
        try
        {
            if (HelperClipboardPayload.TryDecode(payloadBytes, out Session.Clipboard.ClipboardPayload? payload, out string? error) && payload is not null && _media is not null)
            {
                applied = await _media.ApplyRemoteClipboardAsync(payload, _cts.Token).ConfigureAwait(false);
                status = applied ? "applied" : "rejected";
                reason = applied ? null : "写入剪贴板失败/剪贴板不可用";
            }
            else
            {
                reason = error ?? "载荷解码失败";
            }
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }
        try
        {
            if (_client is not null && !_client.Connection.IsClosed)
            {
                await EnqueueControlAsync(HelperMessageType.ClipboardAck, HelperPipeProtocol.EncodeJson(new ClipboardAckPayload
                {
                    RequestId = requestId.ToString(),
                    Status = status,
                    Reason = reason,
                }), requestId, HelperPipeFlags.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private async Task VideoSendLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _videoSignal.WaitAsync(50, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            while (!ct.IsCancellationRequested)
            {
                EncodedVideoFrame? frame = null;
                lock (_videoGate)
                {
                    if (_videoActive && _videoReadySent && _pendingFrame is not null
                        && _creditFrames > 0 && _pendingFrame.Payload.Length <= _creditBytes)
                    {
                        frame = _pendingFrame;
                        _pendingFrame = null;
                        _creditFrames--;
                        _creditBytes -= frame.Payload.Length;
                    }
                }
                if (frame is null)
                {
                    break;
                }
                HelperPipeClient? client = _client;
                if (client is null || client.Connection.IsClosed)
                {
                    break;
                }
                try
                {
                    ulong seq = Interlocked.Increment(ref _videoSequence);
                    var encoded = new EncodedVideoFrame
                    {
                        Codec = frame.Codec,
                        Flags = frame.Flags,
                        Width = frame.Width,
                        Height = frame.Height,
                        Sequence = (uint)seq,
                        PtsUs = frame.PtsUs,
                        Payload = frame.Payload,
                    };
                    await client.Connection.SendAsync(
                        HelperMessageType.VideoFrame,
                        HelperVideoFramePayload.Encode(encoded),
                        0,
                        frame.IsKeyFrame ? HelperPipeFlags.KeyFrame : HelperPipeFlags.None,
                        ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _videoFramesSent);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[helper] 发送 video_frame 失败: {ex.Message}");
                    lock (_videoGate)
                    {
                        if (_pendingFrame is null)
                        {
                            _pendingFrame = frame;
                        }
                    }
                    _exit.TrySetResult();
                    RequestExit();
                    return;
                }
            }
        }
    }

    private void SignalVideo()
    {
        try
        {
            _videoSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<bool> EnqueueControlAsync(HelperMessageType type, byte[] payload, ulong requestId, HelperPipeFlags flags)
    {
        if (_cts.IsCancellationRequested)
        {
            return false;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_controlOutgoing.Writer.TryWrite(new ControlOutgoing(type, payload, requestId, flags, done)))
        {
            return false;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await done.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private Task SendFireAndForgetAsync(HelperMessageType type, byte[] payload)
        => EnqueueControlAsync(type, payload, 0, HelperPipeFlags.None);

    private async Task ControlSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _controlOutgoing.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_controlOutgoing.Reader.TryRead(out ControlOutgoing? item))
                {
                    HelperPipeClient? client = _client;
                    if (client is null || client.Connection.IsClosed)
                    {
                        item.Done?.TrySetResult();
                        continue;
                    }
                    try
                    {
                        await client.Connection.SendAsync(item.Type, item.Payload, item.RequestId, item.Flags, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        item.Done?.TrySetResult();
                        return;
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[helper] 发送控制帧失败 type={item.Type}: {ex.Message}");
                    }
                    item.Done?.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task ControlCommandLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _controlCommands.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_controlCommands.Reader.TryRead(out HelperPipeFrame? frame))
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    try
                    {
                        switch (frame.Type)
                        {
                            case HelperMessageType.SessionConfig:
                            {
                                SessionConfigPayload? cfg = HelperPipeProtocol.DecodeJson<SessionConfigPayload>(frame.Payload);
                                if (cfg is not null)
                                {
                                    if (cfg.DisplayRefresh == true)
                                    {
                                        _media?.TriggerDesktopRefresh();
                                    }
                                    bool hasPolicy = cfg.SessionActive.HasValue || cfg.InputEnabled.HasValue || cfg.ClipboardEnabled.HasValue;
                                    if (hasPolicy && _media is not null)
                                    {
                                        bool active = cfg.SessionActive ?? _mediaSessionActive;
                                        _mediaSessionActive = active;
                                        await _media.ApplySessionPolicyAsync(active, cfg.InputEnabled ?? true, cfg.ClipboardEnabled ?? true, ct).ConfigureAwait(false);
                                    }
                                }
                                break;
                            }
                            case HelperMessageType.VideoStart:
                            {
                                VideoStartPayload? payload = HelperPipeProtocol.DecodeJson<VideoStartPayload>(frame.Payload);
                                if (payload is not null)
                                {
                                    await HandleVideoStartAsync(payload, frame.RequestId).ConfigureAwait(false);
                                }
                                break;
                            }
                            case HelperMessageType.VideoStop:
                                await HandleVideoStopAsync("video_stop").ConfigureAwait(false);
                                break;
                            case HelperMessageType.Shutdown:
                                _log?.Invoke("[helper] 收到 service shutdown，优先释放输入/恢复显示后退出");
                                if (_media is not null)
                                {
                                    try
                                    {
                                        await _media.PrepareShutdownAsync().ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                    }
                                }
                                RequestExit();
                                return;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[helper] 控制命令处理异常 type={frame.Type}: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task CleanupAsync()
    {
        RequestExit();
        if (_media is not null)
        {
            try
            {
                await _media.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            _media = null;
        }
        if (_videoSendTask is not null)
        {
            try
            {
                await _videoSendTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (_heartbeatTask is not null)
        {
            try
            {
                await _heartbeatTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (_client is not null)
        {
            try
            {
                await _client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            _client = null;
        }
        _log?.Invoke($"[helper] 退出（视频帧发送={Interlocked.Read(ref _videoFramesSent)} 丢弃={Interlocked.Read(ref _videoFramesDropped)} 剪贴板上报={Interlocked.Read(ref _clipboardOffers)}）");
        _controlCommands.Writer.TryComplete();
        _controlOutgoing.Writer.TryComplete();
        if (_controlCommandTask is not null)
        {
            try
            {
                await _controlCommandTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (_controlSendTask is not null)
        {
            try
            {
                await _controlSendTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _videoSignal.Dispose();
        _cts.Dispose();
    }
}
