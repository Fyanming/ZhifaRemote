using System.Buffers.Binary;

namespace RemoteDesk.Core.Protocol;

/// <summary>视频编码格式。数值写进线协议，只往后加。</summary>
public enum VideoCodec : byte
{
    H264 = 0,
    Hevc = 1,
}

/// <summary>重组完成的一整帧视频。</summary>
public sealed class VideoFrame
{
    public required VideoCodec Codec { get; init; }
    public required uint FrameId { get; init; }
    public required bool Keyframe { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required uint TimestampMs { get; init; }

    /// <summary>编码后的码流（H.264/HEVC Annex B，含起始码）。</summary>
    public required byte[] Data { get; init; }
}

/// <summary>
/// 一个视频帧的应用层分片（type = <see cref="FrameType.Video"/> 的 payload）。
///
/// 为什么在应用层再分一次片：FrameCodec 的 PayloadLength 是 u16，
/// 加密后整帧必须 ≤ 65535；一个 2.5K 的 H.264 关键帧常见 100~400KB，
/// 必须切成多个 ≤60000 的消息。UDP 通道自己的 <see cref="Fragmenter"/>
/// 只负责把「已加密的整帧」压到 1200 字节，管不了这一层。
///
/// 布局（小端）：
///   u8  version
///   u8  codec
///   u8  flags        bit0 = 关键帧
///   u8  reserved
///   u32 frameId
///   u16 width
///   u16 height
///   u32 timestampMs
///   u16 fragIndex
///   u16 fragCount
///   bytes[payload]
/// </summary>
public sealed class VideoPacket
{
    public const int HeaderSize = 20;
    public const int MaxFragmentBytes = 60000;

    /// <summary>单个分片载荷上限（给加密 AAD 留出与 MediaPacket 相同的余量）。</summary>
    public const int MaxFragmentPayload = MaxFragmentBytes - HeaderSize;

    /// <summary>
    /// 把一个编码帧切成可发送的分片列表。
    /// </summary>
    public static List<byte[]> Split(
        VideoCodec codec, bool keyframe, uint frameId, int width, int height, uint timestampMs,
        ReadOnlySpan<byte> data)
    {
        var count = Math.Max(1, (data.Length + MaxFragmentPayload - 1) / MaxFragmentPayload);
        if (count > ushort.MaxValue) throw new ArgumentException("视频帧过大，分片数超限", nameof(data));

        var list = new List<byte[]>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = i * MaxFragmentPayload;
            var len = Math.Min(MaxFragmentPayload, data.Length - offset);
            var buf = new byte[HeaderSize + len];
            var span = buf.AsSpan();
            span[0] = 1;
            span[1] = (byte)codec;
            span[2] = keyframe ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], frameId);
            BinaryPrimitives.WriteUInt16LittleEndian(span[8..], (ushort)Math.Clamp(width, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span[10..], (ushort)Math.Clamp(height, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt32LittleEndian(span[12..], timestampMs);
            BinaryPrimitives.WriteUInt16LittleEndian(span[16..], (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(span[18..], (ushort)count);
            data.Slice(offset, len).CopyTo(span[HeaderSize..]);
            list.Add(buf);
        }
        return list;
    }

    public static bool TryParse(ReadOnlySpan<byte> payload, out VideoFragment fragment)
    {
        fragment = default;
        if (payload.Length < HeaderSize || payload[0] != 1) return false;

        var codec = (VideoCodec)payload[1];
        if (codec != VideoCodec.H264 && codec != VideoCodec.Hevc) return false;

        var width = BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(payload[10..]);
        var index = BinaryPrimitives.ReadUInt16LittleEndian(payload[16..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload[18..]);
        if (count == 0 || index >= count) return false;

        fragment = new VideoFragment
        {
            Codec = codec,
            Keyframe = (payload[2] & 1) != 0,
            FrameId = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]),
            Width = width,
            Height = height,
            TimestampMs = BinaryPrimitives.ReadUInt32LittleEndian(payload[12..]),
            Index = index,
            Count = count,
            Data = payload[HeaderSize..].ToArray(),
        };
        return true;
    }
}

public struct VideoFragment
{
    public VideoCodec Codec;
    public bool Keyframe;
    public uint FrameId;
    public int Width;
    public int Height;
    public uint TimestampMs;
    public ushort Index;
    public ushort Count;
    public byte[] Data;
}

/// <summary>
/// 视频帧重组。
///
/// 策略与媒体脏块完全不同：视频帧有严格的解码依赖（P 帧依赖前面的帧），
/// 缺片、乱序都不允许「凑合拼」，只能整帧丢弃并让对端尽快给一个关键帧。
/// 因此这里只保留「最新一个未完成帧」，新帧号一到就把旧的扔掉——
/// 排队等旧帧只会让画面延迟越积越大。
///
/// 线程模型：由 RemoteSession 的单线程接收泵调用，无需加锁。
/// </summary>
public sealed class VideoFrameAssembler
{
    private sealed class Entry
    {
        public required VideoFragment First;
        public required byte[][] Parts;
        public required bool[] Got;
        public int Received;
        public long LastTick;
    }

    private Entry? _current;
    private uint _lastCompletedId;
    private bool _hasCompleted;

    public long DroppedFrames { get; private set; }
    public long CompletedFrames { get; private set; }

    /// <summary>当前未完成帧的停留超时（超过就丢弃并报告跳号）。</summary>
    public int TimeoutMs { get; init; } = 400;

    /// <summary>
    /// 喂一个分片。凑齐返回完整帧；否则返回 null。
    /// <paramref name="gap"/> 表示检测到帧号跳号（丢了一帧或一帧没凑齐），
    /// 调用方据此请求关键帧。
    /// </summary>
    public VideoFrame? Add(ReadOnlySpan<byte> payload, out bool gap)
    {
        gap = false;
        if (!VideoPacket.TryParse(payload, out var frag)) return null;

        // 已经完整收过的帧（或更旧的帧）迟到：直接丢，不能重新组装出来
        // 交给解码器——H.264 参考链是单向的，旧帧只会把画面拉回去。
        if (_current is null && _hasCompleted && !IsNewer(frag.FrameId, _lastCompletedId)) return null;

        if (_current is not null && frag.FrameId != _current.First.FrameId)
        {
            var newer = IsNewer(frag.FrameId, _current.First.FrameId);
            if (!newer) return null; // 迟到的旧帧分片：丢

            // 换帧：旧帧没凑齐，算丢帧
            _current = null;
            DroppedFrames++;
            gap = true;
        }

        if (_current is null)
        {
            // 帧号必须连续；不连续说明前面的帧丢了（UDP 分片丢失或发送端跳帧）
            if (_hasCompleted && frag.FrameId != _lastCompletedId + 1 && frag.FrameId != _lastCompletedId)
                gap = true;

            _current = new Entry
            {
                First = frag,
                Parts = new byte[frag.Count][],
                Got = new bool[frag.Count],
                LastTick = Environment.TickCount64,
            };
        }

        var cur = _current;
        if (cur.First.Count != frag.Count) { _current = null; return null; }

        // 第一个分片携带的元数据视为权威（同一个 frameId 理论上完全一致）
        if (frag.Index == 0) cur.First = frag;

        if (cur.Got[frag.Index]) return null;
        cur.Got[frag.Index] = true;
        cur.Parts[frag.Index] = frag.Data;
        cur.Received++;
        cur.LastTick = Environment.TickCount64;

        if (cur.Received < cur.First.Count) return null;

        var total = 0;
        foreach (var p in cur.Parts) total += p.Length;
        var data = new byte[total];
        var offset = 0;
        foreach (var p in cur.Parts)
        {
            Buffer.BlockCopy(p, 0, data, offset, p.Length);
            offset += p.Length;
        }

        var frame = new VideoFrame
        {
            Codec = cur.First.Codec,
            FrameId = cur.First.FrameId,
            Keyframe = cur.First.Keyframe,
            Width = cur.First.Width,
            Height = cur.First.Height,
            TimestampMs = cur.First.TimestampMs,
            Data = data,
        };

        _current = null;
        _hasCompleted = true;
        _lastCompletedId = frame.FrameId;
        CompletedFrames++;
        return frame;
    }

    /// <summary>清理停留过久的未完成帧（接收泵每帧调用一次即可）。</summary>
    public bool Sweep()
    {
        if (_current is null) return false;
        if (Environment.TickCount64 - _current.LastTick <= TimeoutMs) return false;
        _current = null;
        DroppedFrames++;
        return true;
    }

    public void Reset()
    {
        _current = null;
        _hasCompleted = false;
        _lastCompletedId = 0;
    }

    private static bool IsNewer(uint a, uint b) => a != b && unchecked(a - b) < 0x8000_0000;
}
