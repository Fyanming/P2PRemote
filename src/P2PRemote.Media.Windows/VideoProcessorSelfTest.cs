using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace P2PRemote.Media.Windows;

/// <summary>诊断命令：验证 D3D11 VideoProcessor 的 BGRA↔NV12 转换与 NV12 读写路径。</summary>
public static class VideoProcessorSelfTest
{
    public static void Run()
    {
        MediaFoundationRuntime.EnsureStarted();
        using var res = new D3D11VideoResources();
        const int width = 256, height = 256;

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = width,
            InputHeight = height,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = width,
            OutputHeight = height,
            Usage = VideoUsage.PlaybackNormal,
        };
        using (var en = res.VideoDevice.CreateVideoProcessorEnumerator(contentDesc))
        {
            Console.WriteLine($"CheckVideoProcessorFormat: BGRA={en.CheckVideoProcessorFormat(Format.B8G8R8A8_UNorm)} NV12={en.CheckVideoProcessorFormat(Format.NV12)}");
            var caps = en.VideoProcessorCaps;
            Console.WriteLine($"VideoProcessorCaps: DeviceCaps={caps.DeviceCaps} FeatureCaps={caps.FeatureCaps} MaxInputStreams={caps.MaxInputStreams}");
        }

        // 构造带梯度的 BGRA 测试图：R 随 x 变化，G 随 y 变化，B 固定。
        var bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                bgra[i] = 64;            // B
                bgra[i + 1] = (byte)y;   // G
                bgra[i + 2] = (byte)x;   // R
                bgra[i + 3] = 255;       // A
            }
        }

        using var bgraTex = res.CreateBgraTexture(width, height);
        UploadBgra(res, bgraTex, bgra, width, height);
        Console.WriteLine("BGRA 源图回读: " + DescribeBgra(ReadBgra(res, bgraTex, width, height)));

        // 自检 NV12 上传/回读路径
        var knownNv12 = new byte[width * height * 3 / 2];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                knownNv12[y * width + x] = (byte)(x + y);
            }
        }
        Array.Fill(knownNv12, (byte)128, width * height, width * height / 2);
        using var nv12RoundTrip = res.CreateNv12Texture(width, height);
        using (var uploadStaging = res.CreateStagingTexture(width, height, Format.NV12, CpuAccessFlags.Write))
        {
            res.UploadNv12(knownNv12, width, width, width, height, nv12RoundTrip, uploadStaging);
        }
        var rt = res.ReadNv12(nv12RoundTrip, width, height);
        Console.WriteLine("NV12 上传/回读自检: " + DescribeNv12(rt, width, height));

        // 1) BGRA -> NV12
        using var nv12Out = res.CreateNv12Texture(width, height);
        using (var conv = new VideoProcessorConverter(res, width, height, Format.B8G8R8A8_UNorm, width, height, Format.NV12, 60))
        {
            conv.Blit(bgraTex, nv12Out);
        }
        res.Context.Flush();
        Console.WriteLine("BGRA->NV12(输出RT|SR): " + DescribeNv12(res.ReadNv12(nv12Out, width, height), width, height));

        // 2) BGRA -> NV12，输出纹理仅 RenderTarget
        using var nv12OutRt = res.CreateTexture(width, height, Format.NV12, BindFlags.RenderTarget);
        using (var conv = new VideoProcessorConverter(res, width, height, Format.B8G8R8A8_UNorm, width, height, Format.NV12, 60))
        {
            conv.Blit(bgraTex, nv12OutRt);
        }
        res.Context.Flush();
        Console.WriteLine("BGRA->NV12(输出仅RT): " + DescribeNv12(res.ReadNv12(nv12OutRt, width, height), width, height));

        // 3) BGRA -> BGRA
        using var bgraOut = res.CreateBgraTexture(width, height);
        using (var conv = new VideoProcessorConverter(res, width, height, Format.B8G8R8A8_UNorm, width, height, Format.B8G8R8A8_UNorm, 60))
        {
            conv.Blit(bgraTex, bgraOut);
        }
        res.Context.Flush();
        Console.WriteLine("BGRA->BGRA: " + DescribeBgra(ReadBgra(res, bgraOut, width, height)));

        // 4) NV12 -> BGRA（渲染方向）
        using var bgraOut2 = res.CreateBgraTexture(width, height);
        using (var conv = new VideoProcessorConverter(res, width, height, Format.NV12, width, height, Format.B8G8R8A8_UNorm, 60))
        {
            conv.Blit(nv12Out, bgraOut2);
        }
        res.Context.Flush();
        Console.WriteLine("NV12->BGRA: " + DescribeBgra(ReadBgra(res, bgraOut2, width, height)));
    }

    private static void UploadBgra(D3D11VideoResources res, ID3D11Texture2D texture, byte[] data, int width, int height)
    {
        using var staging = res.CreateStagingTexture(width, height, Format.B8G8R8A8_UNorm, CpuAccessFlags.Write);
        var mapped = res.Context.Map(staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowPitch = (int)mapped.RowPitch;
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(data, y * width * 4, mapped.DataPointer + (nint)(y * rowPitch), width * 4);
            }
        }
        finally
        {
            res.Context.Unmap(staging, 0);
        }
        res.Context.CopyResource(texture, staging);
    }

    private static byte[] ReadBgra(D3D11VideoResources res, ID3D11Texture2D texture, int width, int height)
    {
        using var staging = res.CreateStagingTexture(width, height, Format.B8G8R8A8_UNorm, CpuAccessFlags.Read);
        res.Context.CopyResource(staging, texture);
        var mapped = res.Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowPitch = (int)mapped.RowPitch;
            var data = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(mapped.DataPointer + (nint)(y * rowPitch), data, y * width * 4, width * 4);
            }
            return data;
        }
        finally
        {
            res.Context.Unmap(staging, 0);
        }
    }

    private static string DescribeBgra(byte[] bgra)
    {
        int min = 255, max = 0;
        long sum = 0;
        int count = 0;
        for (int i = 0; i < bgra.Length / 4; i += 7)
        {
            int b = bgra[i * 4], g = bgra[i * 4 + 1], r = bgra[i * 4 + 2];
            int luma = (int)(0.114 * b + 0.587 * g + 0.299 * r);
            min = Math.Min(min, luma);
            max = Math.Max(max, luma);
            sum += luma;
            count++;
        }
        return $"Y mean={(double)sum / Math.Max(1, count):F1} min={min} max={max}";
    }

    private static string DescribeNv12(byte[] nv12, int width, int height)
    {
        int ySize = width * height;
        int min = 255, max = 0;
        long sum = 0;
        int count = 0;
        for (int i = 0; i < ySize; i += 7)
        {
            min = Math.Min(min, nv12[i]);
            max = Math.Max(max, nv12[i]);
            sum += nv12[i];
            count++;
        }
        long uvSum = 0;
        int uvCount = 0;
        for (int i = ySize; i < nv12.Length; i += 11)
        {
            uvSum += nv12[i];
            uvCount++;
        }
        return $"Y mean={(double)sum / Math.Max(1, count):F1} min={min} max={max}, UV mean={(double)uvSum / Math.Max(1, uvCount):F1}";
    }
}
