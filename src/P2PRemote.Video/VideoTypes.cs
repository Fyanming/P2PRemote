namespace P2PRemote.Video;

public enum VideoCodec : byte
{
    H264 = 1,
    /// <summary>自测用合成编码：NV12 原始像素 + 头部校验，用于无 GPU/MFT 环境验证整条链路。</summary>
    Synthetic = 2,
}

[Flags]
public enum VideoFrameFlags : byte
{
    None = 0,
    KeyFrame = 1,
    Config = 2,
}

public readonly record struct VideoFormat(int Width, int Height, int FrameRate)
{
    public override string ToString() => $"{Width}x{Height}@{FrameRate}";
}

/// <summary>
/// 采集得到的原始帧。Windows DXGI 抓屏时 <see cref="NativeSurface"/> 为 ID3D11Texture2D（BGRA），
/// 生命周期仅到下一次 CaptureAsync / 编码器返回；合成源使用 <see cref="Nv12"/>。
/// </summary>
public sealed class RawVideoFrame
{
    public int Width { get; init; }
    public int Height { get; init; }
    public uint Sequence { get; init; }
    public long PtsUs { get; init; }
    public object? NativeSurface { get; init; }
    public ReadOnlyMemory<byte> Nv12 { get; init; }
    public ReadOnlyMemory<byte> Bgra { get; init; }
}

public sealed class EncodedVideoFrame
{
    public VideoCodec Codec { get; init; }
    public VideoFrameFlags Flags { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public uint Sequence { get; init; }
    public long PtsUs { get; init; }
    public byte[] Payload { get; init; } = Array.Empty<byte>();

    public bool IsKeyFrame => (Flags & VideoFrameFlags.KeyFrame) != 0;
    public int WireSize => VideoFrameProtocol.HeaderSize + Payload.Length;
}

/// <summary>
/// 解码后的 NV12 帧（系统内存，带行跨度）。Windows 渲染器会上传到 GPU 后经 VideoProcessor 转 BGRA 呈现。
/// </summary>
public sealed class DecodedVideoFrame : IDisposable
{
    private int _disposed;

    public int Width { get; init; }
    public int Height { get; init; }
    public uint Sequence { get; init; }
    public long PtsUs { get; init; }
    public bool IsKeyFrame { get; init; }
    public byte[] Nv12 { get; init; } = Array.Empty<byte>();
    public int YStride { get; init; }
    public int UvStride { get; init; }
    public object? NativeSurface { get; init; }
    public Action? Release { get; init; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Release?.Invoke();
        }
    }
}

public sealed class VideoPipelineOptions
{
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    /// <summary>输入源尺寸（0 表示与 Width/Height 相同）；不同时由 VideoProcessor 缩放到目标 Width/Height（中继 2.5K 降级用）。</summary>
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public int FrameRate { get; init; } = 60;
    public int BitRate { get; init; } = 20_000_000;
    public int KeyFrameInterval { get; init; } = 120;
    /// <summary>H.264 编码优先尝试硬件 MFT；失败/不可用自动回退软件 MFT。</summary>
    public bool PreferHardwareEncode { get; init; } = true;
    /// <summary>解码优先尝试硬件 MFT（需 D3D11 设备管理器）；失败自动回退软件 MFT。</summary>
    public bool PreferHardwareDecode { get; init; } = true;
}
