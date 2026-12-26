using P2PRemote.Video;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace P2PRemote.Media.Windows;

/// <summary>
/// D3D11 渲染器：解码后的 NV12 帧上传到 GPU → D3D11 VideoProcessor 转 BGRA → 交换链 Present(HWND)。
/// 解码输出约定为系统内存 NV12（硬件解码表面已在解码器内回读），统一在这里上传，逻辑简单可靠。
/// </summary>
public sealed class D3D11VideoRenderer : IVideoRenderer
{
    private readonly D3D11VideoResources _resources;
    private readonly IDXGISwapChain1 _swapChain;
    private VideoProcessorConverter _converter;
    private ID3D11Texture2D _nv12Texture;
    private ID3D11Texture2D _uploadStaging;
    private int _width;
    private int _height;
    private int _disposed;

    public D3D11VideoRenderer(IntPtr hwnd, int width, int height)
    {
        _width = Math.Max(2, width);
        _height = Math.Max(2, height);
        _resources = new D3D11VideoResources();

        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        var desc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.Discard,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.None,
        };
        _swapChain = factory.CreateSwapChainForHwnd(_resources.Device, hwnd, desc, null, null);

        _converter = new VideoProcessorConverter(_resources, _width, _height, Format.NV12, _width, _height, Format.B8G8R8A8_UNorm, 60);
        _nv12Texture = _resources.CreateNv12Texture(_width, _height);
        _uploadStaging = _resources.CreateStagingTexture(_width, _height, Format.NV12, CpuAccessFlags.Write);
    }

    public string Name => "D3D11 SwapChain Renderer (NV12 → BGRA)";

    public void Render(DecodedVideoFrame frame)
    {
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(D3D11VideoRenderer));
        }
        EnsureSize(frame.Width, frame.Height);

        _resources.UploadNv12(frame.Nv12, frame.YStride, frame.UvStride, _width, _height, _nv12Texture, _uploadStaging);
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _converter.Blit(_nv12Texture, backBuffer);
        var result = _swapChain.Present(1, PresentFlags.None);
        if (result.Failure)
        {
            result.CheckError();
        }
    }

    private void EnsureSize(int width, int height)
    {
        width = Math.Max(2, width);
        height = Math.Max(2, height);
        if (width == _width && height == _height)
        {
            return;
        }
        _swapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
        _converter.Dispose();
        _converter = new VideoProcessorConverter(_resources, width, height, Format.NV12, width, height, Format.B8G8R8A8_UNorm, 60);
        _nv12Texture.Dispose();
        _nv12Texture = _resources.CreateNv12Texture(width, height);
        _uploadStaging.Dispose();
        _uploadStaging = _resources.CreateStagingTexture(width, height, Format.NV12, CpuAccessFlags.Write);
        _width = width;
        _height = height;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _uploadStaging.Dispose();
        _nv12Texture.Dispose();
        _converter.Dispose();
        _swapChain.Dispose();
        _resources.Dispose();
    }
}
