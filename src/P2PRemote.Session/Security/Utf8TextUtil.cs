using System.Text;

namespace P2PRemote.Session.Security;

/// <summary>UTF-8 增量校验/按字符边界截断工具（Host 流式输出与 Controller 输出缓冲共用）。</summary>
public static class Utf8TextUtil
{
    /// <summary>
    /// 分析字节序列：返回 true 表示前缀合法（validPrefixLength 之前的字节是完整合法 UTF-8，尾部可能有 incompleteTailLength 字节的未完成字符）；
    /// 返回 false 表示存在非法字节序列（二进制/非 UTF-8 内容）。
    /// </summary>
    public static bool TryAnalyze(ReadOnlySpan<byte> data, out int validPrefixLength, out int incompleteTailLength)
    {
        int i = 0;
        while (i < data.Length)
        {
            byte b = data[i];
            if (b < 0x80)
            {
                i++;
                continue;
            }
            int need;
            byte minSecond = 0x80;
            byte maxSecond = 0xBF;
            if (b >= 0xC2 && b <= 0xDF)
            {
                need = 2;
            }
            else if (b >= 0xE0 && b <= 0xEF)
            {
                need = 3;
                if (b == 0xE0)
                {
                    minSecond = 0xA0;
                }
                else if (b == 0xED)
                {
                    maxSecond = 0x9F;
                }
            }
            else if (b >= 0xF0 && b <= 0xF4)
            {
                need = 4;
                if (b == 0xF0)
                {
                    minSecond = 0x90;
                }
                else if (b == 0xF4)
                {
                    maxSecond = 0x8F;
                }
            }
            else
            {
                validPrefixLength = i;
                incompleteTailLength = 0;
                return false;
            }
            int avail = data.Length - i;
            if (avail < need)
            {
                for (int j = 1; j < avail; j++)
                {
                    byte c = data[i + j];
                    if (c < 0x80 || c > 0xBF || (j == 1 && (c < minSecond || c > maxSecond)))
                    {
                        validPrefixLength = i;
                        incompleteTailLength = 0;
                        return false;
                    }
                }
                validPrefixLength = i;
                incompleteTailLength = avail;
                return true;
            }
            for (int j = 1; j < need; j++)
            {
                byte c = data[i + j];
                if (c < 0x80 || c > 0xBF || (j == 1 && (c < minSecond || c > maxSecond)))
                {
                    validPrefixLength = i;
                    incompleteTailLength = 0;
                    return false;
                }
            }
            i += need;
        }
        validPrefixLength = i;
        incompleteTailLength = 0;
        return true;
    }

    public static bool IsValidUtf8(ReadOnlySpan<byte> data) => TryAnalyze(data, out _, out int tail) && tail == 0;

    /// <summary>返回不超过 maxBytes 且不切断多字节 UTF-8 字符的前缀长度（非 UTF-8 时截断为非法序列前/或按原始字节）。</summary>
    public static int CutAtCharBoundary(ReadOnlySpan<byte> data, int maxBytes)
    {
        if (maxBytes >= data.Length)
        {
            return data.Length;
        }
        if (maxBytes <= 0)
        {
            return 0;
        }
        // 向前回退至字符起始字节，确保前缀为完整 UTF-8
        int end = maxBytes;
        int back = 0;
        while (end > 0 && back < 4)
        {
            if (IsValidUtf8(data[..end]))
            {
                return end;
            }
            end--;
            back++;
        }
        if (IsValidUtf8(data[..maxBytes]))
        {
            return maxBytes;
        }
        // 非法/二进制数据：直接按 maxBytes 截断
        return maxBytes;
    }

    public static string DecodeUtf8(ReadOnlySpan<byte> data) => Encoding.UTF8.GetString(data);
}
