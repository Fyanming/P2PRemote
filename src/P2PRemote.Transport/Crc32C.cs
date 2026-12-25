namespace P2PRemote.Transport;

/// <summary>CRC32C（Castagnoli）软件实现，用于 UDP 数据包完整性校验。</summary>
public static class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var state = CreateState();
        Update(ref state, data);
        return Finish(state);
    }

    public static uint CreateState() => 0xFFFFFFFFu;

    public static void Update(ref uint state, ReadOnlySpan<byte> data)
    {
        uint crc = state;
        foreach (byte b in data)
        {
            crc = Table[(byte)(crc ^ b)] ^ (crc >> 8);
        }
        state = crc;
    }

    public static uint Finish(uint state) => state ^ 0xFFFFFFFFu;
}
