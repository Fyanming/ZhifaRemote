using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ZhifaRemote.Services.Udp;

/// <summary>
/// 端到端数据报加密：P-256 ECDH 协商 + HKDF-SHA256 派生双向密钥 + AES-256-GCM。
/// 收发方向使用独立密钥，因此 nonce 计数器不会跨方向碰撞。
/// 服务端只做转发，无法解开任何业务内容。
/// </summary>
public sealed class DatagramCipher : IDisposable
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] HkdfSalt = Encoding.UTF8.GetBytes("paperaxe-p2p-v2");
    private static readonly byte[] InfoInitiatorToResponder = Encoding.UTF8.GetBytes("initiator->responder");
    private static readonly byte[] InfoResponderToInitiator = Encoding.UTF8.GetBytes("responder->initiator");

    private readonly ECDiffieHellman _ecdh;
    private AesGcm? _sendCipher;
    private AesGcm? _recvCipher;
    private long _sendCounter;

    public DatagramCipher()
    {
        _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    }

    public bool IsReady => _sendCipher is not null;

    public byte[] ExportPublicKey() => _ecdh.ExportSubjectPublicKeyInfo();

    public void DeriveKeys(byte[] peerPublicKey, bool localIsInitiator)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublicKey, out _);
        var secret = _ecdh.DeriveKeyMaterial(peer.PublicKey);
        try
        {
            var sendInfo = localIsInitiator ? InfoInitiatorToResponder : InfoResponderToInitiator;
            var recvInfo = localIsInitiator ? InfoResponderToInitiator : InfoInitiatorToResponder;
            var sendKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, HkdfSalt, sendInfo);
            var recvKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, HkdfSalt, recvInfo);
            _sendCipher?.Dispose();
            _recvCipher?.Dispose();
            _sendCipher = new AesGcm(sendKey, TagSize);
            _recvCipher = new AesGcm(recvKey, TagSize);
            CryptographicOperations.ZeroMemory(sendKey);
            CryptographicOperations.ZeroMemory(recvKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>加密：输出 nonce(12) + 密文 + tag(16)。</summary>
    public byte[] Seal(byte[] plain)
    {
        var send = _sendCipher ?? throw new InvalidOperationException("密钥尚未协商完成");
        var nonce = new byte[NonceSize];
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), Interlocked.Increment(ref _sendCounter));
        var output = new byte[NonceSize + plain.Length + TagSize];
        nonce.CopyTo(output, 0);
        send.Encrypt(
            nonce,
            plain,
            output.AsSpan(NonceSize, plain.Length),
            output.AsSpan(NonceSize + plain.Length, TagSize));
        return output;
    }

    /// <summary>解密失败（被篡改或密钥不符）时返回 null，不抛异常以保护接收循环。</summary>
    public byte[]? Open(byte[] packet)
    {
        var recv = _recvCipher;
        if (recv is null || packet.Length < NonceSize + TagSize) return null;
        var cipherLength = packet.Length - NonceSize - TagSize;
        var plain = new byte[cipherLength];
        try
        {
            recv.Decrypt(
                packet.AsSpan(0, NonceSize),
                packet.AsSpan(NonceSize, cipherLength),
                packet.AsSpan(NonceSize + cipherLength, TagSize),
                plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        return plain;
    }

    public void Dispose()
    {
        _ecdh.Dispose();
        _sendCipher?.Dispose();
        _recvCipher?.Dispose();
    }
}
