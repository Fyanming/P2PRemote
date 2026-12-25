using System.Diagnostics;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session;

/// <summary>
/// 控制端会话：发送 start_video → 从 mux 信道 1 接收编码帧 → 解码 → 渲染。
/// 解码失败时向被控端请求关键帧并继续，不中断会话。
/// </summary>
public sealed class RemoteSessionController : IAsyncDisposable
{
    private readonly ArqConnection _connection;
    private readonly IVideoDecoder _decoder;
    private readonly IVideoRenderer _renderer;
    private readonly VideoFrameChannel _video;
    private readonly ControlChannel _control;
    private readonly Action<string>? _log;
    private long _lastKeyFrameRequestMs;

    public RemoteSessionController(
        ArqConnection connection,
        IVideoDecoder decoder,
        IVideoRenderer renderer,
        Action<string>? log = null)
    {
        _connection = connection;
        _decoder = decoder;
        _renderer = renderer;
        _video = new VideoFrameChannel(connection);
        _control = new ControlChannel(connection);
        _log = log;
    }

    /// <summary>最近一次从被控端 hello 收到的能力信息。</summary>
    public ControlMessage? HostHello { get; private set; }

    public async Task<ControllerSessionStats> RunAsync(CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sw = Stopwatch.StartNew();

        await _control.SendAsync(new ControlMessage { Type = ControlMessageTypes.StartVideo }, runCts.Token).ConfigureAwait(false);

        ControlMessage? hello = null;
        using (var helloTcs = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token))
        {
            helloTcs.CancelAfter(TimeSpan.FromSeconds(15));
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
                }
            }
            catch (OperationCanceledException) when (!runCts.IsCancellationRequested)
            {
                throw new TimeoutException("等待被控端 hello 超时");
            }
        }
        HostHello = hello;
        _log?.Invoke($"[controller] 对端编码器={hello.Encoder} 硬件={hello.Hardware} 回退={hello.Reason ?? "无"} 输出={hello.Width}x{hello.Height}@{hello.Fps}");

        int received = 0, decoded = 0, rendered = 0, decodeErrors = 0;
        long receivedBytes = 0;
        double decodeMsTotal = 0, renderMsTotal = 0;
        string? lastError = null;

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

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
