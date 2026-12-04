using System.Buffers.Binary;
using System.Security.Cryptography;
using RemoteDesk.Core.Crypto;

namespace RemoteDesk.Core.Session;

/// <summary>
/// 应用层握手（明文，此时还没有会话密钥）。
///
/// 三步：
///   hello  guest/host → 对端：phase=1, role, nonce, ephPub, signPub, sig, [grant]
///   ack    对端 → 发起方：phase=2, role, nonce, ephPub, sig
///   finish 双方各发一次：phase=3, HMAC(派生密钥, nonceA‖nonceB‖sessionId)
///
/// 身份证明：
///   - 每个端都用长期 ECDSA 私钥对「ephPub‖role‖nonce」签名，对端用已知公钥验签。
///     同账号时公钥来自设备列表，跨账号时被控端公钥来自 authorize 响应（经 TLS 保护）。
///   - finish 的 HMAC 证明双方派生出同一把密钥，防「密钥协商被替换成两把不同的密钥」。
/// </summary>
public static class Handshake
{
    public const byte PhaseHello = 1;
    public const byte PhaseAck = 2;
    public const byte PhaseFinish = 3;

    public const byte RoleHost = 1;
    public const byte RoleGuest = 2;

    public const int NonceSize = 32;
    public const int PointSize = 65;
    public const int SigSize = 64;

    public sealed class Hello
    {
        public byte Role { get; init; }
        public byte[] Nonce { get; init; } = Array.Empty<byte>();
        public byte[] EphPub { get; init; } = Array.Empty<byte>();
        public byte[] SignPub { get; init; } = Array.Empty<byte>();
        public byte[] Signature { get; init; } = Array.Empty<byte>();
        public string? GrantToken { get; init; }

        /// <summary>
        /// 对端在这一帧的帧头里声明的会话 id（不由 payload 携带，parser 填入）。
        /// 它未经认证，只有在 hello 验签通过之后才能拿来用。
        /// </summary>
        public uint PeerSessionId { get; set; }
    }

    public sealed class Ack
    {
        public byte Role { get; init; }
        public byte[] Nonce { get; init; } = Array.Empty<byte>();
        public byte[] EphPub { get; init; } = Array.Empty<byte>();
        public byte[] Signature { get; init; } = Array.Empty<byte>();

        /// <summary>
        /// host 钦定的会话 id。会话 id 会进 HKDF 的 info，两端必须一致，
        /// 而 guest 是先发 hello 的一方、事先无从得知，所以只能由 host 在 ack 里指定。
        /// 这个字段在协议 v1 末尾追加（0 表示旧版本对端没带），不影响旧解析器。
        /// </summary>
        public uint SessionId { get; init; }
    }

    public static byte[] BuildHello(byte role, byte[] nonce, byte[] ephPub, byte[] signPub, byte[] signature, string? grant)
    {
        var grantBytes = grant is null ? Array.Empty<byte>() : System.Text.Encoding.UTF8.GetBytes(grant);
        var buf = new byte[1 + 1 + NonceSize + PointSize + PointSize + SigSize + 2 + grantBytes.Length];
        var span = buf.AsSpan();
        span[0] = PhaseHello;
        span[1] = role;
        nonce.CopyTo(span[2..]);
        ephPub.CopyTo(span[(2 + NonceSize)..]);
        signPub.CopyTo(span[(2 + NonceSize + PointSize)..]);
        signature.CopyTo(span[(2 + NonceSize + PointSize + PointSize)..]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[(2 + NonceSize + PointSize + PointSize + SigSize)..], (ushort)grantBytes.Length);
        grantBytes.CopyTo(span[(4 + NonceSize + PointSize + PointSize + SigSize)..]);
        return buf;
    }

    public static Hello ParseHello(ReadOnlySpan<byte> data)
    {
        const int fixedLen = 2 + NonceSize + PointSize + PointSize + SigSize + 2;
        if (data.Length < fixedLen || data[0] != PhaseHello)
            throw new InvalidDataException("握手 hello 报文格式非法");

        var offset = 2;
        var nonce = data.Slice(offset, NonceSize).ToArray(); offset += NonceSize;
        var eph = data.Slice(offset, PointSize).ToArray(); offset += PointSize;
        var sign = data.Slice(offset, PointSize).ToArray(); offset += PointSize;
        var sig = data.Slice(offset, SigSize).ToArray(); offset += SigSize;
        var grantLen = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]); offset += 2;
        if (data.Length < offset + grantLen) throw new InvalidDataException("握手 hello 的 grant 长度越界");
        var grant = grantLen == 0 ? null : System.Text.Encoding.UTF8.GetString(data.Slice(offset, grantLen));

        return new Hello { Role = data[1], Nonce = nonce, EphPub = eph, SignPub = sign, Signature = sig, GrantToken = grant };
    }

    public static byte[] BuildAck(byte role, byte[] nonce, byte[] ephPub, byte[] signature, uint sessionId = 0)
    {
        var buf = new byte[2 + NonceSize + PointSize + SigSize + 4];
        var span = buf.AsSpan();
        span[0] = PhaseAck;
        span[1] = role;
        nonce.CopyTo(span[2..]);
        ephPub.CopyTo(span[(2 + NonceSize)..]);
        signature.CopyTo(span[(2 + NonceSize + PointSize)..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(2 + NonceSize + PointSize + SigSize)..], sessionId);
        return buf;
    }

    public static Ack ParseAck(ReadOnlySpan<byte> data)
    {
        const int fixedLen = 2 + NonceSize + PointSize + SigSize;
        if (data.Length < fixedLen || data[0] != PhaseAck)
            throw new InvalidDataException("握手 ack 报文格式非法");

        var offset = 2;
        var nonce = data.Slice(offset, NonceSize).ToArray(); offset += NonceSize;
        var eph = data.Slice(offset, PointSize).ToArray(); offset += PointSize;
        var sig = data.Slice(offset, SigSize).ToArray(); offset += SigSize;
        // 会话 id 是后加的字段：老对端长度会短 4 字节，此时按 0 处理（用帧头里的 id）
        var sid = data.Length >= fixedLen + 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..])
            : 0u;
        return new Ack { Role = data[1], Nonce = nonce, EphPub = eph, Signature = sig, SessionId = sid };
    }

    /// <summary>签名的内容：ephPub ‖ role ‖ nonce。role 进签名，防止角色被互换后重放。</summary>
    public static byte[] SigningData(ReadOnlySpan<byte> ephPub, byte role, ReadOnlySpan<byte> nonce)
    {
        var buf = new byte[ephPub.Length + 1 + nonce.Length];
        ephPub.CopyTo(buf);
        buf[ephPub.Length] = role;
        nonce.CopyTo(buf.AsSpan(ephPub.Length + 1));
        return buf;
    }

    public static byte[] BuildFinish(byte[] hmac)
    {
        var buf = new byte[1 + 32];
        buf[0] = PhaseFinish;
        hmac.CopyTo(buf, 1);
        return buf;
    }

    public static byte[] ParseFinish(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || data[0] != PhaseFinish) throw new InvalidDataException("握手 finish 报文格式非法");
        return data.Slice(1, 32).ToArray();
    }

    /// <summary>finish 的 HMAC：把两个 nonce 与会话 id 一起算进去，防止重放到别的会话。</summary>
    public static byte[] ComputeFinishHmac(byte[] sharedSecretSeed, byte[] nonceA, byte[] nonceB, uint sessionId)
    {
        var msg = new byte[nonceA.Length + nonceB.Length + 4];
        nonceA.CopyTo(msg, 0);
        nonceB.CopyTo(msg, nonceA.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(nonceA.Length + nonceB.Length), sessionId);
        return HMACSHA256.HashData(sharedSecretSeed, msg);
    }
}
