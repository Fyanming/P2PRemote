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

    /// <summary>路径策略编码器工厂（含目标尺寸/帧率/码率与源尺寸适配）；中继自适应与 2.5K 降级使用。</summary>
    public Func<VideoFormat, VideoStreamPolicy, IVideoEncoder>? PolicyEncoderFactory { get; init; }

    /// <summary>Host 配置的直连码率（kbps），用于直连 4K60 默认码率。</summary>
    public int HostConfiguredBitrateKbps { get; init; } = 20_000;

    /// <summary>Host 侧协商路径（lan/direct/relay）；unknown 时回退 control start_video.path 提示。</summary>
    public string Path { get; init; } = "unknown";

    /// <summary>会话结束时自动恢复临时显示模式并重新点亮显示器。</summary>
    public bool RestoreDisplayOnExit { get; init; } = true;

    /// <summary>等待控制端 start_video 的超时（默认 15s；Agent-only 控制器不发 start_video，超时只结束视频任务，由 HostSessionRunner 保持信道 4）。</summary>
    public TimeSpan StartVideoTimeout { get; init; } = TimeSpan.FromSeconds(15);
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
    private bool _temporaryDisplayApplied;
    private bool _monitorOffApplied;
    private bool _scaleApplied;
    private readonly IInputInjector? _inputInjector;
    private readonly InputHostOptions? _inputOptions;
    private InputHostSession? _inputHost;
    private string _effectivePath = "unknown";
    private VideoStreamPolicy? _policy;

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
        _inputInjector = inputInjector;
        _inputOptions = inputOptions;
    }

    /// <summary>信道 2 输入注入会话（仅在构造时提供注入器后可用）。</summary>
    public InputHostSession? InputHost => _inputHost;

    public async Task<HostSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ControlMessage? startVideo = null;
        Task? inputTask = null;
        if (_inputInjector is not null)
        {
            _inputHost = new InputHostSession(_connection, _inputInjector, _inputOptions, _log);
            inputTask = Task.Run(() => _inputHost.RunAsync(runCts.Token), CancellationToken.None);
        }
        Task controlTask = Task.Run(() => ControlLoopAsync(startedTcs, msg => startVideo = msg, runCts), CancellationToken.None);
        var sw = Stopwatch.StartNew();

        try
        {
            using (var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token))
            {
                startTimeout.CancelAfter(_options.StartVideoTimeout);
                try
                {
                    await startedTcs.Task.WaitAsync(startTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!runCts.IsCancellationRequested)
                {
                    throw new TimeoutException("等待控制端 start_video 超时");
                }
            }

            // 路径策略：Relay 强制 2560×1600@60 + 自适应码率；Direct/LAN 保持 4K60；降级必须显式提示。
            VideoFormat captureFormat = _capture.Format;
            string hostPath = VideoStreamPolicy.NormalizePath(_options.Path);
            _effectivePath = hostPath != "unknown" ? hostPath : VideoStreamPolicy.NormalizePath(startVideo?.Path);
            _policy = VideoStreamPolicy.Resolve(
                _effectivePath,
                captureFormat.Width,
                captureFormat.Height,
                captureFormat.FrameRate,
                startVideo?.Width,
                startVideo?.Height,
                startVideo?.Fps,
                _options.HostConfiguredBitrateKbps);
            bool needsPolicyEncoder = _options.PolicyEncoderFactory is not null &&
                (_policy.IsRelay ||
                 _policy.TargetWidth != (captureFormat.Width & ~1) ||
                 _policy.TargetHeight != (captureFormat.Height & ~1) ||
                 _policy.TargetFps != captureFormat.FrameRate);
            if (needsPolicyEncoder)
            {
                bool built = await ReplaceEncoderViaPolicyAsync(captureFormat, _policy).ConfigureAwait(false);
                if (!built)
                {
                    _policy = _policy with
                    {
                        Degraded = true,
                        DegradeReason = (_policy.DegradeReason is null ? string.Empty : _policy.DegradeReason + "；") + "encoder_rebuild_failed",
                        Notice = (_policy.Notice ?? string.Empty) + "；编码器按路径策略重建失败（encoder_rebuild_failed，fail-closed）",
                    };
                    _log?.Invoke("[host] 路径策略编码器初始化失败（fail-closed）");
                }
            }
            _log?.Invoke($"[host] 视频路径策略: {VideoStreamPolicy.FormatSummary(_policy)}" + (_policy.Degraded ? $" · 降级原因: {_policy.DegradeReason}" : string.Empty));
            if (!string.IsNullOrEmpty(_policy.Notice))
            {
                _log?.Invoke($"[host] 视频策略提示: {_policy.Notice}");
            }

            IVideoEncoder helloEncoder;
            lock (_encoderLock)
            {
                helloEncoder = _encoder;
            }
            var hello = new ControlMessage
            {
                Type = ControlMessageTypes.Hello,
                ProtocolVersion = ControlChannel.ProtocolVersion,
                Role = "host",
                Width = _policy.TargetWidth,
                Height = _policy.TargetHeight,
                Fps = _policy.TargetFps,
                Codec = helloEncoder.Codec.ToString(),
                Hardware = helloEncoder.IsHardware,
                Encoder = helloEncoder.Name,
                Reason = helloEncoder.FallbackReason,
                Path = _policy.Path,
                BitrateKbps = _policy.CurrentBitrateKbps,
                Degraded = _policy.Degraded,
                Message = _policy.Notice,
                MaxWidth = _policy.MaxWidth,
                MaxHeight = _policy.MaxHeight,
                MaxFps = _policy.MaxFps,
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
            await TrySendVideoPolicyAsync(_policy, _policy.DegradeReason, runCts.Token).ConfigureAwait(false);

            int captured = 0, encoded = 0, keyFrames = 0;
            long encodedBytes = 0;
            int sourceWidth = captureFormat.Width;
            int sourceHeight = captureFormat.Height;
            RelayAdaptiveBitrateController? adaptive = _policy.Adaptive
                ? new RelayAdaptiveBitrateController(_policy.CurrentBitrateKbps, _policy.TargetFps)
                : null;
            var adaptiveSw = Stopwatch.StartNew();
            long adaptiveBytes = 0;
            double adaptiveSendMsSum = 0;
            double adaptiveSendMsMax = 0;
            int adaptiveFrames = 0;
            TransportStatsSnapshot lastTransportStats = _connection.Stats;

            while (!runCts.IsCancellationRequested)
            {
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

                if (raw.Width != sourceWidth || raw.Height != sourceHeight)
                {
                    sourceWidth = raw.Width;
                    sourceHeight = raw.Height;
                    if (_policy is not null)
                    {
                        VideoStreamPolicy updated = _policy.WithSource(sourceWidth, sourceHeight, _capture.Format.FrameRate, _options.HostConfiguredBitrateKbps);
                        _log?.Invoke($"[host] 显示分辨率变化为 {raw.Width}x{raw.Height} -> 路径策略目标 {updated.TargetWidth}x{updated.TargetHeight}@{updated.TargetFps}（{updated.Path}）");
                        bool rebuilt = await ReplaceEncoderForResolutionAsync(new VideoFormat(raw.Width, raw.Height, _capture.Format.FrameRate), updated).ConfigureAwait(false);
                        if (rebuilt)
                        {
                            _policy = updated;
                            await TrySendVideoPolicyAsync(updated, "分辨率变化重新适配", runCts.Token).ConfigureAwait(false);
                            if (updated.Adaptive)
                            {
                                adaptive = new RelayAdaptiveBitrateController(updated.CurrentBitrateKbps, updated.TargetFps);
                            }
                        }
                        else
                        {
                            // P1-08：重建失败不静默上报新策略；保留旧策略并显式标记错误
                            VideoStreamPolicy failed = updated with
                            {
                                Degraded = true,
                                DegradeReason = (updated.DegradeReason is null ? string.Empty : updated.DegradeReason + "；") + "encoder_rebuild_failed",
                                Notice = (updated.Notice ?? string.Empty) + "；分辨率变化后编码器重建失败（encoder_rebuild_failed）",
                            };
                            _policy = failed;
                            await TrySendVideoPolicyAsync(failed, "encoder_rebuild_failed", runCts.Token).ConfigureAwait(false);
                        }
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
                    long sendStart = Stopwatch.GetTimestamp();
                    try
                    {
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
                    double sendMs = Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds;
                    adaptiveSendMsSum += sendMs;
                    if (sendMs > adaptiveSendMsMax)
                    {
                        adaptiveSendMsMax = sendMs;
                    }
                    adaptiveFrames++;
                    adaptiveBytes += frame.WireSize;
                    encoded++;
                    if (frame.IsKeyFrame)
                    {
                        keyFrames++;
                    }
                    encodedBytes += frame.WireSize;
                }

                // 中继自适应码率/帧率：每秒按实测发送背压、ARQ 重传率/RTT 判定。
                if (adaptive is not null && _policy is not null && adaptiveSw.ElapsedMilliseconds >= 1000)
                {
                    double interval = Math.Max(0.1, adaptiveSw.Elapsed.TotalSeconds);
                    TransportStatsSnapshot stats = _connection.Stats;
                    long deltaPackets = stats.PacketsSent - lastTransportStats.PacketsSent;
                    long deltaRetrans = stats.Retransmits - lastTransportStats.Retransmits;
                    double loss = deltaPackets > 0 ? Math.Clamp((double)deltaRetrans / Math.Max(1, deltaPackets), 0, 1) : 0;
                    double measuredKbps = adaptiveBytes * 8.0 / interval / 1000.0;
                    double avgSendMs = adaptiveFrames > 0 ? adaptiveSendMsSum / adaptiveFrames : 0;
                    var sample = new AdaptiveSample(
                        DateTimeOffset.UtcNow,
                        interval,
                        measuredKbps,
                        loss,
                        stats.RttMs,
                        avgSendMs,
                        adaptiveSendMsMax,
                        stats.InFlight,
                        stats.Cwnd,
                        adaptiveFrames);
                    AdaptiveDecision decision = adaptive.Evaluate(sample);
                    _log?.Invoke($"[adaptive] {decision.Reason}");
                    if (decision.Changed)
                    {
                        VideoStreamPolicy candidate = _policy.WithAdaptive(decision.BitrateKbps, decision.Fps, decision.Reason, decision.ScalePercent);
                        bool rebuilt = await ReplaceEncoderViaPolicyAsync(new VideoFormat(sourceWidth, sourceHeight, _capture.Format.FrameRate), candidate).ConfigureAwait(false);
                        if (rebuilt)
                        {
                            _policy = candidate;
                            await TrySendVideoPolicyAsync(_policy, decision.Reason, runCts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            // P1-08：编码器重建失败回滚策略，并显式下发 degraded 错误提示（不假报新参数）
                            VideoStreamPolicy rollback = _policy with
                            {
                                Degraded = true,
                                DegradeReason = (_policy.DegradeReason is null ? string.Empty : _policy.DegradeReason + "；") + "encoder_rebuild_failed",
                                Notice = (_policy.Notice ?? string.Empty) + "；编码器重建失败，已回滚上一档策略（encoder_rebuild_failed）",
                            };
                            await TrySendVideoPolicyAsync(rollback, "encoder_rebuild_failed", runCts.Token).ConfigureAwait(false);
                        }
                    }
                    adaptiveSw.Restart();
                    adaptiveBytes = 0;
                    adaptiveSendMsSum = 0;
                    adaptiveSendMsMax = 0;
                    adaptiveFrames = 0;
                    lastTransportStats = stats;
                }

                // 按路径策略目标帧率节流，避免高刷新率桌面超频编码拖垮链路。
                int targetFps = _policy?.TargetFps ?? _capture.Format.FrameRate;
                double frameIntervalTicks = Stopwatch.Frequency / (double)Math.Max(1, targetFps);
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

    private async Task<bool> ReplaceEncoderViaPolicyAsync(VideoFormat source, VideoStreamPolicy policy)
    {
        if (_options.PolicyEncoderFactory is null)
        {
            return true;
        }
        try
        {
            IVideoEncoder replacement = _options.PolicyEncoderFactory(source, policy);
            replacement.RequestKeyFrame();
            IVideoEncoder? previous;
            lock (_encoderLock)
            {
                previous = _encoder;
                _encoder = replacement;
            }
            _log?.Invoke($"[host] 编码器按策略重建: {replacement.Name} 目标={policy.TargetWidth}x{policy.TargetHeight}@{policy.TargetFps} 码率={policy.CurrentBitrateKbps}kbps 源={source.Width}x{source.Height}（硬件={replacement.IsHardware}）");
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
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 按策略重建编码器失败: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> ReplaceEncoderForResolutionAsync(VideoFormat source, VideoStreamPolicy policy)
    {
        if (_options.PolicyEncoderFactory is not null)
        {
            return await ReplaceEncoderViaPolicyAsync(source, policy).ConfigureAwait(false);
        }
        if (_options.EncoderFactory is null)
        {
            return true;
        }
        try
        {
            IVideoEncoder replacement = _options.EncoderFactory(new VideoFormat(source.Width, source.Height, _capture.Format.FrameRate));
            IVideoEncoder? previous;
            lock (_encoderLock)
            {
                previous = _encoder;
                _encoder = replacement;
            }
            _log?.Invoke($"[host] 显示分辨率变化为 {source.Width}x{source.Height}，已重建编码器 {replacement.Name}（硬件={replacement.IsHardware}）");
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
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 分辨率变化后重建编码器失败: {ex.Message}");
            return false;
        }
    }

    private async Task TrySendVideoPolicyAsync(VideoStreamPolicy policy, string? reason, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));
            await _control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.VideoPolicy,
                Path = policy.Path,
                Width = policy.TargetWidth,
                Height = policy.TargetHeight,
                Fps = policy.TargetFps,
                BitrateKbps = policy.CurrentBitrateKbps,
                Degraded = policy.Degraded,
                Message = policy.Notice,
                Reason = reason,
                MaxWidth = policy.MaxWidth,
                MaxHeight = policy.MaxHeight,
                MaxFps = policy.MaxFps,
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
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

    private async Task ControlLoopAsync(TaskCompletionSource startedTcs, Action<ControlMessage> onStartVideo, CancellationTokenSource runCts)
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
                        onStartVideo(msg);
                        startedTcs.TrySetResult();
                        break;
                    case ControlMessageTypes.RequestKeyFrame:
                        _log?.Invoke("[host] 控制端请求关键帧");
                        RequestKeyFrameSafe();
                        break;
                    case ControlMessageTypes.DisplayRequest:
                        await HandleDisplayRequestAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.SetVideoParams:
                        await HandleSetVideoParamsAsync(msg, runCts.Token).ConfigureAwait(false);
                        break;
                    case ControlMessageTypes.Bye:
                        _log?.Invoke("[host] 控制端结束会话");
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

    private async Task HandleSetVideoParamsAsync(ControlMessage msg, CancellationToken ct)
    {
        if (_policy is null)
        {
            return;
        }
        VideoStreamPolicy old = _policy;
        int? reqFps = msg.Fps;
        int targetFps = Math.Max(1, Math.Min(old.MaxFps, reqFps ?? old.TargetFps));
        bool fpsExceeded = reqFps is > 0 && reqFps.Value > old.MaxFps;
        VideoStreamPolicy candidate = old with
        {
            RequestedFps = reqFps ?? old.RequestedFps,
            TargetFps = targetFps,
            Degraded = old.Degraded || fpsExceeded,
            DegradeReason = fpsExceeded ? (old.DegradeReason is null ? string.Empty : old.DegradeReason + "；") + $"请求帧率 {reqFps} 超过上限 {old.MaxFps}，已降级为 {targetFps}" : old.DegradeReason,
            Notice = fpsExceeded
                ? $"路径上限 {old.MaxWidth}×{old.MaxHeight}@{old.MaxFps}：帧率请求 {reqFps} 已显式降级为 {targetFps}fps（非静默）"
                : old.Notice,
        };
        if (candidate.TargetFps == old.TargetFps && !fpsExceeded)
        {
            await TrySendVideoPolicyAsync(old, "fps_unchanged", ct).ConfigureAwait(false);
            return;
        }
        VideoFormat source = new(_capture.Format.Width, _capture.Format.Height, _capture.Format.FrameRate);
        bool rebuilt = await ReplaceEncoderViaPolicyAsync(source, candidate).ConfigureAwait(false);
        if (rebuilt)
        {
            _policy = candidate;
            await TrySendVideoPolicyAsync(_policy, $"fps={targetFps}", ct).ConfigureAwait(false);
        }
        else
        {
            VideoStreamPolicy rollback = old with
            {
                Degraded = true,
                DegradeReason = (old.DegradeReason is null ? string.Empty : old.DegradeReason + "；") + "encoder_rebuild_failed",
                Notice = (old.Notice ?? string.Empty) + "；帧率变更编码器重建失败，已回滚（encoder_rebuild_failed）",
            };
            await TrySendVideoPolicyAsync(rollback, "encoder_rebuild_failed", ct).ConfigureAwait(false);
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
                {
                    int reqW = msg.Width ?? 0;
                    int reqH = msg.Height ?? 0;
                    int reqHz = msg.RefreshHz ?? 60;
                    if (reqW > 0 && reqH > 0)
                    {
                        DisplayModeResolution mode = VideoStreamPolicy.ResolveDisplayMode(_effectivePath, reqW, reqH, msg.RefreshHz, 60);
                        if (mode.Degraded)
                        {
                            result.Degraded = true;
                            result.Message = mode.Notice;
                            _log?.Invoke($"[host][policy] 显示模式请求显式降级: {mode.Notice}");
                        }
                        op = await _options.DisplayControl.SetModeAsync(mode.Width, mode.Height, mode.RefreshHz, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        op = await _options.DisplayControl.SetModeAsync(reqW, reqH, msg.RefreshHz, ct).ConfigureAwait(false);
                    }
                    if (op.Ok)
                    {
                        _temporaryDisplayApplied = true;
                        RequestKeyFrameSafe();
                        _log?.Invoke($"[host] 应用临时分辨率 {op.State.Width}x{op.State.Height}@{op.State.RefreshHz}（不改永久设置）" + (result.Degraded == true ? " [降级]" : string.Empty));
                    }
                    else if (result.Message is not null)
                    {
                        result.ErrorText = (op.Error ?? "应用降级分辨率失败") + " · " + result.Message;
                    }
                    break;
                }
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
