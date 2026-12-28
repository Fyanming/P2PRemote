using System.Diagnostics;
using P2PRemote.Session.Display;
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

    /// <summary>与其它会话功能模块共享的暂停闸门（远控中更新暂停用）；为空时内部创建。</summary>
    public SessionPauseState? PauseState { get; init; }

    /// <summary>被控端程序版本（写入 hello 可选字段）。</summary>
    public string? Version { get; init; }

    /// <summary>最低兼容版本（写入 hello 可选字段）。</summary>
    public string? MinVersion { get; init; }
}

/// <summary>
/// 被控端会话：等待控制端 start_video 后，循环执行
/// 采集 → 编码（硬编优先/软编回退）→ mux 信道 1 发送，并处理关键帧请求与显示控制请求（分辨率/缩放/显示器开关/虚拟屏）；
/// 可选同时运行信道 2 输入注入会话（需要提供 <see cref="IInputInjector"/>）。
/// </summary>
public sealed class RemoteSessionHost : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly IVideoCapture _capture;
    private readonly object _encoderLock = new();
    private IVideoEncoder _encoder;
    private readonly VideoFrameChannel _video;
    private readonly ControlChannel _control;
    private readonly Action<string>? _log;
    private readonly RemoteSessionHostOptions _options;
    private readonly SessionPauseState _pauseState;
    private bool? _controllerSupportsUpdateProtocol;
    private TaskCompletionSource<ControlMessage> _hostPauseAck =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _hostUpdateResumeId;
    private bool _temporaryDisplayApplied;
    private bool _monitorOffApplied;
    private bool _scaleApplied;
    private readonly IInputInjector? _inputInjector;
    private readonly InputHostOptions? _inputOptions;
    private InputHostSession? _inputHost;

    public RemoteSessionHost(
        ArqConnection connection,
        IVideoCapture capture,
        IVideoEncoder encoder,
        Action<string>? log = null,
        RemoteSessionHostOptions? options = null,
        IInputInjector? inputInjector = null,
        InputHostOptions? inputOptions = null)
    {
        _connection = connection;
        _capture = capture;
        _encoder = encoder;
        _video = new VideoFrameChannel(connection);
        _control = new ControlChannel(connection);
        _log = log;
        _options = options ?? new RemoteSessionHostOptions();
        _pauseState = _options.PauseState ?? new SessionPauseState();
        _inputInjector = inputInjector;
        _inputOptions = inputOptions;
    }

    /// <summary>信道 2 输入注入会话（仅在构造时提供注入器后可用）。</summary>
    public InputHostSession? InputHost => _inputHost;

    /// <summary>控制端是否在 start_video 中声明 session.update.v1 能力。</summary>
    public bool ControllerSupportsUpdateProtocol => _controllerSupportsUpdateProtocol == true;

    public async Task<HostSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? inputTask = null;
        if (_inputInjector is not null)
        {
            _inputHost = new InputHostSession(_connection, _inputInjector, _inputOptions, _log);
            inputTask = Task.Run(() => _inputHost.RunAsync(runCts.Token), CancellationToken.None);
        }
        Task controlTask = Task.Run(() => ControlLoopAsync(startedTcs, runCts), CancellationToken.None);
        var sw = Stopwatch.StartNew();

        try
        {
            var hello = new ControlMessage
            {
                Type = ControlMessageTypes.Hello,
                ProtocolVersion = ControlChannel.ProtocolVersion,
                Role = "host",
                Width = _capture.Format.Width,
                Height = _capture.Format.Height,
                Fps = _capture.Format.FrameRate,
                Codec = _encoder.Codec.ToString(),
                Hardware = _encoder.IsHardware,
                Encoder = _encoder.Name,
                Reason = _encoder.FallbackReason,
                Version = _options.Version,
                AgentVersion = _options.Version,
                MinVersion = _options.MinVersion,
                Paused = _pauseState.IsPaused,
                Capabilities = new[] { ControlChannel.UpdateCapability },
            };
            if (_options.DisplayControl is not null)
            {
                try
                {
                    using var stateCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                    stateCts.CancelAfter(TimeSpan.FromSeconds(1.5));
                    hello.Display = await _options.DisplayControl.GetStateAsync(stateCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host] 读取初始显示状态失败: {ex.Message}");
                }
            }
            await _control.SendAsync(hello, runCts.Token).ConfigureAwait(false);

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

            int captured = 0, encoded = 0, keyFrames = 0;
            long encodedBytes = 0;
            double frameIntervalTicks = Stopwatch.Frequency / (double)Math.Max(1, _capture.Format.FrameRate);
            int encoderWidth = _capture.Format.Width;
            int encoderHeight = _capture.Format.Height;

            while (!runCts.IsCancellationRequested)
            {
                // 远控中更新暂停：停止采集/编码/发送视频，但信道 0 与 ARQ 保活继续由 controlTask/ArqConnection 维持。
                try
                {
                    await _pauseState.WaitWhilePausedAsync(runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                // 以帧起始时间为基准节流：抓屏阻塞时间计入帧预算，避免“抓屏超时 + 额外 sleep”叠加掉帧。
                long frameStartTicks = Stopwatch.GetTimestamp();
                RawVideoFrame? raw;
                try
                {
                    raw = await _capture.CaptureAsync(runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (raw is null)
                {
                    continue;
                }
                captured++;

                if (_options.EncoderFactory is not null && (raw.Width != encoderWidth || raw.Height != encoderHeight))
                {
                    try
                    {
                        IVideoEncoder replacement = _options.EncoderFactory(new VideoFormat(raw.Width, raw.Height, _capture.Format.FrameRate));
                        IVideoEncoder? previous;
                        lock (_encoderLock)
                        {
                            previous = _encoder;
                            _encoder = replacement;
                        }
                        encoderWidth = raw.Width;
                        encoderHeight = raw.Height;
                        _log?.Invoke($"[host] 显示分辨率变化为 {raw.Width}x{raw.Height}，已重建编码器 {replacement.Name}（硬件={replacement.IsHardware}）");
                        if (previous is not null)
                        {
                            try
                            {
                                await previous.DisposeAsync().ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[host] 分辨率变化后重建编码器失败: {ex.Message}");
                    }
                }

                IReadOnlyList<EncodedVideoFrame> frames;
                IVideoEncoder currentEncoder;
                lock (_encoderLock)
                {
                    currentEncoder = _encoder;
                }
                try
                {
                    frames = await currentEncoder.EncodeAsync(raw, runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                foreach (var frame in frames)
                {
                    try
                    {
                        await _pauseState.WaitWhilePausedAsync(runCts.Token).ConfigureAwait(false);
                        await _video.SendAsync(frame, runCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        goto Done;
                    }
                    catch (ConnectionClosedException)
                    {
                        goto Done;
                    }
                    encoded++;
                    if (frame.IsKeyFrame)
                    {
                        keyFrames++;
                    }
                    encodedBytes += frame.WireSize;
                }

                // 按采集帧率节流，避免高刷新率桌面（如 120Hz）下无限制超频编码拖垮链路。
                // 用短等待 + 末尾自旋逼近目标时刻，避免 Windows 定时器粒度导致 60fps 掉到 ~55fps。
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
                            await Task.Delay(1, runCts.Token).ConfigureAwait(false);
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
        Done:
            runCts.Cancel();
            try
            {
                await controlTask.ConfigureAwait(false);
            }
            catch
            {
            }
            if (inputTask is not null)
            {
                try
                {
                    await inputTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            await RestoreDisplayAsync().ConfigureAwait(false);

            double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            if (encoded == 0 && controlTask.IsFaulted)
            {
                throw new TransportException("控制信道异常结束", controlTask.Exception!);
            }
            IVideoEncoder finalEncoder;
            lock (_encoderLock)
            {
                finalEncoder = _encoder;
            }
            return new HostSessionStats
            {
                FramesCaptured = captured,
                FramesEncoded = encoded,
                KeyFrames = keyFrames,
                EncodedBytes = encodedBytes,
                ElapsedSeconds = elapsed,
                Fps = encoded / elapsed,
                BitrateMbps = encodedBytes * 8.0 / elapsed / 1_000_000.0,
                Encoder = finalEncoder.Name,
                HardwareEncoder = finalEncoder.IsHardware,
                FallbackReason = finalEncoder.FallbackReason,
            };
        }
        catch
        {
            runCts.Cancel();
            try
            {
                await controlTask.ConfigureAwait(false);
            }
            catch
            {
            }
            if (inputTask is not null)
            {
                try
                {
                    await inputTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }
            await RestoreDisplayAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RestoreDisplayAsync()
    {
        if (_options.DisplayControl is null || !_options.RestoreDisplayOnExit)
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
            var restored = await _options.DisplayControl.RestoreAsync(cts.Token).ConfigureAwait(false);
            _temporaryDisplayApplied = false;
            _scaleApplied = false;
            if (_monitorOffApplied)
            {
                await _options.DisplayControl.SetMonitorOffAsync(false, cts.Token).ConfigureAwait(false);
                _monitorOffApplied = false;
            }
            _log?.Invoke(restored.Ok
                ? $"[host] 会话结束已恢复显示设置: {restored.State.Width}x{restored.State.Height}@{restored.State.RefreshHz}"
                : $"[host] 恢复显示设置失败: {restored.Error}");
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
                    case ControlMessageTypes.StartVideo:
                        _controllerSupportsUpdateProtocol = msg.Capabilities?.Contains(ControlChannel.UpdateCapability) == true;
                        startedTcs.TrySetResult();
                        break;
                    case ControlMessageTypes.RequestKeyFrame:
                        _log?.Invoke("[host] 控制端请求关键帧");
                        RequestKeyFrameSafe();
                        break;
                    case ControlMessageTypes.DisplayRequest:
                        await HandleDisplayRequestAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.SessionPause:
                        _pauseState.SetPaused(true);
                        if (_inputHost is not null)
                        {
                            _inputHost.Paused = true;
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
                        if (msg.Accepted != false)
                        {
                            _pauseState.SetPaused(true);
                            if (_inputHost is not null)
                            {
                                _inputHost.Paused = true;
                            }
                        }
                        _hostPauseAck.TrySetResult(msg);
                        _log?.Invoke($"[host] 控制端已确认暂停会话 reason={msg.Reason ?? "无"} resumeId={msg.ResumeId ?? "无"}");
                        break;
                    case ControlMessageTypes.SessionResume:
                        _pauseState.SetPaused(false);
                        if (_inputHost is not null)
                        {
                            _inputHost.Paused = false;
                        }
                        RequestKeyFrameSafe();
                        _log?.Invoke($"[host] 控制端恢复会话 reason={msg.Reason ?? "无"}");
                        break;
                    case ControlMessageTypes.SessionUpdating:
                        _log?.Invoke($"[host] 控制端通知正在更新 version={msg.Version ?? "未知"}");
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
    }

    private void RequestKeyFrameSafe()
    {
        lock (_encoderLock)
        {
            _encoder.RequestKeyFrame();
        }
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
        if (_options.DisplayControl is null)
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
                    op = new DisplayOperationResult(true, null, await _options.DisplayControl.GetStateAsync(ct).ConfigureAwait(false));
                    break;
                case DisplayActions.SetMode:
                    op = await _options.DisplayControl.SetModeAsync(msg.Width ?? 0, msg.Height ?? 0, msg.RefreshHz, ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _temporaryDisplayApplied = true;
                        RequestKeyFrameSafe();
                        _log?.Invoke($"[host] 应用临时分辨率 {op.State.Width}x{op.State.Height}@{op.State.RefreshHz}（不改永久设置）");
                    }
                    break;
                case DisplayActions.SetScale:
                    op = await _options.DisplayControl.SetScaleAsync(msg.ScalePercent ?? 100, ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _scaleApplied = true;
                        _log?.Invoke($"[host] 应用临时缩放 {op.State.ScalePercent}%");
                    }
                    break;
                case DisplayActions.Restore:
                    op = await _options.DisplayControl.RestoreAsync(ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _temporaryDisplayApplied = false;
                        _scaleApplied = false;
                        _log?.Invoke($"[host] 已恢复原始显示模式 {op.State.Width}x{op.State.Height}@{op.State.RefreshHz}");
                    }
                    break;
                case DisplayActions.MonitorOff:
                    bool off = msg.MonitorOff ?? msg.Enabled ?? false;
                    op = await _options.DisplayControl.SetMonitorOffAsync(off, ct).ConfigureAwait(false);
                    if (op.Ok)
                    {
                        _monitorOffApplied = off;
                        _log?.Invoke(off ? "[host] 已关闭被控端显示器（DXGI 抓屏保持）" : "[host] 已重新点亮被控端显示器");
                    }
                    break;
                case DisplayActions.VirtualDisplay:
                    bool enabled = msg.Enabled ?? false;
                    op = await _options.DisplayControl.SetVirtualDisplayAsync(enabled, ct).ConfigureAwait(false);
                    _log?.Invoke($"[host] 虚拟屏请求 enabled={enabled} ok={op.Ok} error={op.Error ?? "无"}");
                    break;
                default:
                    op = new DisplayOperationResult(false, $"未知显示控制动作: {msg.Action}", await _options.DisplayControl.GetStateAsync(ct).ConfigureAwait(false));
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
        _hostPauseAck = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        string resumeId = Guid.NewGuid().ToString("N");
        _hostUpdateResumeId = resumeId;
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
            ControlMessage ack = await _hostPauseAck.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            bool accepted = ack.Accepted != false;
            if (accepted)
            {
                _pauseState.SetPaused(true);
                if (_inputHost is not null)
                {
                    _inputHost.Paused = true;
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
    }

    /// <summary>被控端更新失败/取消：恢复本地视频/输入并通知控制端 session.resume。</summary>
    public async Task SendSessionResumeAsync(string reason, CancellationToken ct = default)
    {
        _pauseState.SetPaused(false);
        if (_inputHost is not null)
        {
            _inputHost.Paused = false;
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

    public ValueTask DisposeAsync()
    {
        try
        {
            RestoreDisplayAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }
        return ValueTask.CompletedTask;
    }
}
