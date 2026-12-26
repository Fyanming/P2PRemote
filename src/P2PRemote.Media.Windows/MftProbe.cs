using System.Diagnostics;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>Windows 上用于验证硬件能力的探测命令（列出编码器/解码器 MFT、DXGI 适配器与输出）。</summary>
public static class MftProbe
{
    public static void Run()
    {
        MediaFoundationRuntime.EnsureStarted();
        using var proc = Process.GetCurrentProcess();
        Console.WriteLine($"当前进程: SessionId={proc.SessionId}, User={Environment.UserName}, Interactive={Environment.UserInteractive}");

        Console.WriteLine("== 硬件 H.264 编码器 MFT（NV12→H264, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, VideoFormatGuids.NV12, VideoFormatGuids.H264, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 硬件视频编码器 MFT（全部类型, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, null, null, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 软件 H.264 编码器 MFT（NV12→H264, 默认枚举不含硬件） ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, VideoFormatGuids.NV12, VideoFormatGuids.H264);
        Console.WriteLine("== 硬件 H.264 解码器 MFT（H264→NV12, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, VideoFormatGuids.H264, VideoFormatGuids.NV12, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 硬件视频解码器 MFT（全部类型, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, null, null, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 软件 H.264 解码器 MFT（H264→NV12, 默认枚举不含硬件） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, VideoFormatGuids.H264, VideoFormatGuids.NV12);
        Console.WriteLine("== 全部 H.264 解码器 MFT（H264→NV12, flags=0x3F，含 D3D11Aware 属性） ==");
        PrintDecoderCapabilities(MftEnumerator.EnumFlagSyncMft | MftEnumerator.EnumFlagAsyncMft | MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);

        Console.WriteLine("== DXGI 适配器与输出（Desktop Duplication 目标） ==");
        try
        {
            var outputs = DxgiOutputEnumerator.EnumerateAll();
            if (outputs.Count == 0)
            {
                Console.WriteLine("  （未找到任何 DXGI 输出；无交互桌面会话或未连接显示器时会出现此情况）");
            }
            foreach (var output in outputs)
            {
                Console.WriteLine("  " + output);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"DXGI 输出枚举失败: {ex.Message}");
        }

        try
        {
            using var resources = new D3D11VideoResources();
            Console.WriteLine($"默认适配器 D3D11 设备: featureLevel={resources.Device.FeatureLevel}, deviceManager={(resources.DeviceManager is not null ? "可用" : "不可用")}");
            using var dxgiDevice = resources.Device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            var adapterDesc = adapter.Description;
            Console.WriteLine($"默认适配器: {adapterDesc.Description} VRAM={adapterDesc.DedicatedVideoMemory / (1024 * 1024)} MB");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"D3D11 设备创建失败: {ex.Message}");
        }
    }

    private static void PrintDecoderCapabilities(uint flags)
    {
        var all = MftEnumerator.Enumerate(TransformCategoryGuids.VideoDecoder, flags, VideoFormatGuids.H264, VideoFormatGuids.NV12);
        int index = 0;
        foreach (var activate in all)
        {
            try
            {
                string name = MftEnumerator.GetFriendlyName(activate);
                bool hw = MftEnumerator.IsHardware(activate);
                bool async = MftEnumerator.IsAsync(activate);
                string attrs = "";
                try
                {
                    using var transform = activate.ActivateObject<IMFTransform>();
                    var a = transform.Attributes;
                    string aware = a.GetUInt32(TransformAttributeKeys.D3D11Aware, out uint d3d11) .Success ? d3d11.ToString() : "?";
                    string d3d = a.GetUInt32(TransformAttributeKeys.D3DAware, out uint d3d9).Success ? d3d9.ToString() : "?";
                    attrs = $", D3D11Aware={aware}, D3DAware={d3d}";
                }
                catch (Exception ex)
                {
                    attrs = $", 属性读取失败: {ex.Message}";
                }
                Console.WriteLine($"  [{index++}] {(hw ? "HW" : "SW")} {(async ? "Async" : "Sync ")} {name}{attrs}");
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

    private static void PrintMfts(Guid category, Guid? inputSubtype, Guid? outputSubtype, uint flags = 0)
    {
        var all = MftEnumerator.Enumerate(category, flags, inputSubtype, outputSubtype);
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
