namespace RemoteDesk.Core.Media;

/// <summary>
/// 分块差分：把整屏切成 128×128 的块，用 FNV-1a 64 位哈希与上一帧比较，
/// 只返回变化的块。
///
/// 为什么用哈希而不是逐字节比较：1080p 一帧 8 MB，逐字节比较要跑 8M 次分支，
/// 每帧都做会吃掉一个核；FNV-1a 是 8 字节一步的乘法，同样数据量约快 4 倍，
/// 而且哈希还能顺便作为「这帧有没有变」的快速判据（整屏不变时几乎零成本）。
/// </summary>
public sealed class BlockDiffer
{
    private readonly int _blockSize;
    private ulong[] _hashes = Array.Empty<ulong>();
    private int _cols;
    private int _rows;
    private int _width;
    private int _height;

    public BlockDiffer(int blockSize = 128)
    {
        if (blockSize < 16) throw new ArgumentOutOfRangeException(nameof(blockSize));
        _blockSize = blockSize;
    }

    public int BlockSize => _blockSize;
    public int Columns => _cols;
    public int Rows => _rows;
    public bool HasBaseline => _hashes.Length > 0;

    public readonly record struct DirtyRect(int X, int Y, int Width, int Height);

    /// <summary>
    /// 计算脏块。返回的矩形都按实际像素边界裁剪（右/下边缘可能不满一块）。
    /// </summary>
    public List<DirtyRect> Diff(ReadOnlySpan<byte> bgra, int width, int height, bool forceAll = false)
    {
        if (width <= 0 || height <= 0) return new List<DirtyRect>();
        var stride = width * 4;
        if (bgra.Length < stride * height) throw new ArgumentException("像素缓冲区小于 width*height*4", nameof(bgra));

        var cols = (width + _blockSize - 1) / _blockSize;
        var rows = (height + _blockSize - 1) / _blockSize;

        if (cols != _cols || rows != _rows || width != _width || height != _height)
        {
            _cols = cols;
            _rows = rows;
            _width = width;
            _height = height;
            _hashes = new ulong[cols * rows];
            forceAll = true; // 分辨率变了，必须全量重传
        }

        var dirty = new List<DirtyRect>();
        for (var by = 0; by < rows; by++)
        {
            var blockH = Math.Min(_blockSize, height - by * _blockSize);
            for (var bx = 0; bx < cols; bx++)
            {
                var blockW = Math.Min(_blockSize, width - bx * _blockSize);
                var hash = HashBlock(bgra, stride, bx * _blockSize, by * _blockSize, blockW, blockH);
                var index = by * cols + bx;
                if (forceAll || hash != _hashes[index])
                {
                    _hashes[index] = hash;
                    dirty.Add(new DirtyRect(bx * _blockSize, by * _blockSize, blockW, blockH));
                }
            }
        }
        return dirty;
    }

    /// <summary>FNV-1a 64 位。选它是因为实现只有两步、对 8 字节块友好，且不需要随机性。</summary>
    public static ulong HashBlock(ReadOnlySpan<byte> bgra, int stride, int x, int y, int w, int h)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        const int lanes = 4;   // 4 条独立累加链：FNV 是串行依赖，多链能让 CPU 指令级并行

        Span<ulong> hashes = stackalloc ulong[lanes];
        for (var lane = 0; lane < lanes; lane++) hashes[lane] = offset + (ulong)lane;

        for (var row = 0; row < h; row++)
        {
            var line = bgra.Slice((y + row) * stride + x * 4, w * 4);
            var i = 0;
            // 按 8 字节处理，尾部单独收尾；每条链隔 8 字节取一个字，覆盖整行每个字节
            for (; i + lanes * 8 <= line.Length; i += lanes * 8)
            {
                for (var lane = 0; lane < lanes; lane++)
                    hashes[lane] = (hashes[lane] ^ BitConverter.ToUInt64(line.Slice(i + lane * 8, 8))) * prime;
            }
            for (; i + 8 <= line.Length; i += 8)
                hashes[0] = (hashes[0] ^ BitConverter.ToUInt64(line.Slice(i, 8))) * prime;
            for (; i < line.Length; i++)
                hashes[0] = (hashes[0] ^ line[i]) * prime;
        }

        // 合并：乘以不同的奇数次幂打散，任意一条链变化都会改变最终结果
        return Combine(hashes[0], 1) ^ Combine(hashes[1], 2) ^ Combine(hashes[2], 3) ^ Combine(hashes[3], 4);
    }

    private static ulong Combine(ulong hash, int rounds)
    {
        const ulong prime = 1099511628211UL;
        for (var i = 0; i < rounds; i++) hash *= prime;
        return hash;
    }

    /// <summary>把一块从整屏缓冲区里拷出来，供压缩器使用（BGRA）。</summary>
    public static byte[] Crop(ReadOnlySpan<byte> bgra, int stride, int x, int y, int w, int h)
    {
        var output = new byte[w * h * 4];
        for (var row = 0; row < h; row++)
        {
            bgra.Slice((y + row) * stride + x * 4, w * 4)
                .CopyTo(output.AsSpan(row * w * 4));
        }
        return output;
    }

    public void Reset()
    {
        _hashes = Array.Empty<ulong>();
        _cols = 0;
        _rows = 0;
        _width = 0;
        _height = 0;
    }
}
