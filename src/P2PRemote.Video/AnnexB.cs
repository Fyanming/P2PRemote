namespace P2PRemote.Video;

/// <summary>
/// H.264 码流处理：统一输出 Annex-B（00 00 00 01 起始码），并检测 IDR/SPS/PPS。
/// 某些硬件编码器输出 4 字节长度前缀（AVCC）格式，这里统一转换，SPS/PPS 缺失时从
/// MF_MT_MPEG_SEQUENCE_HEADER 补到关键帧前。
/// </summary>
public static class AnnexB
{
    public static bool HasStartCode(ReadOnlySpan<byte> data)
    {
        return (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) ||
               (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1);
    }

    /// <summary>判断是否为 AVCC（4 字节大端长度前缀的 NAL 序列）。</summary>
    public static bool LooksLikeAvcc(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || HasStartCode(data))
        {
            return false;
        }
        int offset = 0;
        int units = 0;
        while (offset + 4 <= data.Length)
        {
            uint length = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
            if (length == 0 || offset + 4 + (long)length > data.Length)
            {
                return false;
            }
            offset += 4 + (int)length;
            units++;
        }
        return offset == data.Length && units > 0;
    }

    /// <summary>AVCC → Annex-B；若已是 Annex-B 则原样复制。</summary>
    public static byte[] ToAnnexB(ReadOnlySpan<byte> data)
    {
        if (HasStartCode(data) || !LooksLikeAvcc(data))
        {
            return data.ToArray();
        }

        using var ms = new MemoryStream(data.Length + 16);
        int offset = 0;
        while (offset + 4 <= data.Length)
        {
            uint length = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
            offset += 4;
            ms.WriteByte(0);
            ms.WriteByte(0);
            ms.WriteByte(0);
            ms.WriteByte(1);
            ms.Write(data.Slice(offset, (int)length));
            offset += (int)length;
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 生成最终输出的 Annex-B 关键帧/普通帧：
    /// 1) 统一为 Annex-B；
    /// 2) 若为关键帧且缺少 SPS(7) 或 PPS(8)，把 sequenceHeader 规范化后前置；
    /// 3) 若样本不是关键帧但含 IDR，则标记由调用方判断（这里不改 flags）。
    /// </summary>
    public static byte[] Normalize(ReadOnlySpan<byte> sample, ReadOnlySpan<byte> sequenceHeader, bool keyFrame)
    {
        byte[] main = ToAnnexB(sample);
        if (!keyFrame || sequenceHeader.IsEmpty)
        {
            return main;
        }

        bool hasSps = ContainsNalType(main, 7);
        bool hasPps = ContainsNalType(main, 8);
        if (hasSps && hasPps)
        {
            return main;
        }

        byte[] seq = ToAnnexB(sequenceHeader);
        if (seq.Length == 0)
        {
            return main;
        }

        var result = new byte[seq.Length + main.Length];
        seq.CopyTo(result, 0);
        main.CopyTo(result, seq.Length);
        return result;
    }

    public static bool ContainsIdr(ReadOnlySpan<byte> annexB) => ContainsNalType(annexB, 5);

    public static bool ContainsNalType(ReadOnlySpan<byte> annexB, int nalType)
    {
        int offset = 0;
        while (TryNextNal(annexB, ref offset, out var nal))
        {
            if (nal.Length > 0 && (nal[0] & 0x1F) == nalType)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsStartCodeAt(ReadOnlySpan<byte> data, int index)
    {
        if (index + 4 <= data.Length &&
            data[index] == 0 && data[index + 1] == 0 && data[index + 2] == 0 && data[index + 3] == 1)
        {
            return true;
        }
        return index + 3 <= data.Length &&
               data[index] == 0 && data[index + 1] == 0 && data[index + 2] == 1;
    }

    private static bool TryNextNal(ReadOnlySpan<byte> data, ref int offset, out ReadOnlySpan<byte> nal)
    {
        nal = default;
        while (offset < data.Length)
        {
            int startLen = 0;
            if (offset + 3 <= data.Length && data[offset] == 0 && data[offset + 1] == 0 && data[offset + 2] == 1)
            {
                startLen = 3;
            }
            else if (offset + 4 <= data.Length && data[offset] == 0 && data[offset + 1] == 0 && data[offset + 2] == 0 && data[offset + 3] == 1)
            {
                startLen = 4;
            }

            if (startLen == 0)
            {
                offset++;
                continue;
            }

            int nalStart = offset + startLen;
            int scan = nalStart;
            while (scan < data.Length)
            {
                if (IsStartCodeAt(data, scan))
                {
                    break;
                }
                scan++;
            }
            nal = data[nalStart..scan];
            offset = scan;
            return true;
        }
        return false;
    }
}
