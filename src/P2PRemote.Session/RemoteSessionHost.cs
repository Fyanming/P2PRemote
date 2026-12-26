using System.Diagnostics;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session;

/// <summary>
/// 被控端会话：等待控制端 start_video 后，循环执行
/// 采集 → 编码（硬编优先/软编回退）→ mux 信道 1 发送，并处理关键帧请求；
/// 可选同时运行信道 2 输入注入会话（需要提供 <see cref="IInputInjector"/>）。
/// </summary>
public sealed class RemoteSessionHost : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly IVideoCapture _capture;
    private readonly IVideoEncoder _encoder;
    private readonly VideoFrameChannel _video;
    private readonly ControlChannel _control;
    private readonly Action<string>? _log;
    private readonly IInputInjector? _inputInjector;
    private readonly InputHostOptions? _inputOptions;
    private InputHostSession? _inputHost;

    public RemoteSessionHost(
        ArqConnection connection,
        IVideoCapture capture,
        IVideoEncoder encoder,
        Action<string>? log = null,
        IInputInjector? inputInjector = null,
        InputHostOptions? inputOptions = null)
    {
        _connection = connection;
        _capture = capture;
        _encoder = encoder;
        _video = new VideoFrameChannel(connection);
        _control = new ControlChannel(connection);
        _log = log;
        _inputInjector = inputInjector;
        _inputOptions = inputOptions;
    }

    /// <summary>信道 2 输入注入会话（仅在构造时提供注入器后可用）。</summary>
    public InputHostSession? InputHost => _inputHost;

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
            await _control.SendAsync(new ControlMessage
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
            }, runCts.Token).ConfigureAwait(false);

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

                IReadOnlyList<EncodedVideoFrame> frames;
                try
                {
                    frames = await _encoder.EncodeAsync(raw, runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                foreach (var frame in frames)
                {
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

            double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            if (encoded == 0 && controlTask.IsFaulted)
            {
                throw new TransportException("控制信道异常结束", controlTask.Exception!);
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
                Encoder = _encoder.Name,
                HardwareEncoder = _encoder.IsHardware,
                FallbackReason = _encoder.FallbackReason,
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
            throw;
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
                        startedTcs.TrySetResult();
                        break;
                    case ControlMessageTypes.RequestKeyFrame:
                        _log?.Invoke("[host] 控制端请求关键帧");
                        _encoder.RequestKeyFrame();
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
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
