using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>
/// 共享 D3D11 设备与 VideoProcessor 资源（采集/编码侧和渲染/解码侧各持有一份）。
/// 提供 NV12 纹理创建、GPU→CPU 回读与 CPU→GPU 上传。
/// </summary>
public sealed class D3D11VideoResources : IDisposable
{
    private int _disposed;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public ID3D11VideoDevice VideoDevice { get; }
    public ID3D11VideoContext VideoContext { get; }
    public IMFDXGIDeviceManager? DeviceManager { get; }

    public D3D11VideoResources()
        : this(null)
    {
    }

    /// <summary>在指定 DXGI 适配器上创建设备（Desktop Duplication 需要与输出位于同一适配器）；adapter 为 null 时使用默认硬件适配器。</summary>
    public D3D11VideoResources(IDXGIAdapter? adapter)
    {
        MediaFoundationRuntime.EnsureStarted();
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        ID3D11Device device;
        if (adapter is null)
        {
            try
            {
                device = D3D11.D3D11CreateDevice(DriverType.Hardware, flags, new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });
            }
            catch
            {
                device = D3D11.D3D11CreateDevice(DriverType.Hardware, flags, new[] { FeatureLevel.Level_11_0 });
            }
        }
        else
        {
            device = CreateDeviceOnAdapter(adapter, flags, FeatureLevel.Level_11_1, FeatureLevel.Level_11_0);
        }
        Device = device;
        Context = device.ImmediateContext;
        VideoDevice = device.QueryInterface<ID3D11VideoDevice>();
        VideoContext = Context.QueryInterface<ID3D11VideoContext>();

        try
        {
            var manager = MediaFactory.MFCreateDXGIDeviceManager();
            manager.ResetDevice(Device);
            DeviceManager = manager;
        }
        catch
        {
            // 无法创建设备管理器时，硬件 MFT 初始化会失败并回退软件编解码。
            DeviceManager = null;
        }
    }

    private static ID3D11Device CreateDeviceOnAdapter(IDXGIAdapter adapter, DeviceCreationFlags flags, params FeatureLevel[] levels)
    {
        Exception? lastError = null;
        for (int i = 0; i < levels.Length; i++)
        {
            FeatureLevel[] tryLevels = i == 0 ? levels : new[] { levels[i] };
            ID3D11Device? device = null;
            ID3D11DeviceContext? context = null;
            try
            {
                var result = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, flags, tryLevels, out ID3D11Device createdDevice, out FeatureLevel _, out ID3D11DeviceContext createdContext);
                result.CheckError();
                device = createdDevice;
                context = createdContext;
                if (device is not null)
                {
                    context?.Dispose();
                    return device;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
                device?.Dispose();
                context?.Dispose();
            }
        }
        throw new InvalidOperationException("无法在目标 DXGI 适配器上创建 D3D11 设备", lastError);
    }

    public ID3D11Texture2D CreateTexture(
        int width,
        int height,
        Format format,
        BindFlags bindFlags,
        ResourceUsage usage = ResourceUsage.Default,
        CpuAccessFlags cpuAccess = CpuAccessFlags.None)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = usage,
            BindFlags = bindFlags,
            CPUAccessFlags = cpuAccess,
            MiscFlags = ResourceOptionFlags.None,
        };
        return Device.CreateTexture2D(desc);
    }

    /// <summary>VideoProcessor 输入/输出与 MF DXGI 缓冲都可用的 NV12 纹理。</summary>
    public ID3D11Texture2D CreateNv12Texture(int width, int height) =>
        CreateTexture(width, height, Format.NV12, BindFlags.RenderTarget | BindFlags.ShaderResource);

    public ID3D11Texture2D CreateBgraTexture(int width, int height) =>
        CreateTexture(width, height, Format.B8G8R8A8_UNorm, BindFlags.RenderTarget | BindFlags.ShaderResource);

    public ID3D11Texture2D CreateStagingTexture(int width, int height, Format format, CpuAccessFlags cpuAccess) =>
        CreateTexture(width, height, format, BindFlags.None, ResourceUsage.Staging, cpuAccess);

    /// <summary>GPU NV12 纹理 → 紧凑 NV12 字节数组（Y 平面 height 行，UV 平面 height/2 行，行宽=width）。</summary>
    public byte[] ReadNv12(ID3D11Texture2D source, int width, int height)
    {
        using var staging = CreateStagingTexture(width, height, Format.NV12, CpuAccessFlags.Read);
        return ReadNv12(source, staging, width, height);
    }

    /// <summary>使用调用方复用的 staging 纹理回读，避免每帧创建纹理。</summary>
    public byte[] ReadNv12(ID3D11Texture2D source, ID3D11Texture2D staging, int width, int height)
    {
        Context.CopyResource(staging, source);
        var mapped = Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            return ReadMappedNv12(mapped, width, height);
        }
        finally
        {
            Context.Unmap(staging, 0);
        }
    }

    /// <summary>从纹理数组/子资源中复制指定 subresource 后回读（硬件解码器输出常为纹理数组）。</summary>
    public byte[] ReadNv12Subresource(ID3D11Texture2D source, uint sourceSubresource, ID3D11Texture2D staging, int width, int height)
    {
        Context.CopySubresourceRegion(staging, 0, 0, 0, 0, source, sourceSubresource);
        var mapped = Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            return ReadMappedNv12(mapped, width, height);
        }
        finally
        {
            Context.Unmap(staging, 0);
        }
    }

    private static byte[] ReadMappedNv12(MappedSubresource mapped, int width, int height)
    {
        int ySize = width * height;
        int uvSize = width * (height / 2);
        var data = new byte[ySize + uvSize];
        int rowPitch = (int)mapped.RowPitch;
        for (int y = 0; y < height; y++)
        {
            Marshal.Copy(mapped.DataPointer + (nint)(y * rowPitch), data, y * width, width);
        }
        nint uvBase = mapped.DataPointer + (nint)(height * rowPitch);
        for (int y = 0; y < height / 2; y++)
        {
            Marshal.Copy(uvBase + (nint)(y * rowPitch), data, ySize + y * width, width);
        }
        return data;
    }

    /// <summary>紧凑 NV12 字节（支持自定义 yStride/uvStride）上传到 NV12 纹理（经 staging + CopyResource）。</summary>
    public void UploadNv12(byte[] data, int yStride, int uvStride, int width, int height, ID3D11Texture2D destination, ID3D11Texture2D staging)
    {
        int required = yStride * height + uvStride * (height / 2);
        if (data.Length < required)
        {
            throw new ArgumentException($"NV12 数据长度不足: {data.Length} < {required}");
        }
        var mapped = Context.Map(staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowPitch = (int)mapped.RowPitch;
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(data, y * yStride, mapped.DataPointer + (nint)(y * rowPitch), width);
            }
            nint uvBase = mapped.DataPointer + (nint)(height * rowPitch);
            int ySize = yStride * height;
            for (int y = 0; y < height / 2; y++)
            {
                Marshal.Copy(data, ySize + y * uvStride, uvBase + (nint)(y * rowPitch), width);
            }
        }
        finally
        {
            Context.Unmap(staging, 0);
        }
        Context.CopyResource(destination, staging);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        DeviceManager?.Dispose();
        VideoContext.Dispose();
        VideoDevice.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
