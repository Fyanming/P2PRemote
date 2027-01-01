using Android.Media;
using P2PRemote.Video;

namespace P2PRemote.Mobile.Platforms.Android;

/// <summary>
/// Android MediaCodec H.264 硬解码器（IVideoDecoder 适配）。
/// 帧直接渲染到传入的 Surface（零拷贝直通），返回占位 DecodedVideoFrame 供控制器统计。
/// Annex-B 帧为 in-band SPS/PPS（被控端每个关键帧携带参数集），MediaCodec 可直接接收。
/// </summary>
public sealed class AndroidH264Decoder : IVideoDecoder
{
    private readonly global::Android.Views.Surface _surface;
    private readonly Action<string>? _log;
    private MediaCodec? _codec;
    private bool _started;
    private bool _disposed;

    public string Name => "MediaCodec H.264";
    public bool IsHardware => true;
    public string? FallbackReason => null;

    /// <summary>首帧渲染回调（MAUI 层用于取消等待遮罩）。</summary>
    public event Action<int, int>? FirstFrameRendered;

    public AndroidH264Decoder(global::Android.Views.Surface surface, Action<string>? log = null)
    {
        _surface = surface ?? throw new ArgumentNullException(nameof(surface));
        _log = log;
    }

    public ValueTask<IReadOnlyList<DecodedVideoFrame>> DecodeAsync(EncodedVideoFrame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Codec != VideoCodec.H264)
        {
            throw new InvalidOperationException($"Android 解码器仅支持 H.264，收到 {frame.Codec}");
        }
        EnsureStarted(frame.Width, frame.Height);

        var codec = _codec!;
        var results = new List<DecodedVideoFrame>(1);

        // 提交输入
        int inputIndex = codec.DequeueInputBuffer(10_000); // 10ms
        if (inputIndex >= 0)
        {
            Java.Nio.ByteBuffer inputBuffer = codec.GetInputBuffer(inputIndex)!;
            if (inputBuffer.Capacity() < frame.Payload.Length)
            {
                _log?.Invoke($"[decoder] 输入缓冲不足 capacity={inputBuffer.Capacity()} need={frame.Payload.Length}，重配");
                Reconfigure(frame.Width, frame.Height);
                codec = _codec!;
                inputIndex = codec.DequeueInputBuffer(10_000);
                if (inputIndex >= 0)
                {
                    inputBuffer = codec.GetInputBuffer(inputIndex)!;
                }
            }
            if (inputIndex >= 0)
            {
                inputBuffer.Clear();
                inputBuffer.Put(frame.Payload);
                codec.QueueInputBuffer(inputIndex, 0, frame.Payload.Length, frame.PtsUs, 0);
            }
        }
        else
        {
            _log?.Invoke("[decoder] 输入缓冲等待超时（跳过本帧提交）");
        }

        // 拉取输出并渲染到 Surface
        MediaCodec.BufferInfo info = new();
        bool firstRendered = false;
        while (true)
        {
            int outputIndex = codec.DequeueOutputBuffer(info, firstRendered ? 0 : 10_000);
            if (outputIndex < 0)
            {
                if ((MediaCodecInfoState)outputIndex == MediaCodecInfoState.OutputFormatChanged)
                {
                    // 宽高以编码帧元数据为准，这里仅记录事件
                    _log?.Invoke("[decoder] 输出格式变化");
                    continue;
                }
                break;
            }

            if ((info.Flags & MediaCodecBufferFlags.CodecConfig) != 0)
            {
                // CSD 由 codec 内部处理
                TryRelease(codec, outputIndex, render: false);
                continue;
            }
            if (info.Size > 0)
            {
                codec.ReleaseOutputBuffer(outputIndex, true); // 渲染到 Surface
                if (!firstRendered)
                {
                    firstRendered = true;
                    int w = frame.Width;
                    int h = frame.Height;
                    FirstFrameRendered?.Invoke(w, h);
                }
                results.Add(new DecodedVideoFrame
                {
                    Width = frame.Width,
                    Height = frame.Height,
                    Sequence = frame.Sequence,
                    PtsUs = frame.PtsUs,
                    IsKeyFrame = frame.IsKeyFrame,
                    NativeSurface = _surface,
                    // Surface 直通渲染：像素不进入托管内存
                });
            }
            else
            {
                TryRelease(codec, outputIndex, render: false);
            }
            if (results.Count >= 4)
            {
                break; // 控制渲染节奏，积压帧由下次调用继续拉
            }
        }

        return ValueTask.FromResult<IReadOnlyList<DecodedVideoFrame>>(results);
    }

    private static void TryRelease(MediaCodec codec, int index, bool render)
    {
        try
        {
            codec.ReleaseOutputBuffer(index, render);
        }
        catch
        {
        }
    }

    private void EnsureStarted(int width, int height)
    {
        if (_started)
        {
            return;
        }
        Reconfigure(width > 0 ? width : 1920, height > 0 ? height : 1080);
    }

    private void Reconfigure(int width, int height)
    {
        DisposeCodec();
        var codec = MediaCodec.CreateDecoderByType("video/avc");
        var format = MediaFormat.CreateVideoFormat("video/avc", width, height);
        codec.Configure(format, _surface, null, MediaCodecConfigFlags.None);
        codec.Start();
        _codec = codec;
        _started = true;
        _log?.Invoke($"[decoder] MediaCodec 已启动 {width}x{height} surface 渲染");
    }

    private void DisposeCodec()
    {
        if (_codec is not null)
        {
            try { _codec.Stop(); } catch { }
            try { _codec.Release(); } catch { }
            _codec = null;
        }
        _started = false;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;
        DisposeCodec();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Surface 直通渲染器：MediaCodec 已直接渲染，Render 仅做首帧通知。</summary>
public sealed class SurfacePassthroughRenderer : IVideoRenderer
{
    public string Name => "SurfaceView 直通";
    private readonly Action<int, int>? _onFrame;

    public SurfacePassthroughRenderer(Action<int, int>? onFrame = null)
    {
        _onFrame = onFrame;
    }

    public void Render(DecodedVideoFrame frame)
    {
        _onFrame?.Invoke(frame.Width, frame.Height);
    }

    public void Dispose()
    {
    }
}
