using System.Diagnostics;
using P2PRemote.Session.Diagnostics;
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
    private readonly string? _agentVersion;
    private readonly SemaphoreSlim _displayGate = new(1, 1);
    private readonly SemaphoreSlim _sasGate = new(1, 1);
    private string? _resumeId;
    public string? LastPauseResumeId => _resumeId;
    private readonly object _pendingGate = new();
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingDisplay = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingSas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pendingRenegotiate = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<ControlMessage>> _pauseAcks = new(StringComparer.Ordinal);
    private CancellationTokenSource? _runCts;
    private Task? _controlLoopTask;
    private CancellationTokenSource? _lockHeartbeatCts;
    private long _lastKeyFrameRequestMs;
    private long _requestSeq;
    private volatile bool _acceptFrames = true;

    /// <summary>host.lock 心跳间隔（锁定激活期间发送 host.lock(heartbeat) 刷新被控端看门狗）。</summary>
    public TimeSpan LockHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>收到被控端 host.lock.state（看门狗强制释放/会话还原）时触发。</summary>
    public event Action<ControlMessage>? HostLockStateReceived;

    /// <summary>被控端键鼠锁是否处于激活状态（控制端视角）。</summary>
    public bool HostInputLockActive { get; private set; }

    /// <param name="helloTimeout">
    /// 等待被控端 hello 的超时；null 保持默认 15 秒（CLI/probe 兼容）。
    /// 传 <see cref="Timeout.InfiniteTimeSpan"/> 时只受 runCts（取消/连接关闭/error 消息）控制，由上层状态机负责 15 秒 UX 超时。
    /// </param>
    public RemoteSessionController(
        ArqConnection connection,
        IVideoDecoder decoder,
        IVideoRenderer renderer,
        Action<string>? log = null,
        TimeSpan? helloTimeout = null,
        string? agentVersion = null)
    {
        _connection = connection;
        _decoder = decoder;
        _renderer = renderer;
        _video = new VideoFrameChannel(connection);
        _control = new ControlChannel(connection);
        _log = log;
        _helloTimeout = helloTimeout ?? TimeSpan.FromSeconds(15);
        _agentVersion = agentVersion;
    }

    /// <summary>收到被控端 hello 时在控制器线程触发（不改变会话流程；切换/新世代可能重复触发）。</summary>
    public event Action<ControlMessage>? HostHelloReceived;

    /// <summary>收到被控端 desktop_state（等待登录/无桌面/切换/恢复）时触发。</summary>
    public event Action<DesktopStateWire>? DesktopStateReceived;

    /// <summary>被控端通知正在更新（session.updating）时触发。</summary>
    public event Action<ControlMessage>? SessionUpdatingReceived;

    /// <summary>收到 bye（含 reason/code/retryAfterMs）时触发。</summary>
    public event Action<ControlMessage>? ByeReceived;

    /// <summary>收到被控端 video.renegotiate.result（编码参数热重配回执）时触发。</summary>
    public event Action<ControlMessage>? VideoRenegotiateResultReceived;

    /// <summary>会话建立后收到 error（扩展 code/updating 字段）时触发。</summary>
    public event Action<ControlMessage>? ErrorReceived;

    /// <summary>最近一次从被控端 hello 收到的能力信息。</summary>
    public ControlMessage? HostHello { get; private set; }

    /// <summary>最近一次被控端声明的能力位（client_hello/desktop_state/hello 合并）。</summary>
    public string[] HostCapabilities { get; private set; } = Array.Empty<string>();

    /// <summary>最近一次被控端上报的桌面状态（旧 Host 保持 null）。</summary>
    public DesktopStateWire? HostDesktopState { get; private set; }

    /// <summary>旧控制端兼容模拟：为 true 时不发送 client_hello（用于验证旧客户端兼容矩阵）。</summary>
    public bool LegacyMode { get; set; }

    /// <summary>会话是否已按控制信道协议暂停。</summary>
    public bool IsPaused { get; private set; }

    /// <summary>被控端是否正在更新（session.updating 或 bye(reason=updating)）。</summary>
    public bool HostUpdating { get; private set; }

    /// <summary>被控端是否在 hello 中声明 session.update.v1 能力（旧版对端为 false）。</summary>
    public bool HostSupportsUpdateProtocol => HostCapabilities.Contains(ControlChannel.UpdateCapability, StringComparer.Ordinal)
        || HostHello?.Capabilities?.Contains(ControlChannel.UpdateCapability) == true;

    /// <summary>收到被控端方向 session.pause 请求时触发（控制端据此暂停本地捕获/功能）。</summary>
    public event Action<ControlMessage>? SessionPauseReceived;

    /// <summary>收到 session.resume 时触发。</summary>
    public event Action<ControlMessage>? SessionResumed;

    public string? ByeReason { get; private set; }

    public string? ByeMessage { get; private set; }

    public int? HostRetryAfterMs { get; private set; }

    /// <summary>最近一次被控端上报/回执的显示状态。</summary>
    public DisplayState? HostDisplayState { get; private set; }

    public async Task<ControllerSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _runCts = runCts;
        var sw = Stopwatch.StartNew();
        string diagSession = $"0x{_connection.SessionId:X8}";
        int received = 0, decoded = 0, rendered = 0, decodeErrors = 0;
        long receivedBytes = 0;
        double decodeMsTotal = 0, renderMsTotal = 0;
        bool firstFrameLogged = false;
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
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.StartVideo,
                AgentVersion = _agentVersion,
                Capabilities = new[] { ControlChannel.UpdateCapability },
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
                            string? errorCode = msg.ErrorCode ?? msg.Code;
                            _log?.Invoke($"[controller] 被控端拒绝/中止连接 code={errorCode ?? "无"} message={msg.Message ?? "无"} retryable={msg.Retryable == true}");
                            throw new HostErrorException(errorCode, msg.Message ?? "被控端拒绝连接", msg.Retryable == true);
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
            DiagnosticLog.Write("controller", "host_hello", diagSession, null,
                ("encoder", hello.Encoder),
                ("hardware", hello.Hardware),
                ("fallback", hello.Reason),
                ("width", hello.Width),
                ("height", hello.Height),
                ("fps", hello.Fps),
                ("elapsed_ms", sw.ElapsedMilliseconds));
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
                    TryPublishFrameSnapshot(decodedFrame);
                    decodedFrame.Dispose();
                    rendered++;
                    if (!firstFrameLogged)
                    {
                        firstFrameLogged = true;
                        DiagnosticLog.Write("controller", "first_video_frame", diagSession, null,
                            ("seq", decodedFrame.Sequence),
                            ("key_frame", decodedFrame.IsKeyFrame),
                            ("width", decodedFrame.Width),
                            ("height", decodedFrame.Height),
                            ("decode_ms", decodeMs),
                            ("render_ms", Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds),
                            ("elapsed_ms", sw.ElapsedMilliseconds));
                    }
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
            FailPendingRequests(new ConnectionClosedException("会话已结束"));
            FailPendingRenegotiate(new ConnectionClosedException("会话已结束"));
            StopLockHeartbeat();
            HostInputLockActive = false;
            _controlLoopTask = null;
            _runCts = null;
        }

        double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        DiagnosticLog.Write("controller", "session_end", diagSession, null,
            ("frames_received", received),
            ("frames_decoded", decoded),
            ("frames_rendered", rendered),
            ("decode_errors", decodeErrors),
            ("elapsed_s", elapsed),
            ("fps", rendered / elapsed),
            ("bitrate_mbps", receivedBytes * 8.0 / elapsed / 1_000_000.0),
            ("avg_decode_ms", decoded > 0 ? decodeMsTotal / decoded : 0),
            ("avg_render_ms", rendered > 0 ? renderMsTotal / rendered : 0),
            ("last_error", lastError is null ? null : DiagnosticMask.SafeText(lastError)));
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
        int? monitorIndex = null,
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
                    MonitorIndex = monitorIndex,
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

    /// <summary>通用请求/回执：display.request 之外的 audio.request/host.mute/host.lock/privacy.screen（10s 超时）。</summary>
    private async Task<ControlMessage> SendFeatureRequestAsync(ControlMessage request, CancellationToken ct)
    {
        if (_runCts is null)
        {
            throw new InvalidOperationException("会话尚未开始或已结束");
        }
        string requestId = Interlocked.Increment(ref _requestSeq).ToString();
        request.RequestId = requestId;
        var tcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate)
        {
            _pendingRequests[requestId] = tcs;
        }
        try
        {
            await _control.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_pendingGate)
            {
                _pendingRequests.Remove(requestId);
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
            throw new TimeoutException($"等待被控端回执超时（{request.Type}）");
        }
        finally
        {
            lock (_pendingGate)
            {
                _pendingRequests.Remove(requestId);
            }
        }
    }

    /// <summary>
    /// 请求被控端启动/停止音频采集回传（audio.request → audio.result）。
    /// 成功后 PCM 帧经信道 6 到达（AudioClientSession）。
    /// </summary>
    public Task<ControlMessage> SendAudioRequestAsync(bool enabled, CancellationToken ct = default) =>
        SendFeatureRequestAsync(new ControlMessage { Type = ControlMessageTypes.AudioRequest, Enabled = enabled }, ct);

    /// <summary>请求被控端主输出静音/取消静音（host.mute → host.mute.result，回执携带实际状态）。</summary>
    public Task<ControlMessage> SendHostMuteAsync(bool muted, CancellationToken ct = default) =>
        SendFeatureRequestAsync(new ControlMessage { Type = ControlMessageTypes.HostMute, Muted = muted }, ct);

    /// <summary>
    /// 请求锁定/解锁被控端键鼠（host.lock → host.lock.result）。
    /// 锁定成功后控制端自动周期发送心跳；心跳中断（断连/崩溃）时被控端看门狗超时强制释放。
    /// </summary>
    public async Task<ControlMessage> SendHostLockAsync(bool enabled, CancellationToken ct = default)
    {
        ControlMessage result = await SendFeatureRequestAsync(new ControlMessage
        {
            Type = ControlMessageTypes.HostLock,
            Enabled = enabled,
            Reason = enabled ? "controller_lock" : "controller_unlock",
        }, ct).ConfigureAwait(false);
        if (result.Ok == true)
        {
            HostInputLockActive = enabled;
            if (enabled)
            {
                StartLockHeartbeat();
            }
            else
            {
                StopLockHeartbeat();
            }
        }
        return result;
    }

    /// <summary>请求隐私屏开关（privacy.screen → privacy.screen.result）。本轮为尽力而为策略（mode/warning 如实上报）。</summary>
    public Task<ControlMessage> SendPrivacyScreenAsync(bool enabled, CancellationToken ct = default) =>
        SendFeatureRequestAsync(new ControlMessage { Type = ControlMessageTypes.PrivacyScreen, Enabled = enabled }, ct);

    private void StartLockHeartbeat()
    {
        lock (_pendingGate)
        {
            if (_lockHeartbeatCts is not null)
            {
                return;
            }
            _lockHeartbeatCts = new CancellationTokenSource();
            CancellationToken token = _lockHeartbeatCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(LockHeartbeatInterval, token).ConfigureAwait(false);
                        await _control.SendAsync(new ControlMessage
                        {
                            Type = ControlMessageTypes.HostLock,
                            Enabled = true,
                            Action = "heartbeat",
                        }, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception)
                {
                    // 断连后由被控端看门狗兜底释放；不再重试。
                }
            }, CancellationToken.None);
        }
    }

    private void StopLockHeartbeat()
    {
        CancellationTokenSource? cts;
        lock (_pendingGate)
        {
            cts = _lockHeartbeatCts;
            _lockHeartbeatCts = null;
        }
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch
        {
            // StopLockHeartbeat：取消失败忽略，由下一次会话清理兜底。
        }
    }

    /// <summary>请求被控端上报显示器列表（display.request/list_monitors → display.result.monitors）。</summary>
    public Task<ControlMessage> ListHostMonitorsAsync(CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.ListMonitors, ct: ct);

    /// <summary>请求被控端切换采集目标显示器（display.request/set_monitor）。</summary>
    public Task<ControlMessage> SetHostMonitorAsync(int monitorIndex, CancellationToken ct = default) =>
        SendDisplayRequestAsync(DisplayActions.SetMonitor, monitorIndex: monitorIndex, ct: ct);

    /// <summary>
    /// 发送编码参数重新协商（video.renegotiate）：被控端热重配编码器（帧率/码率）并在下一关键帧生效；
    /// 失败时被控端保持原参数并返回错误。分辨率档位走 <see cref="SetDisplayModeAsync"/>（临时显示模式）。
    /// </summary>
    public async Task<ControlMessage> SendVideoRenegotiateAsync(
        int? fps = null,
        int? bitrateKbps = null,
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
                _pendingRenegotiate[requestId] = tcs;
            }
            try
            {
                await _control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.VideoRenegotiate,
                    RequestId = requestId,
                    TargetFps = fps,
                    BitrateKbps = bitrateKbps,
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_pendingGate)
                {
                    _pendingRenegotiate.Remove(requestId);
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
                throw new TimeoutException("等待被控端编码参数协商回执超时");
            }
            finally
            {
                lock (_pendingGate)
                {
                    _pendingRenegotiate.Remove(requestId);
                }
            }
        }
        finally
        {
            _displayGate.Release();
        }
    }

    /// <summary>
    /// 请求被控端暂停会话（session.pause → 等待 session.paused）。只暂停视频/输入/剪贴板/文件/端口映射，
    /// 信道 0 与 ARQ Ping 保活保持。超时或失败返回 false（调用方仍可继续本地更新流程）。
    /// </summary>
    public async Task<bool> SendSessionPauseAsync(
        string? reason = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (_runCts is null)
        {
            return false;
        }
        if (HostHello is not null && !HostSupportsUpdateProtocol)
        {
            _log?.Invoke("[controller] 被控端未声明 session.update.v1 能力，跳过 session.pause 握手");
            return false;
        }
        string resumeId = Guid.NewGuid().ToString("N");
        _resumeId = resumeId;
        var ackTcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate)
        {
            _pauseAcks[resumeId] = ackTcs;
        }
        int graceMs = (int)Math.Clamp((timeout ?? TimeSpan.FromSeconds(2)).TotalMilliseconds, 100, 30000);
        try
        {
            try
            {
                await _control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.SessionPause,
                    Reason = reason ?? "update",
                    ResumeId = resumeId,
                    GraceMs = graceMs,
                    Version = _agentVersion,
                    AgentVersion = _agentVersion,
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(2));
            ControlMessage ack = await ackTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!string.Equals(ack.ResumeId, resumeId, StringComparison.Ordinal))
            {
                _log?.Invoke($"[controller] session.paused resumeId 不匹配（期望 {resumeId}，收到 {ack.ResumeId ?? "无"}），拒绝假成功");
                return false;
            }
            if (ack.Accepted == false)
            {
                _log?.Invoke($"[controller] 被控端拒绝暂停会话 reason={ack.Reason ?? "无"} resumeId={resumeId}");
                return false;
            }
            IsPaused = true;
            _log?.Invoke($"[controller] 被控端已确认暂停会话 reason={ack.Reason ?? reason ?? "无"} resumeId={resumeId}");
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke($"[controller] 等待 session.paused 回执超时，继续本地更新流程");
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] 等待 session.paused 失败: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_pendingGate)
            {
                _pauseAcks.Remove(resumeId);
            }
        }
    }

    /// <summary>请求被控端恢复会话（session.resume）；用于本地更新失败/取消后继续远控。</summary>
    public async Task SendSessionResumeAsync(string? reason = null, CancellationToken ct = default)
    {
        if (_runCts is null)
        {
            return;
        }
        IsPaused = false;
        try
        {
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionResume,
                Reason = reason ?? "update_cancelled",
                ResumeId = _resumeId,
            }, ct).ConfigureAwait(false);
            _log?.Invoke($"[controller] 已请求恢复被控端会话 reason={reason ?? "update_cancelled"}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] 发送 session.resume 失败: {ex.Message}");
        }
    }

    /// <summary>控制端广播更新状态（session.updating：downloading/applying 等），供被控端展示。</summary>
    public async Task SendSessionUpdatingAsync(
        string updateRole,
        string updateState,
        string? version,
        int? progress = null,
        int? retryAfterMs = null,
        CancellationToken ct = default)
    {
        if (_runCts is null || HostHello is not null && !HostSupportsUpdateProtocol)
        {
            return;
        }
        try
        {
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.SessionUpdating,
                Updating = true,
                UpdateRole = updateRole,
                UpdateState = updateState,
                UpdateVersion = version,
                Version = version,
                AgentVersion = _agentVersion,
                UpdateProgress = progress,
                RetryAfterMs = retryAfterMs,
                ResumeId = _resumeId,
                Message = string.Equals(updateState, "downloading", StringComparison.OrdinalIgnoreCase)
                    ? "控制端正在下载更新包"
                    : "控制端正在切换版本",
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] 发送 session.updating 失败: {ex.Message}");
        }
    }

    /// <summary>控制端退出切换前发送 bye(byeReason=updating, updateRole=controller)。</summary>
    public async Task SendByeUpdatingAsync(
        string updateRole,
        string? version,
        int retryAfterMs,
        CancellationToken ct = default)
    {
        if (_runCts is null || HostHello is not null && !HostSupportsUpdateProtocol)
        {
            return;
        }
        try
        {
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.Bye,
                Updating = true,
                ByeReason = "updating",
                Reason = "updating",
                UpdateRole = updateRole,
                UpdateVersion = version,
                Version = version,
                RetryAfterMs = retryAfterMs,
                ResumeId = _resumeId,
                Message = "正在更新，稍后自动重连",
            }, ct).ConfigureAwait(false);
            _log?.Invoke($"[controller] 已发送 bye(updating) role={updateRole} retryAfterMs={retryAfterMs}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] 发送 bye(updating) 失败: {ex.Message}");
        }
    }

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
                    TaskCompletionSource<ControlMessage>? sasTcs = null;
                    lock (_pendingGate)
                    {
                        if (_pendingSas.Remove(msg.RequestId, out sasTcs))
                        {
                        }
                    }
                    sasTcs?.TrySetResult(msg);
                    continue;
                }
                if (msg.RequestId is not null
                    && (msg.Type == ControlMessageTypes.AudioResult
                        || msg.Type == ControlMessageTypes.HostMuteResult
                        || msg.Type == ControlMessageTypes.HostLockResult
                        || msg.Type == ControlMessageTypes.PrivacyScreenResult))
                {
                    TaskCompletionSource<ControlMessage>? reqTcs = null;
                    lock (_pendingGate)
                    {
                        if (_pendingRequests.Remove(msg.RequestId, out reqTcs))
                        {
                        }
                    }
                    reqTcs?.TrySetResult(msg);
                    continue;
                }
                if (msg.Type == ControlMessageTypes.HostLockState)
                {
                    HostInputLockActive = false;
                    StopLockHeartbeat();
                    _log?.Invoke($"[controller] 被控端键鼠锁状态变化 reason={msg.Reason ?? "无"} code={msg.Code ?? "无"}");
                    InvokeSafe(HostLockStateReceived, msg);
                    continue;
                }
                if (msg.Type == ControlMessageTypes.VideoRenegotiateResult && msg.RequestId is not null)
                {
                    TaskCompletionSource<ControlMessage>? renTcs = null;
                    lock (_pendingGate)
                    {
                        _pendingRenegotiate.Remove(msg.RequestId, out renTcs);
                    }
                    renTcs?.TrySetResult(msg);
                    InvokeSafe(VideoRenegotiateResultReceived, msg);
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
                    InvokeSafe(HostHelloReceived, msg);
                    continue;
                }
                switch (msg.Type)
                {
                    case ControlMessageTypes.SessionPaused:
                        TaskCompletionSource<ControlMessage>? pendingAck;
                        lock (_pendingGate)
                        {
                            if (!string.IsNullOrEmpty(msg.ResumeId))
                            {
                                _pauseAcks.TryGetValue(msg.ResumeId, out pendingAck);
                                if (pendingAck is not null)
                                {
                                    _pauseAcks.Remove(msg.ResumeId);
                                }
                            }
                            else
                            {
                                pendingAck = null;
                            }
                        }
                        if (msg.Accepted != false && pendingAck is not null)
                        {
                            IsPaused = true;
                        }
                        if (msg.Reason is not null)
                        {
                            _log?.Invoke($"[controller] 收到 session.paused reason={msg.Reason} resumeId={msg.ResumeId ?? "无"} accepted={msg.Accepted != false}");
                        }
                        pendingAck?.TrySetResult(msg);
                        continue;
                    case ControlMessageTypes.SessionPause:
                        IsPaused = true;
                        _log?.Invoke($"[controller] 被控端请求暂停会话 reason={msg.Reason ?? "无"}（回应 session.paused）");
                        try
                        {
                            await _control.SendAsync(new ControlMessage
                            {
                                Type = ControlMessageTypes.SessionPaused,
                                RequestId = msg.RequestId,
                                Reason = msg.Reason,
                                ResumeId = msg.ResumeId,
                                Paused = true,
                                Accepted = true,
                            }, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (ConnectionClosedException)
                        {
                        }
                        InvokeSafe(SessionPauseReceived, msg);
                        continue;
                    case ControlMessageTypes.SessionResume:
                        IsPaused = false;
                        // 被控端已恢复：复位更新中状态，避免后续断线被误判为更新中
                        HostUpdating = false;
                        ByeReason = null;
                        _log?.Invoke($"[controller] 被控端恢复会话 reason={msg.Reason ?? "无"}");
                        InvokeSafe(SessionResumed, msg);
                        continue;
                    case ControlMessageTypes.SessionUpdating:
                        HostUpdating = true;
                        if (msg.RetryAfterMs is int updatingRetry)
                        {
                            HostRetryAfterMs = updatingRetry;
                        }
                        _log?.Invoke($"[controller] 被控端正在更新 role={msg.UpdateRole ?? "无"} state={msg.UpdateState ?? "无"} version={msg.UpdateVersion ?? msg.Version ?? "未知"} progress={msg.UpdateProgress?.ToString() ?? "无"} retryAfterMs={msg.RetryAfterMs?.ToString() ?? "无"}");
                        InvokeSafe(SessionUpdatingReceived, msg);
                        continue;
                    case ControlMessageTypes.Bye:
                        string? byeReason = msg.ByeReason ?? msg.Reason;
                        ByeReason = byeReason;
                        ByeMessage = msg.Message;
                        if (msg.RetryAfterMs is int byeRetry)
                        {
                            HostRetryAfterMs = byeRetry;
                        }
                        if (string.Equals(byeReason, "updating", StringComparison.OrdinalIgnoreCase)
                            || msg.Updating == true
                            || string.Equals(msg.UpdateRole, "host", StringComparison.OrdinalIgnoreCase) && msg.Updating != false && !string.IsNullOrEmpty(msg.UpdateState))
                        {
                            HostUpdating = true;
                        }
                        _log?.Invoke($"[controller] 收到 bye reason={byeReason ?? "无"} role={msg.UpdateRole ?? "无"} message={msg.Message ?? "无"}");
                        InvokeSafe(ByeReceived, msg);
                        continue;
                    case ControlMessageTypes.Error:
                        if (msg.Updating == true || string.Equals(msg.ErrorCode, "host_updating", StringComparison.OrdinalIgnoreCase))
                        {
                            HostUpdating = true;
                        }
                        _log?.Invoke($"[controller] 收到 error code={msg.ErrorCode ?? msg.Code ?? "无"} message={msg.Message ?? "无"}");
                        InvokeSafe(ErrorReceived, msg);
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
            FailPendingRequests(new ConnectionClosedException("控制信道已关闭"));
            FailPendingRenegotiate(new ConnectionClosedException("控制信道已关闭"));
        }
    }

    private void FailPendingRequests(Exception error)
    {
        List<TaskCompletionSource<ControlMessage>> pending;
        lock (_pendingGate)
        {
            pending = _pendingRequests.Values.ToList();
            _pendingRequests.Clear();
        }
        foreach (var tcs in pending)
        {
            tcs.TrySetException(error);
        }
    }

    private void FailPendingRenegotiate(Exception error)
    {
        List<TaskCompletionSource<ControlMessage>> pending;
        lock (_pendingGate)
        {
            pending = _pendingRenegotiate.Values.ToList();
            _pendingRenegotiate.Clear();
        }
        foreach (var tcs in pending)
        {
            tcs.TrySetException(error);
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

    private void FailPendingRenegotiate(Exception error)
    {
        List<TaskCompletionSource<ControlMessage>> pending;
        lock (_pendingGate)
        {
            pending = _pendingRenegotiate.Values.ToList();
            _pendingRenegotiate.Clear();
        }
        foreach (var tcs in pending)
        {
            tcs.TrySetException(error);
        }
    }

    private void InvokeSafe(Action<ControlMessage>? handler, ControlMessage msg)
    {
        if (handler is null)
        {
            return;
        }
        try
        {
            handler(msg);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[controller] 事件订阅者异常已忽略: {ex.Message}");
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

    // ===== 截屏：保留最新解码帧快照（NV12 系统内存复制，仅内存处理，不落盘） =====

    private readonly object _snapshotGate = new();
    private TaskCompletionSource<VideoFrameSnapshot>? _snapshotTcs;

    /// <summary>请求下一帧解码完成后的画面快照（渲染成功后复制 NV12；超时/会话结束返回 null）。用于截屏保存 PNG。</summary>
    public async Task<VideoFrameSnapshot?> CaptureLatestFrameAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<VideoFrameSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_snapshotGate)
        {
            if (_snapshotTcs is not null)
            {
                return null; // 已有待取快照请求，避免并发截屏重复排队
            }
            _snapshotTcs = tcs;
        }
        try
        {
            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_snapshotGate)
            {
                if (_snapshotTcs == tcs)
                {
                    _snapshotTcs = null;
                }
            }
        }
    }

    private void TryPublishFrameSnapshot(DecodedVideoFrame frame)
    {
        TaskCompletionSource<VideoFrameSnapshot>? tcs;
        lock (_snapshotGate)
        {
            tcs = _snapshotTcs;
            _snapshotTcs = null;
        }
        if (tcs is null || frame.Nv12.Length == 0)
        {
            return;
        }
        try
        {
            tcs.TrySetResult(new VideoFrameSnapshot(
                frame.Width, frame.Height, frame.Sequence, frame.PtsUs,
                frame.Nv12.ToArray(), frame.YStride, frame.UvStride));
        }
        catch
        {
        }
    }
}

/// <summary>解码完成、渲染成功后复制的 NV12 帧快照（截屏 PNG 用；YStride/UvStride 为行跨度）。</summary>
public sealed record VideoFrameSnapshot(
    int Width,
    int Height,
    uint Sequence,
    long PtsUs,
    byte[] Nv12,
    int YStride,
    int UvStride);
