using P2PRemote.Transport;

namespace P2PRemote.Session.Audio;

/// <summary>采集状态变化（0x11）回调载荷。</summary>
public sealed record AudioCaptureStateChanged(AudioCaptureState State, string? Reason);

/// <summary>
/// 控制端音频接收会话（mux 信道 6）：解析 0x10/0x11/0x12 帧，PCM 入
/// <see cref="JitterBuffer"/>，状态/音量经事件通知（UI 层订阅）。
/// 非法帧计数丢弃，不中断会话。
/// </summary>
public sealed class AudioClientSession : IAsyncDisposable
{
    private readonly AudioChannel _channel;
    private readonly JitterBuffer _buffer;
    private readonly Action<string>? _log;
    private long _framesReceived;
    private long _bytesReceived;
    private long _malformed;

    public AudioClientSession(
        ArqConnection connection,
        JitterBuffer? buffer = null,
        Action<string>? log = null)
        : this(new AudioChannel(connection), buffer, log)
    {
    }

    public AudioClientSession(AudioChannel channel, JitterBuffer? buffer = null, Action<string>? log = null)
    {
        _channel = channel;
        _buffer = buffer ?? new JitterBuffer();
        _log = log;
    }

    public JitterBuffer Buffer => _buffer;

    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public long MalformedFrames => Interlocked.Read(ref _malformed);

    public event Action<AudioCaptureStateChanged>? CaptureStateChanged;
    public event Action<bool?, int>? VolumeUpdated;

    /// <summary>接收循环：连接关闭/取消时退出（返回值无意义，仅计数状态）。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[]? frame;
            try
            {
                frame = await _channel.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConnectionClosedException)
            {
                break;
            }
            if (frame is null || frame.Length == 0)
            {
                break;
            }
            switch (frame[3])
            {
                case AudioFrameTypes.Pcm when AudioWire.TryDecodePcm(frame, out AudioChunk? chunk) && chunk is not null:
                    Interlocked.Increment(ref _framesReceived);
                    Interlocked.Add(ref _bytesReceived, frame.Length);
                    _buffer.Push(chunk);
                    break;
                case AudioFrameTypes.Pcm:
                    Interlocked.Increment(ref _malformed);
                    break;
                case AudioFrameTypes.CaptureState:
                    if (AudioWire.TryDecodeCaptureState(frame, out AudioCaptureState state, out string? reason))
                    {
                        _log?.Invoke($"[client][audio] 采集状态={state} reason={reason ?? "无"}");
                        CaptureStateChanged?.Invoke(new AudioCaptureStateChanged(state, reason));
                    }
                    else
                    {
                        Interlocked.Increment(ref _malformed);
                    }
                    break;
                case AudioFrameTypes.VolumeMeta:
                    if (AudioWire.TryDecodeVolumeMeta(frame, out bool? muted, out int level))
                    {
                        VolumeUpdated?.Invoke(muted, level);
                    }
                    else
                    {
                        Interlocked.Increment(ref _malformed);
                    }
                    break;
                default:
                    Interlocked.Increment(ref _malformed);
                    break;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _buffer.Clear();
        return ValueTask.CompletedTask;
    }
}
