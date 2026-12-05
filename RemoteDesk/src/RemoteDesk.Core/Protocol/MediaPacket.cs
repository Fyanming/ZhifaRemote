using System.Buffers.Binary;

namespace RemoteDesk.Core.Protocol;

/// <summary>一个脏块：矩形 + JPEG 字节。</summary>
public readonly struct MediaBlock
{
    public ushort X { get; init; }
    public ushort Y { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public byte Quality { get; init; }

    /// <summary>
    /// 显式构造函数：结构体一旦带字段初始化器就必须有显式 ctor（CS8983），
    /// 而且调用方全部用对象初始化器赋值，这里保持无参即可。
    /// </summary>
    public MediaBlock() { }

    public byte[] Jpeg { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// 媒体帧。
///
/// 一帧打包多个脏块而不是「一块一帧」：1080p 全屏滚动时可能有上百个块变化，
/// 一块一帧意味着上百次 WS 消息 + 上百个 16 字节头，开销占比很高。
/// 打成一帧后头部开销可以忽略。
///
/// 布局：
///   u16 blockCount
///   repeat: u16 x, u16 y, u16 w, u16 h, u8 quality, u32 len, bytes[len]
///   u32 timestampMs
/// </summary>
public sealed class MediaPacket
{
    public List<MediaBlock> Blocks { get; } = new();
    public uint TimestampMs { get; set; }

    /// <summary>
    /// 这一帧所属的**完整画面尺寸**。控制端据此一次性建好画布，不能靠脏块边界推——
    /// 首帧全量会被拆成多个包，靠脏块边界会导致画布被反复重建、之前写入的块全丢（花屏）。
    /// 0 表示老端未携带（此时控制端回退到旧的「按脏块扩张」逻辑，保证向下兼容）。
    /// 编码时放在包尾，老端解析会忽略多余字节，因此新旧两端可互通。
    /// </summary>
    public ushort FrameWidth { get; set; }
    public ushort FrameHeight { get; set; }

    /// <summary>同一轮画面发送的包组编号；0 表示旧端未携带。仅用于丢包后的全量自愈。</summary>
    public uint GroupId { get; set; }
    public ushort GroupIndex { get; set; }
    public ushort GroupCount { get; set; }

    /// <summary>
    /// 单个 MediaPacket 编码后的明文上限。
    /// 真正的瓶颈不在中继（中继单帧 256 KiB），而在 FrameCodec 帧头：
    /// PayloadLength 是 u16（≤65535），加密还要再加 28 字节 overhead，
    /// 所以明文必须 ≤ 65535-28 = 65507。留足余量取 60000，避免踩线被拒。
    /// 画面管线必须按这个值分包——早期误按 200KB 打包，导致每一帧都被
    /// FrameCodec.Build 拒绝，对端永远收不到画面（「正在等待对方画面」根因）。
    /// </summary>
    public const int MaxPacketBytes = 60000;

    public int EstimatedSize
    {
        get
        {
            var size = 2 + 4;
            foreach (var b in Blocks) size += 13 + b.Jpeg.Length;
            // 末尾追加画面尺寸（4 字节）。仅当尺寸非 0 时才写，兼容老端。
            if (FrameWidth > 0 || FrameHeight > 0) size += 4;
            // v4.0.0：groupId(4) + index(2) + count(2)，旧端忽略尾部字节。
            if (GroupCount > 0) size += 8;
            return size;
        }
    }

    public byte[] Encode()
    {
        var size = EstimatedSize;
        var buf = new byte[size];
        var span = buf.AsSpan();
        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)Blocks.Count);
        var offset = 2;
        foreach (var b in Blocks)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], b.X);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 2)..], b.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 4)..], b.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 6)..], b.Height);
            span[offset + 8] = b.Quality;
            BinaryPrimitives.WriteUInt32LittleEndian(span[(offset + 9)..], (uint)b.Jpeg.Length);
            b.Jpeg.CopyTo(span[(offset + 13)..]);
            offset += 13 + b.Jpeg.Length;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], TimestampMs);
        offset += 4;
        // 画面尺寸放最后：老端 TryDecode 读到 timestamp 就返回，多余的 4 字节被忽略，
        // 因此新被控端发给老控制端不会破坏解析；老被控端没这 4 字节时新控制端也认得出来。
        if (FrameWidth > 0 || FrameHeight > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], FrameWidth);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 2)..], FrameHeight);
            offset += 4;
        }
        if (GroupCount > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], GroupId);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 4)..], GroupIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 6)..], GroupCount);
        }
        return buf;
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out MediaPacket? packet)
    {
        packet = null;
        if (data.Length < 6) return false;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(data);
        var offset = 2;
        var result = new MediaPacket();

        for (var i = 0; i < count; i++)
        {
            if (data.Length < offset + 13) return false;
            var x = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
            var y = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 2)..]);
            var w = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 4)..]);
            var h = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 6)..]);
            var q = data[offset + 8];
            var len = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 9)..]);
            offset += 13;
            if (len > (uint)(data.Length - offset)) return false;
            result.Blocks.Add(new MediaBlock
            {
                X = x, Y = y, Width = w, Height = h, Quality = q,
                Jpeg = data.Slice(offset, (int)len).ToArray(),
            });
            offset += (int)len;
        }

        if (data.Length < offset + 4) return false;
        result.TimestampMs = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
        offset += 4;

        // 末尾的画面尺寸是后加的、可选：存在就解析，缺失回退为 0（老端发的包）。
        // 用精确剩余长度区分「4 字节尺寸」和「12 字节尺寸+包组」，避免把未来扩展误读。
        var remaining = data.Length - offset;
        if (remaining is 4 or 12)
        {
            result.FrameWidth = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
            result.FrameHeight = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 2)..]);
            offset += 4;
        }

        // 包组信息同样可选；长度必须恰好够 8 字节，避免把未来追加的字段误读成包组。
        if (data.Length == offset + 8)
        {
            result.GroupId = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            result.GroupIndex = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 4)..]);
            result.GroupCount = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 6)..]);
            if (result.GroupIndex >= result.GroupCount) return false;
        }

        packet = result;
        return true;
    }
}
