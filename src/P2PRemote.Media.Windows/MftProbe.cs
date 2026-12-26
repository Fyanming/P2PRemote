using System.Diagnostics;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>Windows 上用于验证硬件能力的探测命令（列出编码器/解码器 MFT、DXGI 适配器与输出）。</summary>
public static class MftProbe
{
    public static void Run(bool dumpTypes = false)
    {
        DpiAwareness.EnsurePerMonitorAware();
        MediaFoundationRuntime.EnsureStarted();
        using var proc = Process.GetCurrentProcess();
        Console.WriteLine($"当前进程: SessionId={proc.SessionId}, User={Environment.UserName}, Interactive={Environment.UserInteractive}");

        Console.WriteLine("== 硬件 H.264 编码器 MFT（NV12→H264, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, VideoFormatGuids.NV12, VideoFormatGuids.H264, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 硬件视频编码器 MFT（全部类型, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, null, null, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        if (dumpTypes)
        {
            DumpTypes(TransformCategoryGuids.VideoEncoder, "硬件编码器", MftEnumerator.EnumFlagHardware, null);
        }
        Console.WriteLine("== 软件 H.264 编码器 MFT（NV12→H264, 默认枚举不含硬件） ==");
        PrintMfts(TransformCategoryGuids.VideoEncoder, VideoFormatGuids.NV12, VideoFormatGuids.H264);
        Console.WriteLine("== 硬件 H.264 解码器 MFT（H264→NV12, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, VideoFormatGuids.H264, VideoFormatGuids.NV12, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 硬件视频解码器 MFT（全部类型, MFT_ENUM_FLAG_HARDWARE） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, null, null, MftEnumerator.EnumFlagHardware | MftEnumerator.EnumFlagSortAndFilter);
        if (dumpTypes)
        {
            DumpTypes(TransformCategoryGuids.VideoDecoder, "硬件解码器", MftEnumerator.EnumFlagHardware, null);
            DumpTypes(TransformCategoryGuids.VideoDecoder, "H264 解码器", MftEnumerator.EnumFlagSortAndFilter, "H264");
        }
        Console.WriteLine("== 全部解码器 MFT（H264→NV12, 排序过滤，不限定硬件标志） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, VideoFormatGuids.H264, VideoFormatGuids.NV12, MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 全部解码器 MFT（全部类型, 排序过滤） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, null, null, MftEnumerator.EnumFlagSortAndFilter);
        Console.WriteLine("== 软件 H.264 解码器 MFT（H264→NV12, 默认枚举不含硬件） ==");
        PrintMfts(TransformCategoryGuids.VideoDecoder, VideoFormatGuids.H264, VideoFormatGuids.NV12);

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
            DumpVideoDecoderProfiles(resources);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"D3D11 设备创建失败: {ex.Message}");
        }
    }

    private static void DumpVideoDecoderProfiles(D3D11VideoResources resources)
    {
        Console.WriteLine("== D3D11 硬件视频解码 Profile（ID3D11VideoDevice） ==");
        try
        {
            uint count = resources.VideoDevice.VideoDecoderProfileCount;
            Console.WriteLine($"  profile 数量: {count}");
            for (uint i = 0; i < count; i++)
            {
                resources.VideoDevice.GetVideoDecoderProfile(i, out Guid profile);
                RawBool nv12;
                try
                {
                    resources.VideoDevice.CheckVideoDecoderFormat(profile, Format.NV12, out nv12);
                }
                catch
                {
                    nv12 = false;
                }
                Console.WriteLine($"  [{i}] {DescribeDecoderProfile(profile)} NV12={(nv12 ? "支持" : "不支持")}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  D3D11 解码 profile 枚举失败: {ex.Message}");
        }
    }

    private static string DescribeDecoderProfile(Guid profile)
    {
        // D3D11_DECODER_PROFILE_* GUID 家族前缀为 1B81BE68/69/6A-A0C7-11D3-B984-00C04F2E73C5 等
        string hex = profile.ToString("D");
        string name = hex switch
        {
            "1b81be68-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_NOFGT",
            "1b81be69-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_WITHFMO",
            "1b81be6a-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_NoFGT_NoFilmGrain",
            "1b81be64-a0c7-11d3-b984-00c04f2e73c5" => "MPEG2_MoComp",
            "1b81be6b-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_Stereo_NoFGT",
            "1b81be6c-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_Stereo_NoFGT_NoFilmGrain",
            "1b81be6d-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_Multiview_NoFGT",
            "1b81be6e-a0c7-11d3-b984-00c04f2e73c5" => "H264_VLD_Multiview_NoFGT_NoFilmGrain",
            "1b81be70-a0c7-11d3-b984-00c04f2e73c5" => "HEVC_VLD_Main",
            "1b81be71-a0c7-11d3-b984-00c04f2e73c5" => "HEVC_VLD_Main10",
            "1b81be72-a0c7-11d3-b984-00c04f2e73c5" => "HEVC_VLD_Main444",
            "1b81be73-a0c7-11d3-b984-00c04f2e73c5" => "VP9_VLD_Profile0",
            _ => hex,
        };
        return $"{name} ({hex})";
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

    /// <summary>逐个激活 MFT（附 D3D11 Device Manager）并打印其可用输入/输出媒体类型。</summary>
    private static void DumpTypes(Guid category, string label, uint flags, string? nameFilter)
    {
        D3D11VideoResources? resources = null;
        try
        {
            resources = new D3D11VideoResources();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  （无法创建 D3D11 资源: {ex.Message}）");
        }

        try
        {
            var candidates = MftEnumerator.Enumerate(category, flags | MftEnumerator.EnumFlagSortAndFilter, null, null);
            foreach (var activate in candidates)
            {
                string name;
                try
                {
                    name = MftEnumerator.GetFriendlyName(activate);
                }
                catch
                {
                    name = "MFT";
                }
                if (nameFilter is not null && !name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
                {
                    try { activate.Dispose(); } catch { }
                    continue;
                }
                try
                {
                    PrintActivateAttributes(activate, label, name);
                    var session = MftTransformSession.ActivateTransform(activate, name);
                    try
                    {
                        if (resources?.DeviceManager is not null)
                        {
                            try
                            {
                                session.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)resources.DeviceManager.NativePointer);
                                Console.WriteLine($"  {label} \"{name}\" 设置 D3D Manager 成功");
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"  {label} \"{name}\" 设置 D3D Manager 失败: {ex.Message}");
                            }
                        }
                        Console.WriteLine($"  {label} \"{name}\" async={session.IsAsync} providesSamples={session.ProvidesSamples}");
                        PrintMediaTypes("    输入可用", session.GetAvailableInputTypes());
                        PrintMediaTypes("    输出可用", session.GetAvailableOutputTypes());
                    }
                    finally
                    {
                        session.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  {label} \"{name}\" 激活失败: {ex.Message}");
                    try { activate.Dispose(); } catch { }
                }
            }
        }
        finally
        {
            resources?.Dispose();
        }
    }

    private static void PrintActivateAttributes(IMFActivate activate, string label, string name)
    {
        try
        {
            string? hwUrl = null;
            try { hwUrl = activate.GetString(TransformAttributeKeys.MftEnumHardwareUrlAttribute); } catch { }
            string? vendor = null;
            try { vendor = activate.GetString(TransformAttributeKeys.MftEnumHardwareVendorIdAttribute); } catch { }
            string clsid = "?";
            try
            {
                if (activate.GetBlob(TransformAttributeKeys.MftTransformClsidAttribute) is { Length: 16 } blob)
                {
                    clsid = new Guid(blob).ToString();
                }
            }
            catch { }
            string d3dAware = "?";
            try { d3dAware = activate.GetUInt32(TransformAttributeKeys.D3D11Aware, out uint v).Success ? v.ToString() : "?"; } catch { }
            string d3dLegacy = "?";
            try { d3dLegacy = activate.GetUInt32(TransformAttributeKeys.D3DAware, out uint v2).Success ? v2.ToString() : "?"; } catch { }
            Console.WriteLine($"  {label} \"{name}\" clsid={clsid} hwUrl={hwUrl ?? "-"} vendor={vendor ?? "-"} d3d11Aware={d3dAware} d3dAware={d3dLegacy}");
            try
            {
                byte[]? blob = activate.GetBlob(TransformAttributeKeys.MftInputTypesAttributes);
                if (blob is { Length: > 0 })
                {
                    Console.WriteLine($"    注册输入类型: {DescribeTypeBlob(blob)}");
                }
            }
            catch { }
            try
            {
                byte[]? blob = activate.GetBlob(TransformAttributeKeys.MftOutputTypesAttributes);
                if (blob is { Length: > 0 })
                {
                    Console.WriteLine($"    注册输出类型: {DescribeTypeBlob(blob)}");
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  读取属性失败: {ex.Message}");
        }
    }

    private static string DescribeTypeBlob(byte[] blob)
    {
        var parts = new List<string>();
        for (int offset = 0; offset + 32 <= blob.Length; offset += 32)
        {
            var major = new Guid(new ReadOnlySpan<byte>(blob, offset, 16));
            var subtype = new Guid(new ReadOnlySpan<byte>(blob, offset + 16, 16));
            string majorName = major == MediaTypeGuids.Video ? "Video" : major.ToString();
            parts.Add($"{majorName}/{DescribeSubtype(subtype)}");
        }
        return parts.Count == 0 ? Convert.ToHexString(blob) : string.Join(", ", parts);
    }

    private static void PrintMediaTypes(string title, List<IMFMediaType> types)
    {
        if (types.Count == 0)
        {
            Console.WriteLine($"{title}: （无）");
            return;
        }
        var names = new List<string>();
        foreach (var type in types)
        {
            try
            {
                Guid subtype = type.GetGUID(MediaTypeAttributeKeys.Subtype);
                names.Add(DescribeSubtype(subtype));
            }
            catch
            {
                names.Add("?");
            }
            finally
            {
                type.Dispose();
            }
        }
        Console.WriteLine($"{title}: {string.Join(", ", names)}");
    }

    private static string DescribeSubtype(Guid subtype)
    {
        if (subtype == VideoFormatGuids.H264) return "H264";
        if (subtype == VideoFormatGuids.NV12) return "NV12";
        return subtype.ToString();
    }
}
