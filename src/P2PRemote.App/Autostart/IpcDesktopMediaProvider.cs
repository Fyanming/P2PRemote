using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Video;

namespace P2PRemote.App.Autostart;

/// <summary>服务侧 IpcDesktopSession：每次远控会话使用的代理集合（视频/输入/剪贴板/显示）。</summary>
internal sealed class IpcDesktopSession : IHostDesktopSession
{
    private readonly HelperSupervisor _supervisor;
    private readonly IpcClipboardBridge _clipboard;
    private readonly IpcDisplayController _display;
    private int _disposed;

    public IpcDesktopSession(HelperSupervisor supervisor)
    {
        _supervisor = supervisor;
        _clipboard = new IpcClipboardBridge(supervisor);
        _display = new IpcDisplayController(supervisor);
    }

    public HostDesktopState State => _supervisor.CurrentState;
    public IInputInjector? InputInjector => _supervisor.InputInjector;
    public IHostClipboardBridge? ClipboardBridge => _clipboard;
    public IHostDisplayController? DisplayControl => _display;

    public Task<IHostVideoSession> StartVideoAsync(VideoPipelineOptions pipeline, CancellationToken ct)
        => _supervisor.StartVideoAsync(pipeline, ct);

    public Task StopVideoAsync(CancellationToken ct = default) => _supervisor.StopVideoAsync(ct);

    public Task RequestInputReleaseAsync(CancellationToken ct = default) => _supervisor.RequestInputReleaseAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _clipboard.DisposeAsync().ConfigureAwait(false);
        await _display.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>服务侧输入注入代理：有界队列、连续 MouseMove 合并为最新、按键/按钮有序转发到助手。</summary>
internal sealed class IpcInputInjector : IInputInjector
{
    private const int MaxQueue = 512;
    private readonly HelperSupervisor _supervisor;
    private readonly object _gate = new();
    private readonly List<InputEvent> _queue = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _sendTask;
    private long _dropped;
    private long _sent;
    private long _coalesced;
    private int _disposed;

    public IpcInputInjector(HelperSupervisor supervisor)
    {
        _supervisor = supervisor;
        _sendTask = Task.Run(() => SendLoopAsync(_cts.Token), CancellationToken.None);
    }

    public bool IsAvailable => _disposed == 0 && _supervisor.IsDesktopActiveAndConnected;
    public string? UnavailableReason
    {
        get
        {
            if (_disposed != 0)
            {
                return "输入代理已释放";
            }
            if (!_supervisor.HasConnection)
            {
                return "助手未连接";
            }
            HostDesktopState state = _supervisor.CurrentState;
            if (!state.IsActive)
            {
                return $"桌面不可用（{state.WireState}）";
            }
            if (!state.InputAvailable)
            {
                return "助手报告输入不可用";
            }
            return null;
        }
    }
    public string Name => "IPC 输入代理（助手 SendInput）";
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Coalesced => Interlocked.Read(ref _coalesced);
    public long Sent => Interlocked.Read(ref _sent);

    public bool TryInject(in InputEvent inputEvent, out string? error)
    {
        if (!IsAvailable)
        {
            error = UnavailableReason ?? "输入不可用";
            return false;
        }
        if (!inputEvent.TryValidate(out string? validationError))
        {
            error = validationError;
            return false;
        }
        lock (_gate)
        {
            if (inputEvent.Type == InputEventType.MouseMove)
            {
                if (_queue.Count > 0 && _queue[^1].Type == InputEventType.MouseMove)
                {
                    _queue[^1] = inputEvent;
                    Interlocked.Increment(ref _coalesced);
                    error = null;
                    return true;
                }
                if (_queue.Count >= MaxQueue)
                {
                    Interlocked.Increment(ref _dropped);
                    error = null;
                    return true;
                }
            }
            else if (_queue.Count >= MaxQueue)
            {
                int moveIndex = _queue.FindIndex(e => e.Type == InputEventType.MouseMove);
                if (moveIndex >= 0)
                {
                    _queue.RemoveAt(moveIndex);
                    Interlocked.Increment(ref _dropped);
                }
                else
                {
                    Interlocked.Increment(ref _dropped);
                    error = null;
                    return true;
                }
            }
            _queue.Add(inputEvent);
        }
        _signal.Release();
        error = null;
        return true;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _queue.Clear();
        }
        while (_signal.Wait(0))
        {
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
                InputEvent ev;
                lock (_gate)
                {
                    if (_queue.Count == 0)
                    {
                        continue;
                    }
                    ev = _queue[0];
                    _queue.RemoveAt(0);
                }
                if (!_supervisor.HasConnection)
                {
                    continue;
                }
                try
                {
                    await _supervisor.SendAsync(HelperMessageType.InputEvent, ev.Serialize(), 0, HelperPipeFlags.None, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _sent);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // 助手切换/断开时丢弃队列，由输入释放与助手本地释放兜底，避免卡键。
                    Clear();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        Clear();
        try
        {
            _sendTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
        _cts.Dispose();
        _signal.Dispose();
    }
}

/// <summary>服务侧显示控制代理：display_request/display_result（5s 超时），无助手时明确返回失败不伪造成功。</summary>
internal sealed class IpcDisplayController : IHostDisplayController
{
    private readonly HelperSupervisor _supervisor;
    private int _disposed;

    public IpcDisplayController(HelperSupervisor supervisor)
    {
        _supervisor = supervisor;
    }

    public Task<DisplayState> GetStateAsync(CancellationToken ct = default) => SendAsync(DisplayActions.GetState, null, null, null, null, null, null, ct);

    public Task<DisplayOperationResult> SetModeAsync(int width, int height, int? refreshHz, CancellationToken ct = default)
        => SendOperationAsync(DisplayActions.SetMode, width, height, refreshHz, null, null, null, ct);

    public Task<DisplayOperationResult> SetScaleAsync(int scalePercent, CancellationToken ct = default)
        => SendOperationAsync(DisplayActions.SetScale, null, null, null, scalePercent, null, null, ct);

    public Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default)
        => SendOperationAsync(DisplayActions.Restore, null, null, null, null, null, null, ct);

    public Task<DisplayOperationResult> SetMonitorOffAsync(bool off, CancellationToken ct = default)
        => SendOperationAsync(DisplayActions.MonitorOff, null, null, null, null, off, off, ct);

    public Task<DisplayOperationResult> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default)
        => SendOperationAsync(DisplayActions.VirtualDisplay, null, null, null, null, enabled, null, ct);

    private async Task<DisplayState> SendAsync(string action, int? width, int? height, int? refreshHz,
        int? scalePercent, bool? enabled, bool? monitorOff, CancellationToken ct)
    {
        DisplayOperationResult result = await SendOperationAsync(action, width, height, refreshHz, scalePercent, enabled, monitorOff, ct).ConfigureAwait(false);
        if (!result.Ok && result.State is null)
        {
            throw new InvalidOperationException(result.Error ?? "显示操作失败");
        }
        return result.State ?? new DisplayState();
    }

    private async Task<DisplayOperationResult> SendOperationAsync(string action, int? width, int? height, int? refreshHz,
        int? scalePercent, bool? enabled, bool? monitorOff, CancellationToken ct)
    {
        if (_disposed != 0 || !_supervisor.HasConnection || !_supervisor.CurrentState.IsActive)
        {
            return new DisplayOperationResult(false, "助手桌面未就绪，显示控制不可用", new DisplayState());
        }
        try
        {
            HelperPipeFrame frame = await _supervisor.RequestAsync(HelperMessageType.DisplayRequest, new DisplayRequestPayload
            {
                Action = action,
                Width = width,
                Height = height,
                RefreshHz = refreshHz,
                ScalePercent = scalePercent,
                Enabled = enabled,
                MonitorOff = monitorOff,
            }, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            DisplayResultPayload? payload = HelperPipeProtocol.DecodeJson<DisplayResultPayload>(frame.Payload);
            if (payload is null)
            {
                return new DisplayOperationResult(false, "助手显示回执解析失败", new DisplayState());
            }
            return new DisplayOperationResult(payload.Ok, payload.Error, payload.Display ?? new DisplayState());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DisplayOperationResult(false, $"显示控制失败: {ex.Message}", new DisplayState());
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}

/// <summary>服务侧剪贴板桥代理：剪贴板内容仅内存经 IPC 转发，不落盘/不记内容；策略与校验仍由 ClipboardSession 执行。</summary>
internal sealed class IpcClipboardBridge : IHostClipboardBridge
{
    private readonly HelperSupervisor _supervisor;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private ClipboardSession? _session;
    private Action<HelperPipeFrame>? _frameHandler;
    private int _disposed;
    private long _offersReceived;
    private long _appliesSent;

    public IpcClipboardBridge(HelperSupervisor supervisor)
    {
        _supervisor = supervisor;
    }

    public long OffersReceived => Interlocked.Read(ref _offersReceived);
    public long AppliesSent => Interlocked.Read(ref _appliesSent);

    public void Attach(ClipboardSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            DetachLocked();
            if (_disposed != 0)
            {
                return;
            }
            _session = session;
            session.ContentReceived += OnRemoteContent;
            _frameHandler = OnHelperFrame;
            _supervisor.FrameReceived += _frameHandler;
        }
    }

    public void Detach()
    {
        lock (_gate)
        {
            DetachLocked();
        }
    }

    private void DetachLocked()
    {
        if (_session is not null)
        {
            _session.ContentReceived -= OnRemoteContent;
            _session = null;
        }
        if (_frameHandler is not null)
        {
            _supervisor.FrameReceived -= _frameHandler;
            _frameHandler = null;
        }
    }

    private void OnHelperFrame(HelperPipeFrame frame)
    {
        if (frame.Type != HelperMessageType.ClipboardOffer)
        {
            if (frame.Type == HelperMessageType.ClipboardAck)
            {
                ClipboardAckPayload? ack = HelperPipeProtocol.DecodeJson<ClipboardAckPayload>(frame.Payload);
                if (ack is not null)
                {
                    _supervisor.Log($"[clipboard] 助手写入回执 status={ack.Status} reason={ack.Reason ?? "无"}");
                }
            }
            return;
        }
        if (!HelperClipboardPayload.TryDecode(frame.Payload, out ClipboardPayload? payload, out string? error) || payload is null)
        {
            _supervisor.Log($"[clipboard] 助手剪贴板载荷无效: {error}");
            return;
        }
        Interlocked.Increment(ref _offersReceived);
        ClipboardSession? session;
        lock (_gate)
        {
            session = _session;
        }
        if (session is null)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                ClipboardSendResult result = await session.SendAsync(payload, automatic: true, _cts.Token).ConfigureAwait(false);
                _supervisor.Log($"[clipboard] 助手剪贴板同步结果 status={result.Status} reason={result.Reason ?? "无"}");
            }
            catch (Exception ex)
            {
                _supervisor.Log($"[clipboard] 转发助手剪贴板失败: {ex.GetType().Name}");
            }
        }, CancellationToken.None);
    }

    private void OnRemoteContent(ClipboardPayload payload, string sourceDeviceId)
    {
        if (_disposed != 0)
        {
            return;
        }
        try
        {
            byte[] encoded = HelperClipboardPayload.Encode(payload);
            Interlocked.Increment(ref _appliesSent);
            _ = _supervisor.SendFireAndForgetAsync(HelperMessageType.ClipboardApply, encoded, 0, _cts.Token);
            string kind = payload.Kind == ClipboardContentKind.Text ? "文本" : "图片";
            _supervisor.Log($"[clipboard] 已转发远端{kind}剪贴板到助手（来源 {sourceDeviceId}）");
        }
        catch (Exception ex)
        {
            _supervisor.Log($"[clipboard] 编码远端剪贴板失败: {ex.GetType().Name}");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        Detach();
        _cts.Cancel();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>服务侧视频会话：经 IPC video_start/video_ready/video_frame/video_credit 接收助手编码帧并对 ARQ 进行流控。</summary>
internal sealed class IpcVideoSession : IHostVideoSession
{
    private readonly HelperSupervisor _supervisor;
    private readonly VideoPipelineOptions _pipeline;
    private readonly Channel<EncodedVideoFrame> _frames;
    private readonly Action<HelperPipeFrame>? _frameHandler;
    private VideoFormat _format;
    private string _codec = "H264";
    private string _encoderName = "助手编码器";
    private bool _hardware;
    private string? _fallbackReason;
    private string _captureSource = "none";
    private HostDesktopState _desktopState;
    private long _droppedFrames;
    private int _disposed;

    public IpcVideoSession(HelperSupervisor supervisor, VideoPipelineOptions pipeline)
    {
        _supervisor = supervisor;
        _pipeline = pipeline;
        _desktopState = supervisor.CurrentState;
        _frames = Channel.CreateBounded<EncodedVideoFrame>(new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _frameHandler = OnFrame;
        _supervisor.FrameReceived += _frameHandler;
    }

    public VideoFormat Format => _format;
    public string Codec => _codec;
    public string EncoderName => _encoderName;
    public bool IsHardware => _hardware;
    public string? FallbackReason => _fallbackReason;
    public string CaptureSource => _captureSource;
    public HostDesktopState DesktopState => _desktopState;
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    public async Task StartAsync(CancellationToken ct)
    {
        HelperPipeFrame ready = await _supervisor.RequestAsync(HelperMessageType.VideoStart, new VideoStartPayload
        {
            SessionId = 0,
            Generation = _supervisor.CurrentGeneration,
            Options = new HelperOptionsPayload
            {
                Fps = _pipeline.FrameRate,
                BitrateBps = _pipeline.BitRate,
                KeyFrameInterval = _pipeline.KeyFrameInterval,
                PreferHardware = _pipeline.PreferHardwareEncode,
            },
        }, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        VideoReadyPayload? payload = HelperPipeProtocol.DecodeJson<VideoReadyPayload>(ready.Payload);
        if (payload is null || payload.Width <= 0 || payload.Height <= 0)
        {
            throw new InvalidDataException("助手 video_ready 载荷非法");
        }
        _format = new VideoFormat(payload.Width & ~1, payload.Height & ~1, payload.Fps > 0 ? payload.Fps : _pipeline.FrameRate);
        _codec = string.IsNullOrEmpty(payload.Codec) ? "H264" : payload.Codec;
        _encoderName = string.IsNullOrEmpty(payload.Encoder) ? "助手编码器" : payload.Encoder;
        _hardware = payload.Hardware;
        _fallbackReason = payload.FallbackReason;
        _captureSource = payload.CaptureSource;
        HostDesktopState current = _supervisor.CurrentState;
        _desktopState = current with { CaptureSource = string.IsNullOrEmpty(payload.CaptureSource) ? current.CaptureSource : payload.CaptureSource };
        _supervisor.Log($"[service][video] 助手视频就绪: {_format} 编码器={_encoderName} 硬件={_hardware} 源={_captureSource}");
    }

    private void OnFrame(HelperPipeFrame frame)
    {
        if (frame.Type == HelperMessageType.VideoFrame)
        {
            if (!HelperVideoFramePayload.TryDecode(frame.Payload, out EncodedVideoFrame? videoFrame, out string? error) || videoFrame is null)
            {
                _supervisor.Log($"[service][video] video_frame 解码失败: {error}");
                return;
            }
            if (!_frames.Writer.TryWrite(videoFrame))
            {
                Interlocked.Increment(ref _droppedFrames);
            }
        }
        else if (frame.Type == HelperMessageType.VideoReady)
        {
            VideoReadyPayload? payload = HelperPipeProtocol.DecodeJson<VideoReadyPayload>(frame.Payload);
            if (payload is not null && payload.Width > 0 && payload.Height > 0)
            {
                _format = new VideoFormat(payload.Width & ~1, payload.Height & ~1, payload.Fps > 0 ? payload.Fps : _pipeline.FrameRate);
                _encoderName = string.IsNullOrEmpty(payload.Encoder) ? _encoderName : payload.Encoder;
                _hardware = payload.Hardware;
                _fallbackReason = payload.FallbackReason;
                _captureSource = payload.CaptureSource;
            }
        }
    }

    public async Task<EncodedVideoFrame?> ReadFrameAsync(CancellationToken ct)
    {
        try
        {
            return await _frames.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public Task RequestKeyFrameAsync(CancellationToken ct = default)
    {
        if (_disposed != 0 || !_supervisor.HasConnection)
        {
            return Task.CompletedTask;
        }
        return _supervisor.SendFireAndForgetAsync(HelperMessageType.VideoKeyframe, Array.Empty<byte>(), 0, ct);
    }

    public async Task FrameSentAsync(EncodedVideoFrame frame, CancellationToken ct = default)
    {
        if (_disposed != 0 || !_supervisor.HasConnection)
        {
            return;
        }
        try
        {
            await _supervisor.SendJsonAsync(HelperMessageType.VideoCredit, new VideoCreditPayload
            {
                Frames = 1,
                Bytes = frame.Payload.Length,
            }, 0, HelperPipeFlags.None, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _supervisor.FrameReceived -= _frameHandler;
        _frames.Writer.TryComplete();
        if (_supervisor.HasConnection)
        {
            try
            {
                await _supervisor.SendFireAndForgetAsync(HelperMessageType.VideoStop, HelperPipeProtocol.EncodeJson(new VideoStopPayload
                {
                    Reason = "session_ended",
                }), 0, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        await _supervisor.NotifyVideoSessionDisposedAsync(this).ConfigureAwait(false);
    }
}
