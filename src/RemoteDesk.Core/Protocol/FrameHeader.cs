using System.Buffers.Binary;

namespace RemoteDesk.Core.Protocol;

/// <summary>
/// 线协议的固定 16 字节头。
///
/// 布局（全部小端）：
///   0  u8   ver
///   1  u8   type
///   2  u16  flags
///   4  u32  sessionId
///   8  u32  seq
///  12  u16  streamId
///  14  u16  payloadLen
///
/// 头是明文的，因此加解密时把它整体当作 AAD：
/// 任何一位被篡改，解密直接失败，不需要额外做完整性校验。
/// </summary>
public readonly struct FrameHeader
{
    public const int Size = 16;
    public const byte CurrentVersion = 1;

    [Flags]
    public enum HeaderFlags : ushort
    {
        None = 0,
        Encrypted = 1 << 0,
    }

    public byte Version { get; init; }
    public FrameType Type { get; init; }
    public HeaderFlags Flags { get; init; }
    public uint SessionId { get; init; }
    public uint Seq { get; init; }
    public ushort StreamId { get; init; }
    public ushort PayloadLength { get; init; }

    public bool IsEncrypted => (Flags & HeaderFlags.Encrypted) != 0;

    public void Write(Span<byte> dst)
    {
        if (dst.Length < Size) throw new ArgumentException("缓冲区小于帧头长度", nameof(dst));
        dst[0] = Version == 0 ? CurrentVersion : Version;
        dst[1] = (byte)Type;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..], (ushort)Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[8..], Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[12..], StreamId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..], PayloadLength);
    }

    public static FrameHeader Read(ReadOnlySpan<byte> src)
    {
        if (src.Length < Size) throw new ArgumentException("数据不足 16 字节，无法解析帧头", nameof(src));
        return new FrameHeader
        {
            Version = src[0],
            Type = (FrameType)src[1],
            Flags = (HeaderFlags)BinaryPrimitives.ReadUInt16LittleEndian(src[2..]),
            SessionId = BinaryPrimitives.ReadUInt32LittleEndian(src[4..]),
            Seq = BinaryPrimitives.ReadUInt32LittleEndian(src[8..]),
            StreamId = BinaryPrimitives.ReadUInt16LittleEndian(src[12..]),
            PayloadLength = BinaryPrimitives.ReadUInt16LittleEndian(src[14..]),
        };
    }

    public override string ToString()
        => $"{Type} sess={SessionId:x8} seq={Seq} stream={StreamId} len={PayloadLength}{(IsEncrypted ? " enc" : "")}";
}

/// <summary>解析后的完整帧（payload 已解密）。</summary>
public sealed class Frame
{
    public required FrameHeader Header { get; init; }
    public required byte[] Payload { get; init; }
    public FrameType Type => Header.Type;
    public uint Seq => Header.Seq;
    public ushort StreamId => Header.StreamId;
    public uint SessionId => Header.SessionId;
}
