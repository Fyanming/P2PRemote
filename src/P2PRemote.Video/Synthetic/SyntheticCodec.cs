using System.Buffers.Binary;
using System.Diagnostics;
using P2PRemote.Transport;

namespace P2PRemote.Video.Synthetic;
/// <summary>
/// 跨平台合成编解码：源端生成确定性 NV12 图案，"编码"为 [24 字节头 + 原始 NV12 + CRC32C]，
/// 解码端校验 CRC 与图案后还原 NV12 帧。用于在没有 DXGI/Media Foundation 的 Linux 上验证
/// 完整链路（采集→编码→ARQ 信道 1→解码→渲染）与真实大帧分片/重组。
/// </summary>
public static class SyntheticPayload
{
    public const int HeaderSize = 24;
    private const ushort Magic = 0x5953; // "SY"
    private const byte Version = 1;

    public static byte[] GenerateNv12(uint sequence, int width, int height)
    {
        int ySize = width * height;
        int uvSize = width * (height / 2);
        var data = new byte[ySize + uvSize];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                data[row + x] = (byte)(sequence * 7 + x * 3 + y * 5);
            }
        }
        for (int i = 0; i < uvSize; i++)
        {
            data[ySize + i] = (byte)(sequence * 13 + i * 11);
        }
        return data;
    }

    public static byte[] Encode(uint sequence, long ptsUs, int width, int height, ReadOnlySpan<byte> nv12)
    {
        var payload = new byte[HeaderSize + nv12.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, Magic);
        payload[2] = Version;
        payload[3] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), ptsUs);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), (uint)(width | (height << 16)));
        uint crc = Crc32C.Compute(nv12);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20), crc);
        nv12.CopyTo(payload.AsSpan(HeaderSize));
        return payload;
    }

    public static DecodedVideoFrame Decode(ReadOnlySpan<byte> payload, int expectedWidth, int expectedHeight, uint sequence, long ptsUs, bool keyFrame)
    {
        if (payload.Length < HeaderSize)
        {
            throw new InvalidDataException("合成帧负载过短");
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload) != Magic || payload[2] != Version)
        {
            throw new InvalidDataException("合成帧魔数/版本不匹配");
        }
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
        long encodedPts = BinaryPrimitives.ReadInt64LittleEndian(payload[8..]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(payload[16..]);
        int width = (int)(size & 0xFFFF);
        int height = (int)(size >> 16);
        if (seq != sequence || width != expectedWidth || height != expectedHeight || encodedPts != ptsUs)
        {
            throw new InvalidDataException($"合成帧头部不一致: seq={seq}/{sequence}, {width}x{height}/{expectedWidth}x{expectedHeight}");
        }
        int expectedLength = width * height * 3 / 2;
        var nv12 = payload[HeaderSize..];
        if (nv12.Length != expectedLength)
        {
            throw new InvalidDataException($"合成帧长度错误: {nv12.Length} != {expectedLength}");
        }
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(payload[20..]);
        uint actual = Crc32C.Compute(nv12);
        if (crc != actual)
        {
            throw new InvalidDataException($"合成帧 CRC 校验失败: {actual:x8} != {crc:x8}");
        }
        // 与源端生成结果逐字节比对，确保链路搬运的是正确像素。
        byte[] pattern = GenerateNv12(seq, width, height);
        if (!pattern.AsSpan().SequenceEqual(nv12))
        {
            throw new InvalidDataException($"合成帧像素与序列 {seq} 的确定性图案不一致");
        }
        return new DecodedVideoFrame
        {
            Width = width,
            Height = height,
            Sequence = seq,
            PtsUs = encodedPts,
            IsKeyFrame = keyFrame,
            Nv12 = nv12.ToArray(),
            YStride = width,
            UvStride = width,
        };
    }
}

public sealed class SyntheticVideoSource : IVideoCapture
{
    private readonly VideoPipelineOptions _options;
    private readonly long _startUs;
    private readonly long _frameIntervalUs;
    private uint _sequence;
    private long _nextDueUs;

    public SyntheticVideoSource(VideoPipelineOptions options)
    {
        _options = options;
        _startUs = NowUs();
        _frameIntervalUs = 1_000_000L / Math.Max(1, options.FrameRate);
        _nextDueUs = _startUs;
    }

    public string Name => "SyntheticPatternSource";
    public VideoFormat Format => new(_options.Width, _options.Height, _options.FrameRate);

    public async ValueTask<RawVideoFrame?> CaptureAsync(CancellationToken ct)
    {
        long now = NowUs();
        if (_nextDueUs > now)
        {
            await Task.Delay(TimeSpan.FromMicroseconds(_nextDueUs - now), ct).ConfigureAwait(false);
        }
        now = NowUs();
        // 如果落后超过两帧，直接追到当前时间间隔（避免突发堆积）。
        if (now - _nextDueUs > _frameIntervalUs * 2)
        {
            _nextDueUs = now;
        }
        _nextDueUs += _frameIntervalUs;

        uint seq = _sequence++;
        byte[] nv12 = SyntheticPayload.GenerateNv12(seq, _options.Width, _options.Height);
        return new RawVideoFrame
        {
            Width = _options.Width,
            Height = _options.Height,
            Sequence = seq,
            PtsUs = now - _startUs,
            Nv12 = nv12,
        };
    }

    private static long NowUs() => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class SyntheticVideoEncoder : IVideoEncoder, IVideoEncoderHotReconfig
{
    private readonly VideoPipelineOptions _options;
    private bool _forceKeyFrame;
    private int _currentBitRate;

    public SyntheticVideoEncoder(VideoPipelineOptions options)
    {
        _options = options;
        _currentBitRate = Math.Clamp(options.BitRate, 100_000, 500_000_000);
    }

    public string Name => "SyntheticCrcEncoder";
    public VideoCodec Codec => VideoCodec.Synthetic;
    public bool IsHardware => false;
    public string? FallbackReason => null;

    /// <summary>合成编码器当前平均码率（热重配后由 Host 断言回读）。</summary>
    public int CurrentBitRate => _currentBitRate;

    /// <summary>热重配码率：合成编码器直接更新目标值并回读。</summary>
    public bool TrySetBitRate(int bitsPerSecond, out int appliedBitsPerSecond)
    {
        if (bitsPerSecond <= 0)
        {
            appliedBitsPerSecond = 0;
            return false;
        }
        appliedBitsPerSecond = Math.Clamp(bitsPerSecond, 100_000, 500_000_000);
        _currentBitRate = appliedBitsPerSecond;
        return true;
    }

    public void RequestKeyFrame() => _forceKeyFrame = true;

    public ValueTask<IReadOnlyList<EncodedVideoFrame>> EncodeAsync(RawVideoFrame frame, CancellationToken ct)
    {
        bool key = _forceKeyFrame || _options.KeyFrameInterval <= 0 || frame.Sequence % (uint)_options.KeyFrameInterval == 0;
        _forceKeyFrame = false;
        byte[] payload = SyntheticPayload.Encode(frame.Sequence, frame.PtsUs, frame.Width, frame.Height, frame.Nv12.Span);
        IReadOnlyList<EncodedVideoFrame> result = new[]
        {
            new EncodedVideoFrame
            {
                Codec = VideoCodec.Synthetic,
                Flags = key ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None,
                Width = frame.Width,
                Height = frame.Height,
                Sequence = frame.Sequence,
                PtsUs = frame.PtsUs,
                Payload = payload,
            },
        };
        return ValueTask.FromResult(result);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class SyntheticVideoDecoder : IVideoDecoder
{
    public string Name => "SyntheticCrcDecoder";
    public bool IsHardware => false;
    public string? FallbackReason => null;

    public ValueTask<IReadOnlyList<DecodedVideoFrame>> DecodeAsync(EncodedVideoFrame frame, CancellationToken ct)
    {
        if (frame.Codec != VideoCodec.Synthetic)
        {
            throw new InvalidDataException($"合成解码器收到不支持的编码 {frame.Codec}");
        }
        var decoded = SyntheticPayload.Decode(frame.Payload, frame.Width, frame.Height, frame.Sequence, frame.PtsUs, frame.IsKeyFrame);
        IReadOnlyList<DecodedVideoFrame> result = new[] { decoded };
        return ValueTask.FromResult(result);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
