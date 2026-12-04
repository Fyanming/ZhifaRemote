using System.Numerics;
using System.Security.Cryptography;

namespace RemoteDesk.Core.Crypto;

/// <summary>
/// P-256 公钥的线格式转换。
///
/// 线协议里统一用「未压缩点」：0x04 || X(32) || Y(32)，共 65 字节。
/// .NET 的 ECParameters 是 X/Y 分段，两者互转很容易在长度上出错
/// （X 高位为 0 时导出 31 字节），所以集中在这里处理并补齐。
/// </summary>
public static class EcPointCodec
{
    public const int RawLength = 65;

    public static byte[] Export(ECDiffieHellman ecdh)
    {
        var p = ecdh.ExportParameters(false);
        return Pack(p.Q);
    }

    public static byte[] Export(ECDsa ecdsa)
    {
        var p = ecdsa.ExportParameters(false);
        return Pack(p.Q);
    }

    private static byte[] Pack(ECPoint q)
    {
        var buf = new byte[RawLength];
        buf[0] = 0x04;
        q.X!.CopyTo(buf, 1 + (32 - q.X!.Length));
        q.Y!.CopyTo(buf, 33 + (32 - q.Y!.Length));
        return buf;
    }

    public static ECPoint Unpack(ReadOnlySpan<byte> raw)
    {
        if (raw.Length != RawLength || raw[0] != 0x04)
            throw new CryptographicException("公钥必须是 65 字节未压缩 P-256 点（首字节 0x04）");
        return new ECPoint
        {
            X = raw.Slice(1, 32).ToArray(),
            Y = raw.Slice(33, 32).ToArray(),
        };
    }

    public static ECDiffieHellman ImportECDiffieHellman(ReadOnlySpan<byte> raw)
        => ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = Unpack(raw),
        });

    public static ECDsa ImportECDsa(ReadOnlySpan<byte> raw)
        => ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = Unpack(raw),
        });

    /// <summary>ECDSA 签名/验签统一用 IEEE P1363 定长格式（64 字节），避免 DER 长度可变。</summary>
    public static byte[] Sign(ECDsa key, ReadOnlySpan<byte> data)
        => key.SignData(data.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(ECDsa key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64) return false;
        try
        {
            return key.VerifyData(data.ToArray(), signature.ToArray(), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static string Fingerprint(ReadOnlySpan<byte> raw)
    {
        var hash = SHA256.HashData(raw);
        return Convert.ToHexString(hash);
    }

    public static bool IsValidRaw(ReadOnlySpan<byte> raw)
        => raw.Length == RawLength && raw[0] == 0x04 && !(raw[1] == 0 && raw.Slice(1, 32).IndexOfAnyExcept((byte)0) < 0);
}
