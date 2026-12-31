using System.Buffers.Binary;
using System.Text;

namespace P2PRemote.Session.Audio;

/// <summary>信道 6 帧类型。</summary>
public static class AudioFrameTypes
{
    /// <summary>PCM 数据帧（48kHz 16bit，约 20ms/帧）。</summary>
    public const byte Pcm = 0x10;

    /// <summary>采集开始/停止状态帧。</summary>
    public const byte CaptureState = 0x11;

    /// <summary>音量级元数据帧（静音状态 + 峰值电平，周期性发送）。</summary>
    public const byte VolumeMeta = 0x12;
}

/// <summary>CaptureState 帧的采集状态码。</summary>
public enum AudioCaptureState : byte
{
    /// <summary>采集已启动（被控端对 audio.request(start) 的确认，先于首个 PCM 帧）。</summary>
    Started = 1,

    /// <summary>采集已停止（audio.request(stop) 确认或被控端主动停止）。</summary>
    Stopped = 2,

    /// <summary>采集异常中止（reason 携带原因，会话不中断）。</summary>
    Error = 3,
}

/// <summary>一段 PCM 音频数据（16bit 小端交错）。</summary>
public sealed class AudioChunk
{
    public AudioChunk(int sampleRateHz, int channels, int sampleFrames, byte[] data)
    {
        SampleRateHz = sampleRateHz;
        Channels = channels;
        SampleFrames = sampleFrames;
        Data = data;
    }

    public int SampleRateHz { get; }
    public int Channels { get; }
    /// <summary>每声道采样点数（Data 长度 = SampleFrames * Channels * 2）。</summary>
    public int SampleFrames { get; }
    public byte[] Data { get; }
}

/// <summary>
/// 信道 6 音频帧编解码。公共头 4 字节：
/// <code>magic(2)='AU' | version(1)=1 | type(1)</code>
/// 负载：
/// - 0x10 PCM：codec(1)=1(PCM s16le) | channels(1) | sampleRate(u16 LE) | sampleFrames(u16 LE) | pcm(≤64KiB)
/// - 0x11 采集状态：state(1:1=started/2=stopped/3=error) | reasonLen(u16 LE) | reason(UTF8 可选)
/// - 0x12 音量元数据：muted(1:0=否/1=是/255=未知) | levelPercent(1:0..100)
/// ARQ 保证可靠有序，无需帧内序号；解码对非法帧返回 false（计数丢弃，不中断会话）。
/// </summary>
public static class AudioWire
{
    public const int HeaderSize = 4;
    public const byte Version = 1;
    public const byte CodecPcmS16Le = 1;
    public const int MaxFrameSize = 64 * 1024;
    public const byte MuteUnknown = 255;

    private static bool IsHeaderValid(ReadOnlySpan<byte> data, byte expectedType)
    {
        return data.Length >= HeaderSize
            && data[0] == (byte)'A'
            && data[1] == (byte)'U'
            && data[2] == Version
            && data[3] == expectedType;
    }

    /// <summary>编码 PCM 数据帧（20ms/帧：48kHz 立体声 16bit 为 960 帧/3840 字节）。</summary>
    public static byte[] EncodePcm(int sampleRateHz, int channels, int sampleFrames, ReadOnlySpan<byte> pcm)
    {
        if (sampleRateHz is < 8000 or > 192_000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz), "采样率超出支持范围 (8000..192000)");
        }
        if (channels is < 1 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "声道数仅支持 1/2");
        }
        if (sampleFrames is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleFrames), "采样帧数超出 u16 范围");
        }
        if (pcm.Length != sampleFrames * channels * 2 || pcm.Length > MaxFrameSize)
        {
            throw new ArgumentException($"PCM 数据长度与采样参数不符: {pcm.Length}", nameof(pcm));
        }
        var buffer = new byte[HeaderSize + 6 + pcm.Length];
        buffer[0] = (byte)'A';
        buffer[1] = (byte)'U';
        buffer[2] = Version;
        buffer[3] = AudioFrameTypes.Pcm;
        buffer[4] = CodecPcmS16Le;
        buffer[5] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6), (ushort)sampleRateHz);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), (ushort)sampleFrames);
        pcm.CopyTo(buffer.AsSpan(HeaderSize + 6));
        return buffer;
    }

    public static bool TryDecodePcm(ReadOnlySpan<byte> frame, out AudioChunk? chunk)
    {
        chunk = null;
        if (!IsHeaderValid(frame, AudioFrameTypes.Pcm) || frame.Length < HeaderSize + 6)
        {
            return false;
        }
        byte codec = frame[4];
        byte channels = frame[5];
        int sampleRate = BinaryPrimitives.ReadUInt16LittleEndian(frame[6..]);
        int sampleFrames = BinaryPrimitives.ReadUInt16LittleEndian(frame[8..]);
        int expected = sampleFrames * channels * 2;
        if (codec != CodecPcmS16Le || channels is < 1 or > 2 || sampleRate < 8000
            || sampleFrames == 0 || expected <= 0 || frame.Length != HeaderSize + 6 + expected)
        {
            return false;
        }
        chunk = new AudioChunk(sampleRate, channels, sampleFrames, frame[(HeaderSize + 6)..].ToArray());
        return true;
    }

    public static byte[] EncodeCaptureState(AudioCaptureState state, string? reason = null)
    {
        byte[] reasonBytes = Encoding.UTF8.GetBytes(reason ?? string.Empty);
        if (reasonBytes.Length > 255)
        {
            reasonBytes = reasonBytes[..255];
        }
        var buffer = new byte[HeaderSize + 3 + reasonBytes.Length];
        buffer[0] = (byte)'A';
        buffer[1] = (byte)'U';
        buffer[2] = Version;
        buffer[3] = AudioFrameTypes.CaptureState;
        buffer[4] = (byte)state;
        buffer[5] = (byte)(reasonBytes.Length >> 8);
        buffer[6] = (byte)(reasonBytes.Length & 0xFF);
        reasonBytes.CopyTo(buffer.AsSpan(HeaderSize + 3));
        return buffer;
    }

    public static bool TryDecodeCaptureState(ReadOnlySpan<byte> frame, out AudioCaptureState state, out string? reason)
    {
        state = 0;
        reason = null;
        if (!IsHeaderValid(frame, AudioFrameTypes.CaptureState) || frame.Length < HeaderSize + 3)
        {
            return false;
        }
        byte stateByte = frame[4];
        if (stateByte is < 1 or > 3)
        {
            return false;
        }
        int reasonLen = (frame[5] << 8) | frame[6];
        if (frame.Length != HeaderSize + 3 + reasonLen || reasonLen > 255)
        {
            return false;
        }
        state = (AudioCaptureState)stateByte;
        if (reasonLen > 0)
        {
            reason = Encoding.UTF8.GetString(frame[(HeaderSize + 3)..(HeaderSize + 3 + reasonLen)]);
        }
        return true;
    }

    public static byte[] EncodeVolumeMeta(bool? muted, int levelPercent)
    {
        var buffer = new byte[HeaderSize + 2];
        buffer[0] = (byte)'A';
        buffer[1] = (byte)'U';
        buffer[2] = Version;
        buffer[3] = AudioFrameTypes.VolumeMeta;
        buffer[4] = muted is null ? MuteUnknown : (muted.Value ? (byte)1 : (byte)0);
        buffer[5] = (byte)Math.Clamp(levelPercent, 0, 100);
        return buffer;
    }

    public static bool TryDecodeVolumeMeta(ReadOnlySpan<byte> frame, out bool? muted, out int levelPercent)
    {
        muted = null;
        levelPercent = 0;
        if (!IsHeaderValid(frame, AudioFrameTypes.VolumeMeta) || frame.Length != HeaderSize + 2)
        {
            return false;
        }
        muted = frame[4] switch
        {
            0 => false,
            1 => true,
            _ => null,
        };
        levelPercent = Math.Min(frame[5], (byte)100);
        return true;
    }
}
