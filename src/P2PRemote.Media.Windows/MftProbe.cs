using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>Windows 上用于验证硬件能力的探测命令（列出编码器/解码器 MFT 与 DXGI 输出）。</summary>
public static class MftProbe
{
    public static void Run()
    {
        MediaFoundationRuntime.EnsureStarted();
        Console.WriteLine("== Media Foundation H.264 编码器 MFT ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, VideoFormatGuids.NV12, VideoFormatGuids.H264);
        Console.WriteLine("== Media Foundation H.264 解码器 MFT ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, VideoFormatGuids.H264, VideoFormatGuids.NV12);

        Console.WriteLine("== DXGI 输出（Desktop Duplication 目标） ==");
        try
        {
            using var resources = new D3D11VideoResources();
            Console.WriteLine($"D3D11 设备创建成功: featureLevel={resources.Device.FeatureLevel}, deviceManager={(resources.DeviceManager is not null ? "可用" : "不可用")}");
            using var dxgiDevice = resources.Device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            var adapterDesc = adapter.Description;
            Console.WriteLine($"Adapter: {adapterDesc.Description} VRAM={adapterDesc.DedicatedVideoMemory / (1024 * 1024)} MB");
            for (uint i = 0; i < 8; i++)
            {
                IDXGIOutput? output = null;
                try
                {
                    var result = adapter.EnumOutputs(i, out output);
                    if (result.Failure || output is null)
                    {
                        break;
                    }
                    var rect = output.Description.DesktopCoordinates;
                    Console.WriteLine($"  Output[{i}]: {output.Description.DeviceName} {rect.Right - rect.Left}x{rect.Bottom - rect.Top} @ ({rect.Left},{rect.Top})");
                    output.Dispose();
                }
                catch
                {
                    output?.Dispose();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"DXGI 探测失败: {ex.Message}");
        }
    }

    private static void PrintMfts(Guid category, Guid inputSubtype, Guid outputSubtype)
    {
        var all = MftEnumerator.Enumerate(category, 0, inputSubtype, outputSubtype);
        int index = 0;
        foreach (var activate in all)
        {
            try
            {
                string name = MftEnumerator.GetFriendlyName(activate);
                bool hw = MftEnumerator.IsHardware(activate);
                bool async = MftEnumerator.IsAsync(activate);
                Console.WriteLine($"  [{index++}] {(hw ? "HW" : "SW")} {(async ? "Async" : "Sync ")} {name}");
            }
            finally
            {
                activate.Dispose();
            }
        }
        if (index == 0)
        {
            Console.WriteLine("  （无）");
        }
    }
}
