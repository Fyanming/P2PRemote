using System.Numerics;
using System.Security.Cryptography;

namespace P2PRemote.Session.Lan;

/// <summary>
/// 纯托管 Ed25519（RFC 8032）签名/验签/密钥派生，实现 LAN 设备身份校验。
/// 仅用于每次连接的握手签名，使用 BigInteger 实现（性能满足低频率签名，不用于大吞吐场景）。
/// </summary>
public static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(-121665 * Inverse(121666));
    private static readonly BigInteger SqrtM1 = ModPow(2, (P - 1) / 4);
    private static readonly BigInteger BaseX = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202");
    private static readonly BigInteger BaseY = BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960");
    private static readonly Point BasePoint = new(BaseX, BaseY, BigInteger.One, Mod(BaseX * BaseY));

    private readonly struct Point
    {
        public Point(BigInteger x, BigInteger y, BigInteger z, BigInteger t)
        {
            X = x;
            Y = y;
            Z = z;
            T = t;
        }

        public BigInteger X { get; }
        public BigInteger Y { get; }
        public BigInteger Z { get; }
        public BigInteger T { get; }
    }

    private static readonly Point Identity = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);

    /// <summary>由 32 字节种子派生 32 字节公钥。</summary>
    public static byte[] GetPublicKey(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
        {
            throw new ArgumentException("Ed25519 种子必须为 32 字节", nameof(seed));
        }
        byte[] h = SHA512.HashData(seed);
        byte[] scalarBytes = h.AsSpan(0, 32).ToArray();
        Clamp(scalarBytes);
        BigInteger scalar = FromLittleEndian(scalarBytes);
        return EncodePoint(ScalarMult(BasePoint, scalar));
    }

    /// <summary>使用 32 字节种子对消息签名，返回 64 字节签名。</summary>
    public static byte[] Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message)
    {
        if (seed.Length != SeedSize)
        {
            throw new ArgumentException("Ed25519 种子必须为 32 字节", nameof(seed));
        }
        byte[] h = SHA512.HashData(seed);
        byte[] scalarBytes = h.AsSpan(0, 32).ToArray();
        Clamp(scalarBytes);
        BigInteger a = FromLittleEndian(scalarBytes);
        byte[] prefix = h.AsSpan(32, 32).ToArray();
        byte[] publicKey = EncodePoint(ScalarMult(BasePoint, a));

        byte[] rInput = new byte[prefix.Length + message.Length];
        prefix.CopyTo(rInput, 0);
        message.CopyTo(rInput.AsSpan(prefix.Length));
        BigInteger r = ScalarModL(SHA512.HashData(rInput));
        byte[] rEncoded = EncodePoint(ScalarMult(BasePoint, r));

        byte[] kInput = new byte[rEncoded.Length + publicKey.Length + message.Length];
        rEncoded.CopyTo(kInput, 0);
        publicKey.CopyTo(kInput, rEncoded.Length);
        message.CopyTo(kInput.AsSpan(rEncoded.Length + publicKey.Length));
        BigInteger k = ScalarModL(SHA512.HashData(kInput));

        BigInteger s = (r + k * a) % L;
        if (s.Sign < 0)
        {
            s += L;
        }

        var signature = new byte[SignatureSize];
        rEncoded.CopyTo(signature, 0);
        WriteLittleEndian(s, signature.AsSpan(32, 32));
        return signature;
    }

    /// <summary>校验 64 字节签名与 32 字节公钥。</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize)
        {
            return false;
        }
        BigInteger s = FromLittleEndian(signature.Slice(32, 32));
        if (s >= L)
        {
            return false;
        }
        if (!TryDecodePoint(publicKey, out Point a) || !TryDecodePoint(signature[..32], out Point r))
        {
            return false;
        }

        byte[] kInput = new byte[SignatureSize + message.Length];
        signature[..32].CopyTo(kInput);
        publicKey.CopyTo(kInput.AsSpan(32));
        message.CopyTo(kInput.AsSpan(64));
        BigInteger k = ScalarModL(SHA512.HashData(kInput));

        Point lhs = ScalarMult(BasePoint, s);
        Point rhs = Add(r, ScalarMult(a, k));
        return EncodePoint(lhs).AsSpan().SequenceEqual(EncodePoint(rhs));
    }

    /// <summary>生成新的 32 字节随机种子。</summary>
    public static byte[] GenerateSeed() => RandomNumberGenerator.GetBytes(SeedSize);

    private static void Clamp(byte[] scalar)
    {
        scalar[0] &= 248;
        scalar[31] &= 127;
        scalar[31] |= 64;
    }

    private static BigInteger ScalarModL(byte[] hash64) => FromLittleEndian(hash64) % L;

    private static Point Add(Point p, Point q)
    {
        BigInteger a = Mod((p.Y - p.X) * (q.Y - q.X));
        BigInteger b = Mod((p.Y + p.X) * (q.Y + q.X));
        BigInteger c = Mod(p.T * 2 * D * q.T);
        BigInteger d = Mod(p.Z * 2 * q.Z);
        BigInteger e = Mod(b - a);
        BigInteger f = Mod(d - c);
        BigInteger g = Mod(d + c);
        BigInteger h = Mod(b + a);
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static Point Double(Point p)
    {
        BigInteger a = Mod(p.X * p.X);
        BigInteger b = Mod(p.Y * p.Y);
        BigInteger c = Mod(2 * p.Z * p.Z);
        BigInteger h = Mod(a + b);
        BigInteger e = Mod(h - Mod((p.X + p.Y) * (p.X + p.Y)));
        BigInteger g = Mod(a - b);
        BigInteger f = Mod(c + g);
        return new Point(Mod(e * f), Mod(h * g), Mod(f * g), Mod(e * h));
    }

    private static Point ScalarMult(Point point, BigInteger scalar)
    {
        if (scalar.Sign < 0)
        {
            scalar = Mod(scalar);
            if (scalar.Sign != 0)
            {
                scalar = L - (scalar % L);
            }
        }
        Point result = Identity;
        Point addend = point;
        while (scalar > 0)
        {
            if (!scalar.IsEven)
            {
                result = Add(result, addend);
            }
            addend = Double(addend);
            scalar >>= 1;
        }
        return result;
    }

    private static byte[] EncodePoint(Point point)
    {
        BigInteger zInv = Inverse(point.Z);
        BigInteger x = Mod(point.X * zInv);
        BigInteger y = Mod(point.Y * zInv);
        var bytes = new byte[32];
        WriteLittleEndian(y, bytes);
        bytes[31] = (byte)((bytes[31] & 0x7F) | ((x & 1) == 0 ? 0 : 0x80));
        return bytes;
    }

    private static bool TryDecodePoint(ReadOnlySpan<byte> encoded, out Point point)
    {
        point = Identity;
        if (encoded.Length != 32)
        {
            return false;
        }
        byte[] copy = encoded.ToArray();
        bool sign = (copy[31] & 0x80) != 0;
        copy[31] &= 0x7F;
        BigInteger y = FromLittleEndian(copy);
        if (y >= P)
        {
            return false;
        }
        BigInteger y2 = Mod(y * y);
        BigInteger u = Mod(y2 - 1);
        BigInteger v = Mod(D * y2 + 1);
        BigInteger v3 = Mod(v * v * v);
        BigInteger v7 = Mod(v3 * v3 * v);
        BigInteger x = Mod(u * v3 * ModPow(Mod(u * v7), (P - 5) / 8));
        BigInteger vx2 = Mod(v * x * x);
        if (vx2 != u)
        {
            if (vx2 == Mod(-u))
            {
                x = Mod(x * SqrtM1);
            }
            else
            {
                return false;
            }
        }
        if (x.IsZero && sign)
        {
            return false;
        }
        if ((x.IsEven ? false : true) != sign)
        {
            x = P - x;
        }
        point = new Point(x, y, BigInteger.One, Mod(x * y));
        return true;
    }

    private static BigInteger Mod(BigInteger value)
    {
        BigInteger r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ModPow(BigInteger baseValue, BigInteger exponent)
    {
        BigInteger result = BigInteger.One;
        BigInteger b = Mod(baseValue);
        while (exponent > 0)
        {
            if (!exponent.IsEven)
            {
                result = Mod(result * b);
            }
            b = Mod(b * b);
            exponent >>= 1;
        }
        return result;
    }

    private static BigInteger Inverse(BigInteger value) => ModPow(value, P - 2);

    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes) =>
        new(bytes, isUnsigned: true, isBigEndian: false);

    private static void WriteLittleEndian(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        int count = Math.Min(bytes.Length, destination.Length);
        bytes.AsSpan(0, count).CopyTo(destination);
    }
}
