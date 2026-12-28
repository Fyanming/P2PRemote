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
    private readonly SemaphoreSlim _sasGate = new(1, 1);
    private readonly object _pendingGate = new();
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingDisplay = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingSas = new(StringComparer.Ordinal);
    private CancellationTokenSource? _runCts;
    private Task? _controlLoopTask;
    private long _lastKeyFrameRequestMs;
    private long _requestSeq;
    private volatile bool _acceptFrames = true;

    /// <param name="helloTimeout">
    /// 等待被控端 hello 的超时；null 保持默认 15 秒（CLI/probe 兼容）。
    /// 传 <see cref="Timeout.InfiniteTimeSpan"/> 时只受 runCts（取消/连接关闭/error 消息）控制，由上层状态机负责 15 秒 UX 超时。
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

    /// <summary>收到被控端 hello 时在控制器线程触发（不改变会话流程；切换/新世代可能重复触发）。</summary>
    public event Action<ControlMessage>? HostHelloReceived;

    /// <summary>收到被控端 desktop_state（等待登录/无桌面/切换/恢复）时触发。</summary>
    public event Action<DesktopStateWire>? DesktopStateReceived;

    /// <summary>最近一次从被控端 hello 收到的能力信息。</summary>
    public ControlMessage? HostHello { get; private set; }

    /// <summary>最近一次被控端声明的能力位（client_hello/desktop_state/hello 合并）。</summary>
    public string[] HostCapabilities { get; private set; } = Array.Empty<string>();

    /// <summary>最近一次被控端上报的桌面状态（旧 Host 保持 null）。</summary>
    public DesktopStateWire? HostDesktopState { get; private set; }

    /// <summary>旧控制端兼容模拟：为 true 时不发送 client_hello（用于验证旧客户端兼容矩阵）。</summary>
    public bool LegacyMode { get; set; }

    /// <summary>最近一次被控端上报/回执的显示状态。</summary>
    public DisplayState? HostDisplayState { get; private set; }

    public async Task<ControllerSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _runCts = runCts;
        var sw = Stopwatch.StartNew();
        int received = 0, decoded = 0, rendered = 0, decodeErrors = 0;
        long receivedBytes = 0;
        double decodeMsTotal = 0, renderMsTotal = 0;
        string? lastError = null;

        try
        {
            if (!LegacyMode)
            {
                await _control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.ClientHello,
                    ProtocolVersion = ControlChannel.ExtendedProtocolVersion,
                    Capabilities = Session.Host.HostCapabilities.ClientHello,
                }, runCts.Token).ConfigureAwait(false);
            }
            await _control.SendAsync(new ControlMessage { Type = ControlMessageTypes.StartVideo }, runCts.Token).ConfigureAwait(false);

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
                            UpdateHostHello(msg);
                            hello = msg;
                            break;
                        }
                        if (msg.Type == ControlMessageTypes.DesktopState && msg.DesktopState is not null)
                        {
                            // 等待用户登录/无可用桌面/切换中：保持连接且不触发首帧超时（规范 9.1/9.3）。
                            if (_helloTimeout != Timeout.InfiniteTimeSpan)
                            {
                                helloTcs.CancelAfter(Timeout.Infinite);
                            }
                            UpdateDesktopState(msg.DesktopState, msg.Capabilities);
                            continue;
                        }
                        if (msg.Type == ControlMessageTypes.Error)
                        {
                            if (!LegacyMode && msg.Retryable == true && string.Equals(msg.Code, "desktop_unavailable", StringComparison.Ordinal))
                            {
                                if (_helloTimeout != Timeout.InfiniteTimeSpan)
                                {
                                    helloTcs.CancelAfter(Timeout.Infinite);
                                }
                                UpdateDesktopState(new DesktopStateWire
                                {
                                    State = "waiting_for_login",
                                    Reason = msg.Message,
                                    RetryAfterMs = 1000,
                                }, msg.Capabilities);
                                continue;
                            }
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
                if (!_acceptFrames)
                {
                    // 桌面切换/等待中丢弃旧世代帧，防止显示旧桌面/黑帧。
                    continue;
                }
                received++;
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
            FailPendingDisplay(new ConnectionClosedException("会话已结束"));
            FailPendingSas(new ConnectionClosedException("会话已结束"));
            _controlLoopTask = null;
            _runCts = null;
        }

        double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        return new ControllerSessionStats
        {
            FramesReceived = received,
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

    /// <summary>发送 Ctrl+Alt+Del 请求（input.sas → input.sas.result）；仅当 HostCapabilities 含 sas 时可用。</summary>
    public async Task<ControlMessage> SendSasAsync(CancellationToken ct = default)
    {
        if (_runCts is null)
        {
            throw new InvalidOperationException("会话尚未开始或已结束");
        }
        await _sasGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string requestId = Interlocked.Increment(ref _requestSeq).ToString();
            var tcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pendingGate)
            {
                _pendingSas[requestId] = tcs;
            }
            try
            {
                await _control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.InputSas,
                    RequestId = requestId,
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_pendingGate)
                {
                    _pendingSas.Remove(requestId);
                }
                throw;
            }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("等待 Ctrl+Alt+Del 回执超时");
            }
            finally
            {
                lock (_pendingGate)
                {
                    _pendingSas.Remove(requestId);
                }
            }
        }
        finally
        {
            _sasGate.Release();
        }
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
                if (msg.Type == ControlMessageTypes.InputSasResult && msg.RequestId is not null)
                {
                    TaskCompletionSource<ControlMessage>? tcs = null;
                    lock (_pendingGate)
                    {
                        if (_pendingSas.Remove(msg.RequestId, out tcs))
                        {
                        }
                    }
                    tcs?.TrySetResult(msg);
                    continue;
                }
                if (msg.Type == ControlMessageTypes.DesktopState && msg.DesktopState is not null)
                {
                    UpdateDesktopState(msg.DesktopState, msg.Capabilities);
                    continue;
                }
                if (msg.Type == ControlMessageTypes.Hello)
                {
                    UpdateHostHello(msg);
                    HostHello = msg;
                    HostDisplayState = msg.Display;
                    try
                    {
                        HostHelloReceived?.Invoke(msg);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[controller] 新 hello 事件订阅者异常已忽略: {ex.Message}");
                    }
                    continue;
                }
                if (msg.Type == ControlMessageTypes.Error)
                {
                    _log?.Invoke($"[controller] 被控端错误 code={msg.Code ?? "-"} message={msg.Message ?? "-"} retryable={msg.Retryable}");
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
            FailPendingSas(new ConnectionClosedException("控制信道已关闭"));
        }
    }

    private void UpdateHostHello(ControlMessage hello)
    {
        if (hello.Capabilities is { Length: > 0 } caps)
        {
            HostCapabilities = caps;
        }
        if (hello.DesktopState is not null)
        {
            HostDesktopState = hello.DesktopState;
        }
        _acceptFrames = true;
    }

    private void UpdateDesktopState(DesktopStateWire state, string[]? capabilities)
    {
        HostDesktopState = state;
        if (!state.IsActive)
        {
            _acceptFrames = false;
        }
        if (capabilities is { Length: > 0 } caps)
        {
            HostCapabilities = caps;
        }
        try
        {
            DesktopStateReceived?.Invoke(state);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] desktop_state 事件订阅者异常已忽略: {ex.Message}");
        }
    }

    private void FailPendingSas(Exception error)
    {
        List<TaskCompletionSource<ControlMessage>> pending;
        lock (_pendingGate)
        {
            pending = _pendingSas.Values.ToList();
            _pendingSas.Clear();
        }
        foreach (var tcs in pending)
        {
            tcs.TrySetException(error);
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
        _sasGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
