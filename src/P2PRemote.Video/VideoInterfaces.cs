namespace P2PRemote.Video;

public interface IVideoCapture : IAsyncDisposable
{
    string Name { get; }
    VideoFormat Format { get; }

    /// <summary>获取下一帧；超时无新桌面帧时返回 null（调用方检查取消令牌后继续）。</summary>
    ValueTask<RawVideoFrame?> CaptureAsync(CancellationToken ct);
}

public interface IVideoEncoder : IAsyncDisposable
{
    string Name { get; }
    VideoCodec Codec { get; }
    bool IsHardware { get; }

    /// <summary>若发生硬件→软件回退，记录原因；未回退为 null。</summary>
    string? FallbackReason { get; }

    ValueTask<IReadOnlyList<EncodedVideoFrame>> EncodeAsync(RawVideoFrame frame, CancellationToken ct);
    void RequestKeyFrame();
}

public interface IVideoDecoder : IAsyncDisposable
{
    string Name { get; }
    bool IsHardware { get; }
    string? FallbackReason { get; }

    ValueTask<IReadOnlyList<DecodedVideoFrame>> DecodeAsync(EncodedVideoFrame frame, CancellationToken ct);
}

public interface IVideoRenderer : IDisposable
{
    string Name { get; }
    void Render(DecodedVideoFrame frame);
}

/// <summary>无窗口/无 GPU 的验证渲染器：只计数并记录最近一帧。</summary>
public sealed class NullVideoRenderer : IVideoRenderer
{
    private long _frames;
    public string Name => "Null";
    public long FramesRendered => Interlocked.Read(ref _frames);
    public int LastWidth { get; private set; }
    public int LastHeight { get; private set; }
    public uint LastSequence { get; private set; }

    public void Render(DecodedVideoFrame frame)
    {
        Interlocked.Increment(ref _frames);
        LastWidth = frame.Width;
        LastHeight = frame.Height;
        LastSequence = frame.Sequence;
    }

    public void Dispose()
    {
    }
}
