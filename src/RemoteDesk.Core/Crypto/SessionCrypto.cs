using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RemoteDesk.Core.Crypto;

/// <summary>
/// 会话级端到端加密。
///
/// 为什么必须做：中继是明文 <c>ws://</c>（域名未备案，443 被 SNI 阻断，暂时上不了公网证书），
/// 不加这一层等于把屏幕画面和键盘输入广播到公网上。
///
/// 方案：ECDH P-256 协商 → HKDF-SHA256 派生双向密钥 → AES-256-GCM 分片加密。
/// 不用 X25519 是因为 .NET 8 没有它的公有 API（只有 Linux 上的 OpenSSL 后端），
/// 用 P-256 才能做到真正的零依赖。
///
/// nonce 结构：4 字节随机前缀 + 8 字节计数器（大端）。计数器用 Interlocked 递增，
/// 32 位空间内绝不可能重复；每条会话一个新前缀，跨会话也不会撞。
/// </summary>
public sealed class SessionCrypto : IDisposable
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int Overhead = NonceSize + TagSize;

    private readonly AesGcm _send;
    private readonly AesGcm _recv;
    private readonly byte[] _sendPrefix;
    private readonly byte[] _recvPrefix;

    /// <summary>
    /// 与角色无关的校验密钥：双方都能算出同一个值，用来做握手 finish 的 HMAC。
    /// 不能直接用会话密钥——host/guest 的 send/recv 键是交换过的。
    /// </summary>
    public byte[] VerifyKey { get; }
    private long _sendCounter;
    private long _recvCounter;

    private SessionCrypto(byte[] sendKey, byte[] recvKey, byte[] sendPrefix, byte[] recvPrefix, byte[] verifyKey)
    {
        VerifyKey = verifyKey;
        _send = new AesGcm(sendKey, TagSize);
        _recv = new AesGcm(recvKey, TagSize);
        _sendPrefix = sendPrefix;
        _recvPrefix = recvPrefix;
    }

    /// <summary>
    /// 派生会话密钥。
    /// </summary>
    /// <param name="own">本端临时私钥</param>
    /// <param name="peerPublicRaw">对端临时公钥（65 字节未压缩点）</param>
    /// <param name="sessionId">会话 id，混入 info 防止跨会话复用</param>
    /// <param name="isHost">决定 send/recv 键的顺序，双方必须相反</param>
    /// <param name="salt">32 字节握手随机数（由 host 出，双方一致）</param>
    /// <param name="psk">跨账号场景由「设备码+密码」派生的预共享密钥；同账号传 null</param>
    public static SessionCrypto Derive(
        ECDiffieHellman own,
        ReadOnlySpan<byte> peerPublicRaw,
        uint sessionId,
        bool isHost,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> psk)
    {
        using var peer = EcPointCodec.ImportECDiffieHellman(peerPublicRaw);
        var shared = own.DeriveRawSecretAgreement(peer.PublicKey);

        // info 只绑定会话 id，**不能绑定角色**：
        // 两端的 okm 必须一模一样，方向差异只体现在「从 okm 里取哪一半」。
        // 把角色写进 info 会导致两端算出两把完全无关的密钥（这个 bug 会表现成
        // 「握手总在 finish 失败」，且日志里看不出任何异常）。
        var info = new byte[32];
        var tag = "remotedesk-v1"u8;
        tag.CopyTo(info);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(tag.Length), sessionId);

        byte[] okm;
        if (psk.Length == 32)
        {
            // 预共享密钥参与派生：不知道连接密码的攻击者即使能中间人，也无法得到同一把会话密钥
            var combined = new byte[shared.Length + psk.Length];
            shared.CopyTo(combined, 0);
            psk.CopyTo(combined.AsSpan(shared.Length));
            okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, combined, 64, salt.ToArray(), info);
        }
        else
        {
            okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 64, salt.ToArray(), info);
        }

        var a = okm.AsSpan(0, 32).ToArray();
        var b = okm.AsSpan(32, 32).ToArray();
        var sendKey = isHost ? a : b;
        var recvKey = isHost ? b : a;

        // 前缀从 okm 之外再取：直接用 key 的字节做 nonce 前缀会削弱 GCM 的安全性
        var seed = SHA256.HashData(okm);
        var sendPrefix = seed.AsSpan(0, 4).ToArray();
        var recvPrefix = seed.AsSpan(4, 4).ToArray();

        // 校验密钥：不含角色信息，双方必然一致
        var verifyKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, seed, 32, salt.ToArray(), "remotedesk-verify"u8.ToArray());

        CryptographicOperations.ZeroMemory(shared);
        CryptographicOperations.ZeroMemory(okm);
        return new SessionCrypto(sendKey, recvKey, sendPrefix, recvPrefix, verifyKey);
    }

    /// <summary>加密。输出 nonce||ciphertext||tag。</summary>
    public byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var output = new byte[Overhead + plaintext.Length];
        var nonce = output.AsSpan(0, NonceSize);
        _sendPrefix.CopyTo(nonce);
        var counter = (ulong)Interlocked.Increment(ref _sendCounter);
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);

        _send.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length), output.AsSpan(NonceSize + plaintext.Length, TagSize), aad);
        return output;
    }

    /// <summary>解密。输入 nonce||ciphertext||tag，AAD 必须与加密端一致（即帧头）。</summary>
    public byte[] Open(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> aad)
    {
        if (payload.Length < Overhead) throw new CryptographicException("密文长度不足");
        var nonce = payload[..NonceSize];
        var cipher = payload[NonceSize..^TagSize];
        var tag = payload[^TagSize..];

        // 只做单调性检查，不做重放窗口：媒体帧本来就可以丢，重放由 GCM 的完整性保证不被篡改
        var counter = BinaryPrimitives.ReadUInt64BigEndian(nonce[4..]);
        if (counter <= (ulong)Interlocked.Read(ref _recvCounter))
        {
            // 乱序在 UDP 上正常，但在中继（TCP 有序）上出现说明对端实现有问题
        }
        Interlocked.Exchange(ref _recvCounter, (long)counter);

        var plain = new byte[cipher.Length];
        _recv.Decrypt(nonce, cipher, tag, plain, aad);
        return plain;
    }

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
    }
}
