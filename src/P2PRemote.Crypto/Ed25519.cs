using System.Numerics;
using System.Security.Cryptography;

namespace P2PRemote.Crypto;

/// <summary>
/// Ed25519（RFC 8032）纯托管实现：仅用于设备身份签名/验签与 Punch 签名校验（不用于大批量吞吐）。
/// 选择纯托管实现是为了避免在 .NET 10 无内置 Ed25519 时引入第三方 NuGet 依赖。
/// </summary>
public static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) +
                                           BigInteger.Parse("27742317777372353535851937790883648493", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly BigInteger D = Mod(-121665 * ModInverse(121666));
    private static readonly BigInteger D2 = Mod(2 * D);
    private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);

    private static readonly Point BasePoint = DecodePoint(Convert.FromHexString(
        "5866666666666666666666666666666666666666666666666666666666666666"))!.Value;

    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    private static readonly Point Identity = new(0, 1, 1, 0);

    /// <summary>由 32 字节私钥种子派生 32 字节公钥。</summary>
    public static byte[] GetPublicKey(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
        {
            throw new ArgumentException("Ed25519 种子必须为 32 字节", nameof(seed));
        }
        byte[] h = SHA512.HashData(seed);
        byte[] scalarBytes = h[..32];
        Clamp(scalarBytes);
        BigInteger a = FromLittleEndian(scalarBytes);
        Point pub = ScalarMult(BasePoint, a);
        return EncodePoint(pub);
    }

    public static (byte[] Seed, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] seed = RandomNumberGenerator.GetBytes(SeedSize);
        return (seed, GetPublicKey(seed));
    }

    /// <summary>RFC 8032 Ed25519 签名（64 字节：R || S）。</summary>
    public static byte[] Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message)
    {
        if (seed.Length != SeedSize)
        {
            throw new ArgumentException("Ed25519 种子必须为 32 字节", nameof(seed));
        }
        byte[] h = SHA512.HashData(seed);
        byte[] scalarBytes = h[..32];
        Clamp(scalarBytes);
        BigInteger a = FromLittleEndian(scalarBytes);
        byte[] prefix = h[32..];

        byte[] rInput = new byte[prefix.Length + message.Length];
        prefix.CopyTo(rInput, 0);
        message.CopyTo(rInput.AsSpan(prefix.Length));
        BigInteger r = Mod(FromLittleEndian(SHA512.HashData(rInput)), L);
        Point rPoint = ScalarMult(BasePoint, r);
        byte[] rEncoded = EncodePoint(rPoint);
        byte[] aEncoded = GetPublicKey(seed);

        byte[] kInput = new byte[64 + message.Length];
        rEncoded.CopyTo(kInput, 0);
        aEncoded.CopyTo(kInput, 32);
        message.CopyTo(kInput.AsSpan(64));
        BigInteger k = Mod(FromLittleEndian(SHA512.HashData(kInput)), L);

        BigInteger s = Mod(r + k * a, L);
        byte[] signature = new byte[SignatureSize];
        rEncoded.CopyTo(signature, 0);
        ToLittleEndian(s, 32).CopyTo(signature, 32);
        return signature;
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize)
        {
            return false;
        }
        Point? aPoint = DecodePoint(publicKey.ToArray());
        if (aPoint is null)
        {
            return false;
        }
        byte[] rBytes = signature[..32].ToArray();
        Point? rPoint = DecodePoint(rBytes);
        if (rPoint is null)
        {
            return false;
        }
        BigInteger s = FromLittleEndian(signature[32..]);
        if (s >= L)
        {
            return false;
        }

        byte[] kInput = new byte[64 + message.Length];
        rBytes.CopyTo(kInput, 0);
        publicKey.CopyTo(kInput.AsSpan(32));
        message.CopyTo(kInput.AsSpan(64));
        BigInteger k = Mod(FromLittleEndian(SHA512.HashData(kInput)), L);

        Point lhs = ScalarMult(BasePoint, s);
        Point rhs = Add(rPoint.Value, ScalarMult(aPoint.Value, k));
        byte[] lhsEnc = EncodePoint(lhs);
        byte[] rhsEnc = EncodePoint(rhs);
        return CryptographicOperations.FixedTimeEquals(lhsEnc, rhsEnc);
    }

    private static void Clamp(byte[] scalar)
    {
        scalar[0] &= 248;
        scalar[31] &= 127;
        scalar[31] |= 64;
    }

    private static Point Add(Point p, Point q)
    {
        BigInteger a = Mod((p.Y - p.X) * (q.Y - q.X));
        BigInteger b = Mod((p.Y + p.X) * (q.Y + q.X));
        BigInteger c = Mod(D2 * p.T * q.T);
        BigInteger d = Mod(2 * p.Z * q.Z);
        BigInteger e = b - a;
        BigInteger f = d - c;
        BigInteger g = d + c;
        BigInteger h = b + a;
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static Point ScalarMult(Point p, BigInteger scalar)
    {
        Point result = Identity;
        Point addend = p;
        while (scalar > 0)
        {
            if (!scalar.IsEven)
            {
                result = Add(result, addend);
            }
            addend = Add(addend, addend);
            scalar >>= 1;
        }
        return result;
    }

    private static byte[] EncodePoint(Point p)
    {
        BigInteger zInv = ModInverse(p.Z);
        BigInteger x = Mod(p.X * zInv);
        BigInteger y = Mod(p.Y * zInv);
        byte[] bytes = ToLittleEndian(y, 32);
        if ((x & 1) == 1)
        {
            bytes[31] |= 0x80;
        }
        return bytes;
    }

    private static Point? DecodePoint(byte[] bytes)
    {
        if (bytes.Length != 32)
        {
            return null;
        }
        byte[] yBytes = bytes.ToArray();
        bool xOdd = (yBytes[31] & 0x80) != 0;
        yBytes[31] &= 0x7F;
        BigInteger y = FromLittleEndian(yBytes);
        if (y >= P)
        {
            return null;
        }
        BigInteger y2 = Mod(y * y);
        BigInteger u = Mod(y2 - 1);
        BigInteger v = Mod(D * y2 + 1);
        BigInteger v3 = Mod(v * v * v);
        BigInteger v7 = Mod(v3 * v3 * v);
        BigInteger x = Mod(Mod(u * v3) * BigInteger.ModPow(Mod(u * v7), (P - 5) / 8, P));
        BigInteger vx2 = Mod(v * x * x);
        if (vx2 == u)
        {
        }
        else if (Mod(vx2 + u) == 0)
        {
            x = Mod(x * SqrtM1);
        }
        else
        {
            return null;
        }
        if (x == 0 && xOdd)
        {
            return null;
        }
        if ((x & 1) != (xOdd ? 1 : 0))
        {
            x = Mod(-x);
        }
        return new Point(x, y, 1, Mod(x * y));
    }

    private static BigInteger Mod(BigInteger value)
    {
        BigInteger r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger Mod(BigInteger value, BigInteger modulus)
    {
        BigInteger r = value % modulus;
        return r.Sign < 0 ? r + modulus : r;
    }

    private static BigInteger ModInverse(BigInteger value)
    {
        BigInteger v = Mod(value);
        return BigInteger.ModPow(v, P - 2, P);
    }

    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes) =>
        new(bytes, isUnsigned: true, isBigEndian: false);

    private static byte[] ToLittleEndian(BigInteger value, int size)
    {
        byte[] full = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        byte[] result = new byte[size];
        Array.Copy(full, result, Math.Min(full.Length, size));
        return result;
    }
}
