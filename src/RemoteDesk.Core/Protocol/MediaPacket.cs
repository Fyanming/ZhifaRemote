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

    /// <summary>
    /// 单个 MediaPacket 编码后的明文上限。
    /// 硬上限由 FrameCodec 决定：PayloadLength 是 u16（≤65535），加密再加 28 字节
    /// overhead，明文必须 ≤ 65507。画面管线必须按上限分包——早期误按 200KB 打包，
    /// 每一帧都被 FrameCodec.Build 拒绝（「正在等待对方画面」根因）。
    ///
    /// v1.2.63：60000 → 16384。UDP 通道上每个包要过 Fragmenter 分片 + Reassembler
    /// 重组，丢一个分片整包作废：60KB ≈ 41 个 IP 分片，链路丢包 2% 时整包死亡率
    /// 高达 56%——这是「丢块自愈重发风暴」的放大器（重发包同样碎成 41 片再丢，
    /// 风暴永不收敛），也是 P2P 模式鼠标卡顿的主要推手。16KB ≈ 11 分片，同样
    /// 丢包率下整包死亡率 ~10%。关键帧走中继 TCP（reliable），分包变小只是多几个包。
    ///
    /// v1.2.67：16384 → 4096。实测 LAN P2P 直连仍每 100~200ms 成批丢 4 个包
    /// （丢块自愈日志连刷不止）——16KB 报文要拆 ~11 个 IP 分片，任何一片丢失
    /// 整包作废，Wi-Fi 突发场景尤甚；4KB ≈ 3 个分片，同样链路下整包死亡率
    /// 再降一个数量级。超过 4KB 的单块 JPEG 允许单独成包（数据完整性优先）。
    /// </summary>
    public const int MaxPacketBytes = 4096;

    public int EstimatedSize
    {
        get
        {
            var size = 2 + 4;
            foreach (var b in Blocks) size += 13 + b.Jpeg.Length;
            // 末尾追加画面尺寸（4 字节）。仅当尺寸非 0 时才写，兼容老端。
            if (FrameWidth > 0 || FrameHeight > 0) size += 4;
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
        // 必须放在 timestamp 之后用「剩余长度」判断，才能同时兼容两个方向。
        if (data.Length >= offset + 4)
        {
            result.FrameWidth = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
            result.FrameHeight = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 2)..]);
        }

        packet = result;
        return true;
    }
}
