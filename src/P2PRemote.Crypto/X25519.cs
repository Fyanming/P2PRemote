using System.Numerics;
using System.Security.Cryptography;

namespace P2PRemote.Crypto;

/// <summary>X25519（RFC 7748）纯托管实现，用于 PPE1 会话临时密钥协商（前向保密）。</summary>
public static class X25519
{
    public const int KeySize = 32;
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private const int A24 = 121665;

    public static (byte[] PrivateKey, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] priv = RandomNumberGenerator.GetBytes(KeySize);
        return (priv, ScalarMult(priv, BasePoint));
    }

    public static byte[] BasePoint
    {
        get
        {
            byte[] b = new byte[KeySize];
            b[0] = 9;
            return b;
        }
    }

    public static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate)
    {
        if (scalar.Length != KeySize || uCoordinate.Length != KeySize)
        {
            throw new ArgumentException("X25519 标量与坐标必须为 32 字节");
        }
        byte[] k = scalar.ToArray();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
        BigInteger scalarInt = new(k, isUnsigned: true, isBigEndian: false);

        byte[] uBytes = uCoordinate.ToArray();
        uBytes[31] &= 127;
        BigInteger x1 = Mod(new BigInteger(uBytes, isUnsigned: true, isBigEndian: false));
        BigInteger x2 = 1;
        BigInteger z2 = 0;
        BigInteger x3 = x1;
        BigInteger z3 = 1;
        int swap = 0;

        for (int t = 254; t >= 0; t--)
        {
            int kt = (int)((scalarInt >> t) & 1);
            swap ^= kt;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            BigInteger a = Mod(x2 + z2);
            BigInteger aa = Mod(a * a);
            BigInteger b = Mod(x2 - z2);
            BigInteger bb = Mod(b * b);
            BigInteger e = Mod(aa - bb);
            BigInteger c = Mod(x3 + z3);
            BigInteger d = Mod(x3 - z3);
            BigInteger da = Mod(d * a);
            BigInteger cb = Mod(c * b);
            x3 = Mod((da + cb) * (da + cb));
            z3 = Mod(x1 * Mod((da - cb) * (da - cb)));
            x2 = Mod(aa * bb);
            z2 = Mod(e * Mod(aa + A24 * e));
        }
        if (swap != 0)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }
        BigInteger result = Mod(x2 * BigInteger.ModPow(z2, P - 2, P));
        byte[] full = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        byte[] output = new byte[KeySize];
        Array.Copy(full, output, Math.Min(full.Length, KeySize));
        return output;
    }

    public static byte[] SharedSecret(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> peerPublicKey) =>
        ScalarMult(privateKey, peerPublicKey);

    private static BigInteger Mod(BigInteger value)
    {
        BigInteger r = value % P;
        return r.Sign < 0 ? r + P : r;
    }
}
