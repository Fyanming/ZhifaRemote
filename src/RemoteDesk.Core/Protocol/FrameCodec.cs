using System.Buffers.Binary;
using RemoteDesk.Core.Crypto;

namespace RemoteDesk.Core.Protocol;

/// <summary>
/// 帧编解码。
///
/// 一条 WebSocket 消息 = 一个帧；UDP 上一条大帧要分片（见 <see cref="Fragmenter"/>）。
/// 加密时 payload = nonce(12) + ciphertext + tag(16)，AAD 就是那 16 字节头。
/// </summary>
public static class FrameCodec
{
    /// <summary>payloadLen 是 u16，所以密文总长必须 &lt;= 65535。</summary>
    public const int MaxPayload = ushort.MaxValue;

    public static byte[] Build(
        FrameType type,
        uint sessionId,
        uint seq,
        ushort streamId,
        ReadOnlySpan<byte> plaintext,
        SessionCrypto? crypto = null)
    {
        var encrypted = crypto is not null;
        var payloadLen = encrypted ? plaintext.Length + SessionCrypto.Overhead : plaintext.Length;
        if (payloadLen > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(plaintext), $"单帧超过 {MaxPayload} 字节上限（{payloadLen}）");

        var header = new FrameHeader
        {
            Version = FrameHeader.CurrentVersion,
            Type = type,
            Flags = encrypted ? FrameHeader.HeaderFlags.Encrypted : FrameHeader.HeaderFlags.None,
            SessionId = sessionId,
            Seq = seq,
            StreamId = streamId,
            PayloadLength = (ushort)payloadLen,
        };

        var output = new byte[FrameHeader.Size + payloadLen];
        header.Write(output);
        var payloadSpan = output.AsSpan(FrameHeader.Size);

        if (encrypted)
        {
            var sealedBytes = crypto!.Seal(plaintext, output.AsSpan(0, FrameHeader.Size));
            sealedBytes.CopyTo(payloadSpan);
        }
        else
        {
            plaintext.CopyTo(payloadSpan);
        }
        return output;
    }

    public static bool TryParse(ReadOnlySpan<byte> data, SessionCrypto? crypto, out Frame? frame, out string? error)
    {
        frame = null;
        error = null;
        if (data.Length < FrameHeader.Size)
        {
            error = "数据短于帧头";
            return false;
        }

        var header = FrameHeader.Read(data);
        if (header.Version != FrameHeader.CurrentVersion)
        {
            error = $"不支持的协议版本 {header.Version}";
            return false;
        }
        if (data.Length < FrameHeader.Size + header.PayloadLength)
        {
            error = "payload 长度与头不一致";
            return false;
        }

        var payload = data.Slice(FrameHeader.Size, header.PayloadLength);
        byte[] plain;
        if (header.IsEncrypted)
        {
            if (crypto is null)
            {
                error = "收到加密帧但本端尚未建立密钥";
                return false;
            }
            try
            {
                plain = crypto.Open(payload, data[..FrameHeader.Size]);
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                error = "解密失败（密钥不一致或帧头被篡改）: " + ex.Message;
                return false;
            }
        }
        else
        {
            plain = payload.ToArray();
        }

        frame = new Frame { Header = header, Payload = plain };
        return true;
    }

    public static byte[] BuildKeepAlive(uint sessionId, SessionCrypto? crypto)
        => Build(FrameType.KeepAlive, sessionId, 0, 0, ReadOnlySpan<byte>.Empty, crypto);
}
