using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace P2PRemote.Media.Windows;

/// <summary>
/// D3D11 VideoProcessor GPU 色彩空间/尺寸转换：
/// - 采集/编码：BGRA → NV12（全程 GPU，不经 CPU）
/// - 渲染：NV12 → 交换链 BGRA 后缓冲
/// </summary>
public sealed class VideoProcessorConverter : IDisposable
{
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly ID3D11VideoProcessorEnumerator _enumerator;
    private readonly ID3D11VideoProcessor _processor;
    private int _disposed;

    public VideoProcessorConverter(
        D3D11VideoResources resources,
        int inputWidth,
        int inputHeight,
        Format inputFormat,
        int outputWidth,
        int outputHeight,
        Format outputFormat,
        int frameRate = 60)
    {
        _videoDevice = resources.VideoDevice;
        _videoContext = resources.VideoContext;

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational((uint)Math.Max(1, frameRate), 1),
            InputWidth = (uint)inputWidth,
            InputHeight = (uint)inputHeight,
            OutputFrameRate = new Rational((uint)Math.Max(1, frameRate), 1),
            OutputWidth = (uint)outputWidth,
            OutputHeight = (uint)outputHeight,
            Usage = VideoUsage.PlaybackNormal,
        };

        _enumerator = _videoDevice.CreateVideoProcessorEnumerator(contentDesc);
        _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);

        _videoContext.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        _videoContext.VideoProcessorSetStreamSourceRect(_processor, 0, true, new RawRect(0, 0, inputWidth, inputHeight));
        _videoContext.VideoProcessorSetStreamDestRect(_processor, 0, true, new RawRect(0, 0, outputWidth, outputHeight));
        _videoContext.VideoProcessorSetOutputTargetRect(_processor, true, new RawRect(0, 0, outputWidth, outputHeight));

        // 显式设置色彩空间：RGB 全范围 <-> YCbCr BT.709 有限范围（H.264 常用）。
        var inputColorSpace = new VideoProcessorColorSpace
        {
            Usage = 0,
            RGB_Range = 0,          // RGB full range (0-255)
            YCbCr_Matrix = 1,       // BT.709
            YCbCr_xvYCC = 0,
            Nominal_Range = inputFormat == Format.NV12 ? 1u : 2u, // NV12: studio/limited; RGB: full
        };
        var outputColorSpace = new VideoProcessorColorSpace
        {
            Usage = 0,
            RGB_Range = 0,
            YCbCr_Matrix = 1,
            YCbCr_xvYCC = 0,
            Nominal_Range = outputFormat == Format.NV12 ? 1u : 2u,
        };
        _videoContext.VideoProcessorSetStreamColorSpace(_processor, 0, inputColorSpace);
        _videoContext.VideoProcessorSetOutputColorSpace(_processor, outputColorSpace);
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
    }

    /// <summary>把 input 纹理转换到 output 纹理（尺寸/格式由构造参数决定）。</summary>
    public void Blit(ID3D11Texture2D input, ID3D11Texture2D output)
    {
        var inputDesc = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
        };
        using var inputView = _videoDevice.CreateVideoProcessorInputView(input, _enumerator, inputDesc);

        var outputDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
        };
        using var outputView = _videoDevice.CreateVideoProcessorOutputView(output, _enumerator, outputDesc);

        var stream = new VideoProcessorStream
        {
            Enable = true,
            OutputIndex = 0,
            InputFrameOrField = 0,
            InputSurface = inputView,
        };
        var result = _videoContext.VideoProcessorBlt(_processor, outputView, 0, 1, new[] { stream });
        result.CheckError();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _processor.Dispose();
        _enumerator.Dispose();
    }
}
