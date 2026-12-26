using System.Diagnostics;
using P2PRemote.Session.Display;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session;

/// <summary>
/// 控制端会话：发送 start_video → 从 mux 信道 1 接收编码帧 → 解码 → 渲染。
/// 解码失败时向被控端请求关键帧并继续；同时处理后端控制消息（显示控制请求/回执）。
/// </summary>
public sealed class RemoteSessionController : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly IVideoDecoder _decoder;
    private readonly IVideoRenderer _renderer;
    private readonly VideoFrameChannel _video;
    private readonly ControlChannel _control;
    private readonly Action<string>? _log;
    private readonly TimeSpan _helloTimeout;
    private readonly SemaphoreSlim _displayGate = new(1, 1);
    private readonly object _pendingGate = new();
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingDisplay = new(StringComparer.Ordinal);
    private CancellationTokenSource? _runCts;
    private Task? _controlLoopTask;
    private long _lastKeyFrameRequestMs;
    private long _requestSeq;

    /// <param name="helloTimeout">
    /// 等待被控端 hello 的超时；null 保持默认 15 秒（CLI/probe 兼容）。
    /// 传 <see cref="Timeout.InfiniteTimeSpan"/> 时只受 runCts（取消/连接关闭/error 消息）控制，由上层状态机负责 30 秒 UX 超时（低带宽首帧更宽容）。
    /// </param>
    public RemoteSessionController(
        ArqConnection connection,
        IVideoDecoder decoder,
        IVideoRenderer renderer,
        Action<string>? log = null,
        TimeSpan? helloTimeout = null)
    {
        _connection = connection;
        _decoder = decoder;
        _renderer = renderer;
        _video = new VideoFrameChannel(connection);
        _control = new ControlChannel(connection);
        _log = log;
        _helloTimeout = helloTimeout ?? TimeSpan.FromSeconds(15);
    }

    /// <summary>收到被控端 hello 时在控制器线程触发（不改变会话流程）。</summary>
    public event Action<ControlMessage>? HostHelloReceived;

    /// <summary>最近一次从被控端 hello 收到的能力信息。</summary>
    public ControlMessage? HostHello { get; private set; }

    /// <summary>最近一次被控端上报/回执的显示状态。</summary>
    public DisplayState? HostDisplayState { get; private set; }

    /// <summary>本端协商路径（relay/direct/lan），在 RunAsync 前设置并随 start_video 提供给被控端作策略提示。</summary>
    public string? NegotiatedPath { get; set; }
    public int? RequestedWidth { get; set; }
    public int? RequestedHeight { get; set; }
    public int? RequestedFps { get; set; }

    /// <summary>被控端下发的路径策略（video.policy：实际分辨率/帧率/码率/降级提示；中继自适应也会更新）。</summary>
    public ControlMessage? VideoPolicy { get; private set; }

    /// <summary>收到 video.policy 时在控制循环线程触发（订阅者异常被隔离）。</summary>
    public event Action<ControlMessage>? VideoPolicyReceived;

    /// <summary>BLK-03：首帧等待期间周期重试请求关键帧（默认 6s 一次，可通过属性调整/关闭），参数为累计重试次数。</summary>
    public TimeSpan FirstFrameRetryInterval { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>首帧等待中发起关键帧重试请求时触发（后台线程；UI 需切回 Dispatcher）。</summary>
    public event Action<int>? FirstFrameRetryRequested;

    public async Task<ControllerSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _runCts = runCts;
        var sw = Stopwatch.StartNew();
        int received = 0, decoded = 0, rendered = 0, decodeErrors = 0;
        Task? firstFrameRetryTask = null;
        long receivedBytes = 0;
        double decodeMsTotal = 0, renderMsTotal = 0;
        string? lastError = null;

        try
        {
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.StartVideo,
                Path = NegotiatedPath,
                Width = RequestedWidth,
                Height = RequestedHeight,
                Fps = RequestedFps,
            }, runCts.Token).ConfigureAwait(false);

            ControlMessage? hello = null;
            using (var helloTcs = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token))
            {
                if (_helloTimeout != Timeout.InfiniteTimeSpan)
                {
                    helloTcs.CancelAfter(_helloTimeout);
                }
                try
                {
                    while (true)
                    {
                        var msg = await _control.ReceiveAsync(helloTcs.Token).ConfigureAwait(false);
                        if (msg is null)
                        {
                            throw new ConnectionClosedException();
                        }
                        if (msg.Type == ControlMessageTypes.Hello)
                        {
                            hello = msg;
                            break;
                        }
                        if (msg.Type == ControlMessageTypes.Error)
                        {
                            throw new InvalidOperationException(msg.Message ?? "被控端拒绝连接");
                        }
                    }
                }
                catch (OperationCanceledException) when (!runCts.IsCancellationRequested)
                {
                    throw new TimeoutException("等待被控端 hello 超时");
                }
            }
            HostHello = hello;
            HostDisplayState = hello.Display;
            _log?.Invoke($"[controller] 对端编码器={hello.Encoder} 硬件={hello.Hardware} 回退={hello.Reason ?? "无"} 输出={hello.Width}x{hello.Height}@{hello.Fps}");
            try
            {
                HostHelloReceived?.Invoke(hello);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[controller] hello 事件订阅者异常已忽略: {ex.Message}");
            }

            // hello 之后由后台控制循环持续接收 display.result 等消息，避免与帧循环竞争读取控制信道。
            _controlLoopTask = Task.Run(() => ControlLoopAsync(runCts.Token), CancellationToken.None);
            // BLK-03：首帧未到达期间周期性请求关键帧并提示（低带宽中继大关键帧/自适应降档需要重试与更长等待）
            TimeSpan retryInterval = FirstFrameRetryInterval;
            firstFrameRetryTask = Task.Run(async () =>
            {
                int retries = 0;
                try
                {
                    while (!runCts.IsCancellationRequested && Volatile.Read(ref received) == 0 && retryInterval > TimeSpan.Zero)
                    {
                        await Task.Delay(retryInterval, runCts.Token).ConfigureAwait(false);
                        if (runCts.IsCancellationRequested || Volatile.Read(ref received) > 0)
                        {
                            break;
                        }
                        retries++;
                        _log?.Invoke($"[controller] 首帧等待中：重试请求关键帧 #{retries}（低带宽中继将按策略降档/重建编码器）");
                        try
                        {
                            FirstFrameRetryRequested?.Invoke(retries);
                        }
                        catch (Exception ex)
                        {
                            _log?.Invoke($"[controller] 首帧重试事件订阅者异常已忽略: {ex.Message}");
                        }
                        await RequestKeyFrameAsync(runCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[controller] 首帧重试请求异常: {ex.Message}");
                }
            }, CancellationToken.None);

            while (!runCts.IsCancellationRequested)
            {
                EncodedVideoFrame? frame;
                try
                {
                    frame = await _video.ReceiveAsync(runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
                if (frame is null)
                {
                    break;
                }
                Interlocked.Increment(ref received);
                receivedBytes += frame.WireSize;

                long decodeStart = Stopwatch.GetTimestamp();
                IReadOnlyList<DecodedVideoFrame> decodedFrames;
                try
                {
                    decodedFrames = await _decoder.DecodeAsync(frame, runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    decodeErrors++;
                    lastError = ex.Message;
                    _log?.Invoke($"[controller] 解码失败 seq={frame.Sequence}: {ex.Message}");
                    await RequestKeyFrameAsync(runCts.Token).ConfigureAwait(false);
                    continue;
                }
                double decodeMs = Stopwatch.GetElapsedTime(decodeStart).TotalMilliseconds;

                foreach (var decodedFrame in decodedFrames)
                {
                    decoded++;
                    decodeMsTotal += decodeMs;
                    long renderStart = Stopwatch.GetTimestamp();
                    _renderer.Render(decodedFrame);
                    renderMsTotal += Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
                    decodedFrame.Dispose();
                    rendered++;
                }
            }
        }
        finally
        {
            runCts.Cancel();
            var controlLoop = _controlLoopTask;
            if (controlLoop is not null)
            {
                try
                {
                    await controlLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (firstFrameRetryTask is not null)
            {
                try
                {
                    await firstFrameRetryTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            FailPendingDisplay(new ConnectionClosedException("会话已结束"));
            _controlLoopTask = null;
            _runCts = null;
        }

        double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        return new ControllerSessionStats
        {
            FramesReceived = Volatile.Read(ref received),
            FramesDecoded = decoded,
            FramesRendered = rendered,
            DecodeErrors = decodeErrors,
            ReceivedBytes = receivedBytes,
            ElapsedSeconds = elapsed,
            Fps = rendered / elapsed,
            BitrateMbps = receivedBytes * 8.0 / elapsed / 1_000_000.0,
            AverageDecodeMs = decoded > 0 ? decodeMsTotal / decoded : 0,
            AverageRenderMs = rendered > 0 ? renderMsTotal / rendered : 0,
            Decoder = _decoder.Name,
            HardwareDecoder = _decoder.IsHardware,
            FallbackReason = _decoder.FallbackReason,
            LastError = lastError,
        };
    }

    /// <summary>向被控端发送显示控制请求并等待回执（控制信道 display.request / display.result）。</summary>
    public async Task<ControlMessage> SendDisplayRequestAsync(
        string action,
        int? width = null,
        int? height = null,
        int? refreshHz = null,
        int? scalePercent = null,
        bool? enabled = null,
        bool? monitorOff = null,
        CancellationToken ct = default)
    {
        if (_runCts is null)
        {
            throw new InvalidOperationException("会话尚未开始或已结束");
        }
        await _displayGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string requestId = Interlocked.Increment(ref _requestSeq).ToString();
            var tcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pendingGate)
            {
                _pendingDisplay[requestId] = tcs;
            }
            try
            {
                await _control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.DisplayRequest,
                    RequestId = requestId,
                    Action = action,
                    Width = width,
                    Height = height,
                    RefreshHz = refreshHz,
                    ScalePercent = scalePercent,
                    Enabled = enabled,
                    MonitorOff = monitorOff,
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_pendingGate)
                {
                    _pendingDisplay.Remove(requestId);
                }
                throw;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                ControlMessage result = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (result.Display is not null && result.Ok == true)
                {
                    HostDisplayState = result.Display;
                }
                return result;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"等待被控端显示控制回执超时（{action}）");
            }
            finally
            {
                lock (_pendingGate)
                {
                    _pendingDisplay.Remove(requestId);
                }
            }
        }
        finally
        {
            _displayGate.Release();
        }
    }

    /// <summary>P1-08：会话中下发帧率上限（控制信道 video.params），由被控端按路径上限生效并回 video.policy。</summary>
    public async Task SetVideoFpsAsync(int fps, CancellationToken ct = default)
    {
        if (_runCts is null)
        {
            return;
        }
        RequestedFps = fps;
        await _control.SendAsync(new ControlMessage
        {
            Type = ControlMessageTypes.SetVideoParams,
            Fps = fps,
        }, ct).ConfigureAwait(false);
    }

    public Task<ControlMessage> SetDisplayModeAsync(int width, int height, int? refreshHz = null, CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.SetMode, width: width, height: height, refreshHz: refreshHz, ct: ct);

    public Task<ControlMessage> SetDisplayScaleAsync(int scalePercent, CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.SetScale, scalePercent: scalePercent, ct: ct);

    public Task<ControlMessage> RestoreDisplayAsync(CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.Restore, ct: ct);

    public Task<ControlMessage> SetMonitorOffAsync(bool off, CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.MonitorOff, monitorOff: off, enabled: off, ct: ct);

    public Task<ControlMessage> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.VirtualDisplay, enabled: enabled, ct: ct);

    public Task<ControlMessage> QueryDisplayStateAsync(CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.GetState, ct: ct);

    private async Task ControlLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ControlMessage? msg;
                try
                {
                    msg = await _control.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
                if (msg is null)
                {
                    break;
                }
                if (msg.Type == ControlMessageTypes.VideoPolicy)
                {
                    VideoPolicy = msg;
                    try
                    {
                        VideoPolicyReceived?.Invoke(msg);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[controller] video.policy 订阅者异常已忽略: {ex.Message}");
                    }
                    continue;
                }
                if (msg.Type == ControlMessageTypes.DisplayResult && msg.RequestId is not null)
                {
                    TaskCompletionSource<ControlMessage>? tcs = null;
                    lock (_pendingGate)
                    {
                        if (_pendingDisplay.Remove(msg.RequestId, out tcs))
                        {
                        }
                    }
                    tcs?.TrySetResult(msg);
                    continue;
                }
                _log?.Invoke($"[controller] 收到未处理控制消息 type={msg.Type}");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] 控制信道循环异常: {ex.Message}");
        }
        finally
        {
            FailPendingDisplay(new ConnectionClosedException("控制信道已关闭"));
        }
    }

    private void FailPendingDisplay(Exception error)
    {
        List<TaskCompletionSource<ControlMessage>> pending;
        lock (_pendingGate)
        {
            pending = _pendingDisplay.Values.ToList();
            _pendingDisplay.Clear();
        }
        foreach (var tcs in pending)
        {
            tcs.TrySetException(error);
        }
    }

    private async ValueTask RequestKeyFrameAsync(CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastKeyFrameRequestMs) < 300)
        {
            return;
        }
        Interlocked.Exchange(ref _lastKeyFrameRequestMs, now);
        try
        {
            await _control.SendAsync(new ControlMessage { Type = ControlMessageTypes.RequestKeyFrame }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            _runCts?.Cancel();
        }
        catch
        {
        }
        _displayGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
