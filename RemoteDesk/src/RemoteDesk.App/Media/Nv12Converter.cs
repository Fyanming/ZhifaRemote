namespace RemoteDesk.App.Media;

/// <summary>
/// BGRA（WPF 抓屏源 / Desktop Duplication 的统一格式）→ NV12（Media Foundation 编码器输入）。
///
/// 为什么自己转而不是用 D3D11 VideoProcessor：
///   · VideoProcessor 需要 BGRA 纹理上传 + 输出 NV12 纹理，被控端（Intel Broadwell）
///     的 NV12 staging/纹理路径现场已踩过坑（NullReference / AccessViolation）；
///   · CPU 转换是纯内存操作，行为确定，所有机器一致；2.5K 用多线程约 4~8ms，
///     配合硬编仍然比 JPEG 分块编码省。
///
/// 色彩：BT.601 有限范围（16~235），这是 MF H.264 编码器未显式声明矩阵时的默认约定；
/// 换成 full-range 会让远端画面发灰/过曝。
/// </summary>
public static class Nv12Converter
{
    /// <summary>编码尺寸向下取偶：NV12 的色度平面按 2×2 取样，奇数尺寸会被编码器拒绝。</summary>
    public static int EvenDown(int value) => Math.Max(2, value & ~1);

    /// <summary>
    /// 转一帧。<paramref name="dst"/> 长度必须是 <c>outW * outH * 3 / 2</c>。
    /// 源可以是任意 stride（≥ outW*4）。
    /// </summary>
    public static unsafe void Convert(ReadOnlySpan<byte> bgra, int stride, byte[] dst, int outW, int outH)
    {
        if (outW <= 0 || outH <= 0) return;
        if (dst.Length < outW * outH * 3 / 2) throw new ArgumentException("NV12 目标缓冲过小", nameof(dst));

        fixed (byte* src = bgra)
        fixed (byte* d = dst)
        {
            // 固定指针不能进 lambda：先转成 IntPtr，再在并行体里还原成指针
            var srcBase = (IntPtr)src;
            var dstBase = (IntPtr)d;
            var uvBase = outW * outH;
            var halfH = outH / 2;
            var halfW = outW / 2;

            // 每轮处理 2 行 Y + 1 行 UV，正好对应 NV12 的 2×2 取样单元
            Parallel.For(0, halfH, y2 =>
            {
                var row0 = (byte*)srcBase + (long)(y2 * 2) * stride;
                var row1 = row0 + stride;
                var yDst0 = (byte*)dstBase + (long)(y2 * 2) * outW;
                var yDst1 = yDst0 + outW;
                // NV12 的 UV 平面是**交错**的：每个色度行是 U0 V0 U1 V1 …
                // （不是 I420 的「整块 U 平面 + 整块 V 平面」）。
                // 早期写成 U 一行、V 下一行，既画错了颜色，又越界写坏堆——
                // 表现是之后读解码缓冲时随机 0xc0000005。
                var uvDst = (byte*)dstBase + uvBase + (long)y2 * outW;

                for (var x2 = 0; x2 < halfW; x2++)
                {
                    var x0 = x2 * 2;
                    var p0 = row0 + x0 * 4;
                    var p1 = p0 + 4;
                    var p2 = row1 + x0 * 4;
                    var p3 = p2 + 4;

                    // BGRA
                    int b0 = p0[0], g0 = p0[1], r0 = p0[2];
                    int b1 = p1[0], g1 = p1[1], r1 = p1[2];
                    int b2 = p2[0], g2 = p2[1], r2 = p2[2];
                    int b3 = p3[0], g3 = p3[1], r3 = p3[2];

                    yDst0[x0] = Y(r0, g0, b0);
                    yDst0[x0 + 1] = Y(r1, g1, b1);
                    yDst1[x0] = Y(r2, g2, b2);
                    yDst1[x0 + 1] = Y(r3, g3, b3);

                    var r = (r0 + r1 + r2 + r3 + 2) >> 2;
                    var g = (g0 + g1 + g2 + g3 + 2) >> 2;
                    var b = (b0 + b1 + b2 + b3 + 2) >> 2;
                    uvDst[x0] = U(r, g, b);
                    uvDst[x0 + 1] = V(r, g, b);
                }
            });
        }
    }

    /// <summary>BT.601 有限范围 Y：16 + (65.481R + 128.553G + 24.966B)/255，用整数近似。</summary>
    private static byte Y(int r, int g, int b)
    {
        var v = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
        return (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
    }

    private static byte U(int r, int g, int b)
    {
        var v = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
        return (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
    }

    private static byte V(int r, int g, int b)
    {
        var v = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
        return (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
    }

    /// <summary>
    /// NV12 → BGRA（控制端解码后显示用）。
    /// <paramref name="src"/> 是紧密排列的 NV12（stride = width）；
    /// <paramref name="dst"/> 长度至少 <c>width*height*4</c>，输出 stride = width*4。
    /// </summary>
    public static unsafe void ToBgra(ReadOnlySpan<byte> src, byte[] dst, int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        var need = width * height * 4;
        if (dst.Length < need) throw new ArgumentException("BGRA 目标缓冲过小", nameof(dst));

        fixed (byte* s = src)
        fixed (byte* d = dst)
        {
            var srcBase = (IntPtr)s;
            var dstBase = (IntPtr)d;

            Parallel.For(0, height, y =>
            {
                var yRow = (byte*)srcBase + (long)y * width;
                var uvRow = (byte*)srcBase + (long)width * height + (long)(y / 2) * width;
                var outRow = (byte*)dstBase + (long)y * width * 4;

                for (var x = 0; x < width; x++)
                {
                    var c = yRow[x] - 16;
                    var d0 = uvRow[(x & ~1)] - 128;
                    var e = uvRow[(x & ~1) + 1] - 128;

                    var r = (298 * c + 409 * e + 128) >> 8;
                    var g = (298 * c - 100 * d0 - 208 * e + 128) >> 8;
                    var b = (298 * c + 516 * d0 + 128) >> 8;

                    var o = outRow + x * 4;
                    o[0] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                    o[1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                    o[2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                    o[3] = 255;
                }
            });
        }
    }
}
