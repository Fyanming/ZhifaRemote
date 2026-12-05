using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace RemoteDesk.App.Media;

/// <summary>
/// 文件传输协议（跑在 FrameType.File 上，streamId 区分传输实例）。
///
/// 设计成「请求-响应 + 分块数据」而不是「开一个 TCP」：
/// 中继只转发 WS 帧，没有流的概念；自己在这一层做定长分块，
/// 才能保证单帧不超过中继上限，也才能在弱网下只重传坏块。
///
/// 载荷布局（首字节为子类型）：
///   0x01 List    : utf8 path                      → 0x81 ListResult
///   0x02 Get     : utf8 path                      → 0x82 Meta, 0x03 Chunks..., 0x84 Done
///   0x03 Chunk   : u32 offset, bytes              ← 数据
///   0x04 Put     : utf8 path, u64 size            → 0x85 Ready
///   0x05 MkDir   : utf8 path                      → 0x86 Ok
///   0x06 Delete  : utf8 path                      → 0x86 Ok
///   0x81 ListResult : u16 count, repeat(u8 type, utf8 name, u64 size, i64 mtimeMs)
///   0x82 Meta    : u64 size, u32 chunkSize
///   0x84 Done    : (空)
///   0x85 Ready   : (空)
///   0x86 Ok      : u8 ok
///   0xFF Error   : utf8 message
/// </summary>
public static class FileProtocol
{
    public const byte List = 0x01;
    public const byte Get = 0x02;
    public const byte Chunk = 0x03;
    public const byte Put = 0x04;
    public const byte MkDir = 0x05;
    public const byte Delete = 0x06;

    public const byte ListResult = 0x81;
    public const byte Meta = 0x82;
    public const byte Done = 0x84;
    public const byte Ready = 0x85;
    public const byte Ok = 0x86;
    public const byte Error = 0xFF;

    /// <summary>单块大小：64 KiB。中继单帧 256 KiB，留足头部与加密开销。</summary>
    public const int ChunkSize = 64 * 1024;

    public enum EntryKind : byte
    {
        File = 0,
        Directory = 1,
    }

    public sealed record Entry(EntryKind Kind, string Name, long Size, long ModifiedMs);

    // ---------- 编码 ----------

    private static byte[] WithPath(byte kind, string path)
    {
        var body = Encoding.UTF8.GetBytes(path ?? "");
        var buf = new byte[1 + body.Length];
        buf[0] = kind;
        body.CopyTo(buf, 1);
        return buf;
    }

    public static byte[] BuildList(string path) => WithPath(List, path);
    public static byte[] BuildGet(string path) => WithPath(Get, path);
    public static byte[] BuildMkDir(string path) => WithPath(MkDir, path);
    public static byte[] BuildDelete(string path) => WithPath(Delete, path);

    public static byte[] BuildPut(string path, long size)
    {
        var body = Encoding.UTF8.GetBytes(path ?? "");
        var buf = new byte[1 + body.Length + 8];
        buf[0] = Put;
        body.CopyTo(buf, 1);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(1 + body.Length), size);
        return buf;
    }

    public static byte[] BuildChunk(long offset, ReadOnlySpan<byte> data)
    {
        var buf = new byte[1 + 8 + data.Length];
        buf[0] = Chunk;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(1), offset);
        data.CopyTo(buf.AsSpan(9));
        return buf;
    }

    public static byte[] BuildMeta(long size)
    {
        var buf = new byte[13];
        buf[0] = Meta;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(1), size);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(9), ChunkSize);
        return buf;
    }

    public static byte[] BuildDone() => new[] { Done };
    public static byte[] BuildReady() => new[] { Ready };
    public static byte[] BuildOk(bool ok) => new[] { Ok, (byte)(ok ? 1 : 0) };

    public static byte[] BuildError(string message)
    {
        var body = Encoding.UTF8.GetBytes(message ?? "未知错误");
        var buf = new byte[1 + body.Length];
        buf[0] = Error;
        body.CopyTo(buf, 1);
        return buf;
    }

    public static byte[] BuildListResult(IReadOnlyList<Entry> entries)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(ListResult);
        var count = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(count, (ushort)Math.Min(entries.Count, ushort.MaxValue));
        ms.Write(count);

        foreach (var e in entries.Take(ushort.MaxValue))
        {
            ms.WriteByte((byte)e.Kind);
            var name = Encoding.UTF8.GetBytes(e.Name);
            var len = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(len, (ushort)Math.Min(name.Length, ushort.MaxValue));
            ms.Write(len);
            ms.Write(name, 0, Math.Min(name.Length, ushort.MaxValue));

            var size = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(size, e.Size);
            ms.Write(size);

            var mtime = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(mtime, e.ModifiedMs);
            ms.Write(mtime);
        }

        return ms.ToArray();
    }

    // ---------- 解码 ----------

    public static bool TryParseListResult(byte[] payload, out List<Entry> entries)
    {
        entries = new List<Entry>();
        if (payload.Length < 3 || payload[0] != ListResult) return false;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(1));
        var i = 3;

        for (var n = 0; n < count; n++)
        {
            if (i + 3 > payload.Length) return false;
            var kind = (EntryKind)payload[i];
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(i + 1));
            i += 3;
            if (i + nameLen + 16 > payload.Length) return false;

            var name = Encoding.UTF8.GetString(payload, i, nameLen);
            i += nameLen;
            var size = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(i));
            var mtime = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(i + 8));
            i += 16;

            entries.Add(new Entry(kind, name, size, mtime));
        }

        // 目录在前、同类按名称排序：和资源管理器一致，用户不用重新建立心智
        entries.Sort((a, b) =>
        {
            if (a.Kind != b.Kind) return a.Kind == EntryKind.Directory ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return true;
    }

    public static bool TryParseMeta(byte[] payload, out long size, out int chunkSize)
    {
        size = 0;
        chunkSize = ChunkSize;
        if (payload.Length < 13 || payload[0] != Meta) return false;
        size = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(1));
        chunkSize = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(9));
        return chunkSize > 0;
    }

    /// <summary>
    /// 解出分块偏移。返回的是副本而不是 span：调用方通常要跨 await 使用，
    /// span 无法捕获，返回副本反而少一个坑（64 KiB 的拷贝成本可以忽略）。
    /// </summary>
    public static bool TryParseChunk(byte[] payload, out long offset, out byte[] data)
    {
        offset = 0;
        data = Array.Empty<byte>();
        if (payload.Length < 9 || payload[0] != Chunk) return false;
        offset = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(1));
        data = payload.AsSpan(9).ToArray();
        return true;
    }

    public static string? ParseText(byte[] payload)
        => payload.Length > 1 ? Encoding.UTF8.GetString(payload, 1, payload.Length - 1) : null;
}
