using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace RemoteDesk.Core.Protocol;

/// <summary>
/// P2P 分片：UDP 单包必须小于路径 MTU（保守取 1200 字节），一帧动辄几十 KB 必须切。
///
/// 分片的是「已经加密好的整帧字节」，不是明文：
/// 这样 AAD（帧头）在两端完全一致，重组后再走一次正常解析即可，
/// 不需要为分片单独设计一套认证逻辑 —— 少一套逻辑就少一类漏洞。
/// </summary>
public static class Fragmenter
{
    /// <summary>单个 UDP 数据报的安全上限（1500 MTU - IP/UDP 头 - 余量）。</summary>
    public const int MaxDatagram = 1200;

    /// <summary>分片头：msgId(4) + idx(2) + total(2)。</summary>
    public const int HeaderSize = 8;

    public const int MaxChunk = MaxDatagram - HeaderSize;

    public static int ChunkCount(int frameLength) => Math.Max(1, (frameLength + MaxChunk - 1) / MaxChunk);

    public static void WriteHeader(Span<byte> dst, uint msgId, ushort idx, ushort total)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst, msgId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[4..], idx);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[6..], total);
    }

    /// <summary>把整帧切成若干数据报。返回的每块都带 8 字节分片头。</summary>
    public static List<byte[]> Split(uint msgId, ReadOnlySpan<byte> frame)
    {
        var count = ChunkCount(frame.Length);
        if (count > ushort.MaxValue) throw new ArgumentException("帧过大，分片数超限", nameof(frame));

        var list = new List<byte[]>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = i * MaxChunk;
            var len = Math.Min(MaxChunk, frame.Length - offset);
            var datagram = new byte[HeaderSize + len];
            WriteHeader(datagram, msgId, (ushort)i, (ushort)count);
            frame.Slice(offset, len).CopyTo(datagram.AsSpan(HeaderSize));
            list.Add(datagram);
        }
        return list;
    }
}

/// <summary>
/// 分片重组。UDP 会乱序、会丢，所以要用「超时丢弃」而不是「等齐」：
/// 一个分片缺失时，整帧直接放弃 —— 媒体帧丢一帧无所谓，卡住等才是最糟的。
/// </summary>
public sealed class Reassembler
{
    private sealed class Entry
    {
        public required int Total;
        public required byte[][] Chunks;
        public required bool[] Got;
        public int Received;
        public long LastTick;
        public int TotalLength;
    }

    private readonly ConcurrentDictionary<uint, Entry> _pending = new();
    private readonly int _timeoutMs;
    private readonly int _maxPending;
    private readonly int _maxFrameBytes;

    public Reassembler(int timeoutMs = 3000, int maxPending = 64, int maxFrameBytes = 512 * 1024)
    {
        _timeoutMs = timeoutMs;
        _maxPending = maxPending;
        _maxFrameBytes = maxFrameBytes;
    }

    public long DroppedFrames { get; private set; }
    public long CompletedFrames { get; private set; }

    /// <summary>喂一个数据报；凑齐时返回整帧字节，否则返回 null。</summary>
    public byte[]? Add(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length <= Fragmenter.HeaderSize) return null;
        var msgId = BinaryPrimitives.ReadUInt32LittleEndian(datagram);
        var idx = BinaryPrimitives.ReadUInt16LittleEndian(datagram[4..]);
        var total = BinaryPrimitives.ReadUInt16LittleEndian(datagram[6..]);
        if (total == 0 || idx >= total) return null;

        Sweep();

        var entry = _pending.GetOrAdd(msgId, _ => new Entry
        {
            Total = total,
            Chunks = new byte[total][],
            Got = new bool[total],
            LastTick = Environment.TickCount64,
        });

        // 分片数与已有记录不一致：说明 msgId 被复用或对端实现有问题，整帧丢弃重来
        if (entry.Total != total)
        {
            _pending.TryRemove(msgId, out _);
            return null;
        }

        lock (entry)
        {
            if (entry.Got[idx]) return null;
            var body = datagram[Fragmenter.HeaderSize..].ToArray();
            entry.Chunks[idx] = body;
            entry.Got[idx] = true;
            entry.Received++;
            entry.TotalLength += body.Length;
            entry.LastTick = Environment.TickCount64;

            if (entry.TotalLength > _maxFrameBytes)
            {
                _pending.TryRemove(msgId, out _);
                DroppedFrames++;
                return null;
            }
            if (entry.Received < entry.Total) return null;

            var frame = new byte[entry.TotalLength];
            var offset = 0;
            for (var i = 0; i < total; i++)
            {
                var chunk = entry.Chunks[i];
                Buffer.BlockCopy(chunk, 0, frame, offset, chunk.Length);
                offset += chunk.Length;
            }
            _pending.TryRemove(msgId, out _);
            CompletedFrames++;
            return frame;
        }
    }

    private void Sweep()
    {
        if (_pending.Count <= _maxPending) return;
        var now = Environment.TickCount64;
        foreach (var kv in _pending)
        {
            if (now - kv.Value.LastTick > _timeoutMs && _pending.TryRemove(kv.Key, out _))
                DroppedFrames++;
        }
    }

    public void Clear() => _pending.Clear();
}
