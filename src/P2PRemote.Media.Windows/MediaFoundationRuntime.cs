using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>Media Foundation 进程级初始化（MFStartup 每个进程调用一次）。</summary>
public static class MediaFoundationRuntime
{
    private static int _started;

    public static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }
        try
        {
            Result result = MediaFactory.MFStartup(false);
            if (result.Failure)
            {
                Interlocked.Exchange(ref _started, 0);
                throw new InvalidOperationException($"MFStartup 失败: 0x{result.Code:X8}");
            }
        }
        catch
        {
            Interlocked.Exchange(ref _started, 0);
            throw;
        }
    }

    public static void Shutdown()
    {
        if (Interlocked.Exchange(ref _started, 0) != 0)
        {
            try
            {
                MediaFactory.MFShutdown();
            }
            catch
            {
            }
        }
    }
}

internal static class MftConstants
{
    /// <summary>
    /// 项目踩坑记录：解码器 PROVIDES_SAMPLES 消息常量是 0x1000（不是 0x1）。
    /// 注意该值为历史实现约定的自定义消息号，发送失败不应导致解码器初始化失败。
    /// </summary>
    public const uint DecoderProvidesSamplesMessage = 0x1000;

    /// <summary>MF_LOW_LATENCY：提示 MFT 降低编码延迟（支持的编码器生效，不支持则忽略）。</summary>
    public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    public static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    public const uint MediaTypeVideoInterlaceProgressive = 2;
    public const uint PictureTypeIdr = 0;
}
