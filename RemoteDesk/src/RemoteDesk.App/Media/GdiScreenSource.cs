using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace RemoteDesk.App.Media;

/// <summary>
/// 屏幕采集。用 GDI BitBlt 而不是 DXGI Desktop Duplication，原因很实际：
///   · Desktop Duplication 在混合显卡笔记本 + 远程会话下经常拿不到帧（返回
///     DXGI_ERROR_UNSUPPORTED），而这些机器恰好是「想被远程」的主力机型
///   · BitBlt 在被最小化的窗口里可能黑屏，但只要桌面可见就能出画面，
///     且不需要独占 GPU、不需要处理 D3D 设备丢失
///   · 代价是 CPU 占用高一些；配合增量分块（只传变化块），实际带宽/CPU 都能接受
///
/// 采集在后台线程跑，得到的 BGRA 缓冲交给编码器按块切 JPEG。
/// DPI：整个过程都在「物理像素」空间，避免 150% 缩放时画面被缩糊。
/// </summary>
public sealed class GdiScreenSource : IScreenSource
{
    /// <summary>采集源名称（日志确认走的是 GDI 还是 DXGI）。</summary>
    public string Name => "GDI BitBlt";

    private IntPtr _screenDc;
    private IntPtr _memDc;
    private IntPtr _bmp;
    private IntPtr _oldObj;
    private int _width;
    private int _height;

    private byte[] _buffer = Array.Empty<byte>();

    public int Width => _width;
    public int Height => _height;

    /// <summary>最近一次采集到的画面（BGRA，top-down，stride = width*4）。调用方不要持有引用。</summary>
    public ReadOnlySpan<byte> Pixels => _buffer.AsSpan(0, _width * _height * 4);

    /// <summary>虚拟桌面左上角（多显示器时可能是负值）。</summary>
    public int OriginX { get; private set; }
    public int OriginY { get; private set; }

    /// <summary>帧内的像素矩形（左上角 + 宽高，帧坐标）。</summary>
    public readonly record struct PxRect(int X, int Y, int Width, int Height);

    /// <summary>
    /// 最近一次采集时光标在帧内的包围盒（左上角 + 宽高，左上角已扣掉热点）；null 表示本帧没有光标。
    ///
    /// 光标**不再画进整帧像素**里。原因很实在：光标一动，它所在的 128×128 块和它离开的
    /// 那两块在差分器眼里整块都"变了"，于是一次鼠标移动要重发 2×16KB 的整块，
    /// 30fps 就把 3Mbps 通道吃满，通道一满又反过来限制光标帧率——越动越卡。
    ///
    /// 现在整帧永远是"干净背景"（不含光标），光标用紧贴它的小贴片单独补发：
    /// 一帧只多 1~2 个 40×40 的 PNG（约 1KB），可以把光标帧率提到 50fps 而不心疼带宽。
    /// </summary>
    public PxRect? CursorRect { get; private set; }

    /// <summary>本帧光标在屏幕坐标下的包围盒（供控制端在本地画光标）。</summary>
    public CursorBox Cursor { get; private set; }
    private IntPtr _cursorHandle;

    /// <summary>
    /// 让进程声明 DPI 感知。不声明的话 Windows 会把 BitBlt 结果按 96 DPI 虚拟化，
    /// 在 4K 屏上采到的是「放大后的模糊画面」。
    /// </summary>
    public static void EnableDpiAwareness()
    {
        try
        {
            // Per-Monitor V2：Win10 1703+
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }

        try { SetProcessDpiAwareness(2); } catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    /// <summary>
    /// 采集整个虚拟桌面（默认行为，多显示器时含所有屏）。
    /// </summary>
    public bool Open()
    {
        return Open(
            GetSystemMetrics(SM_XVIRTUALSCREEN),
            GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN));
    }

    /// <summary>
    /// 只采集虚拟桌面里的一个矩形区域。虚拟屏模式用：把采集锁定到虚拟显示器所在区域，
    /// 物理显示器关闭/黑屏时远程画面仍来自虚拟屏，不会被物理屏的黑块污染。
    /// 坐标为「虚拟桌面坐标」（多显示器时可能为负）。
    /// </summary>
    public bool Open(int x, int y, int width, int height)
    {
        OriginX = x;
        OriginY = y;
        var w = width;
        var h = height;
        if (w <= 0 || h <= 0) return false;

        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero) return false;

        _memDc = CreateCompatibleDC(_screenDc);
        if (_memDc == IntPtr.Zero) return false;

        // 32 位 DIB，top-down：行序与 WPF 的 WriteableBitmap 一致，省一次翻转
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            },
        };

        _bmp = CreateDIBSection(_memDc, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (_bmp == IntPtr.Zero) return false;

        _oldObj = SelectObject(_memDc, _bmp);
        _width = w;
        _height = h;
        _buffer = new byte[w * h * 4];
        _bits = bits;
        return true;
    }

    private IntPtr _bits;

    /// <summary>
    /// 采集一帧「干净背景」（不含光标），并同时记录光标状态。
    ///
    /// 光标从整帧里剥离出去是这套管线的基石：GDI 截图本来就不含光标，
    /// 早期版本用 DrawIconEx 把光标画进 DIB，于是光标每动一下都会污染两个 128×128 块，
    /// 一帧白扔 8~16KB，还把那两个块的基准哈希改掉，之后光标离开又要再赔一次重传。
    /// 现在光标只走小贴片（见 <see cref="CursorRect"/> / RenderCursorInto）。
    ///
    /// <paramref name="needsPixels"/> 为 false 时只更新光标状态、不做 BitBlt 与拷贝：
    /// 光标 50fps 的移动帧只依赖贴片，背景像素一帧都不用碰，这是省 CPU 的关键。
    /// </summary>
    public bool Capture(bool needsPixels = true)
    {
        if (_memDc == IntPtr.Zero) return false;

        if (needsPixels)
        {
            var ok = BitBlt(_memDc, 0, 0, _width, _height, _screenDc, OriginX, OriginY,
                SRCCOPY | CAPTUREBLT);
            if (!ok) return false;

            UpdateCursorState();

            // 三次都是同一个 DIB section，直接拷进托管数组，编码器按块处理
            Marshal.Copy(_bits, _buffer, 0, _buffer.Length);
            return true;
        }

        UpdateCursorState();
        return true;
    }

    /// <summary>只查询光标位置与句柄，不绘制。</summary>
    private void UpdateCursorState()
    {
        CursorRect = null;
        Cursor = default;
        _cursorHandle = IntPtr.Zero;

        try
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (!GetCursorInfo(ref ci) || ci.hCursor == IntPtr.Zero) return;
            if ((ci.flags & CURSOR_SHOWING) == 0) return;

            // GetIconInfo 拿到热点，绘制时用 -xHotspot/-yHotspot 才能对齐光标尖端
            if (!GetIconInfo(ci.hCursor, out var ii)) return;
            try
            {
                // 光标尺寸随 DPI 变化（96 DPI 是 32×32，150% 是 48×48），必须问系统要
                var cw = GetSystemMetrics(SM_CXCURSOR);
                var ch = GetSystemMetrics(SM_CYCURSOR);
                if (cw <= 0) cw = 32;
                if (ch <= 0) ch = 32;
                ii.xHotspot = Math.Clamp(ii.xHotspot, 0, cw);
                ii.yHotspot = Math.Clamp(ii.yHotspot, 0, ch);

                // 一律换算成「帧内坐标」（相对虚拟桌面左上角），控制端才能按画面帧尺寸正确缩放。
                // 若直接发屏幕绝对坐标，多显示器时副屏原点为负/正偏移，光标会整体错位。
                var x = ci.ptScreenPos.X - OriginX - ii.xHotspot;
                var y = ci.ptScreenPos.Y - OriginY - ii.yHotspot;

                var box = new CursorBox(x, y, cw, ch, ci.hCursor, true);

                // 帧外那份（另一块屏）不发光标消息：控制端按帧尺寸缩放时，
                // 帧外坐标会换算到画面外，画不出东西还白耗带宽。
                if (x + cw <= 0 || y + ch <= 0 || x >= _width || y >= _height)
                {
                    Cursor = default;
                    return;
                }

                Cursor = box;
                _cursorHandle = ci.hCursor;
                CursorRect = new PxRect(x, y, cw, ch);
                CursorHotX = ii.xHotspot;
                CursorHotY = ii.yHotspot;
            }
            finally
            {
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            }
        }
        catch
        {
            // 光标探测是增强项，任何失败都不能让整帧采集挂掉
            CursorRect = null;
            Cursor = default;
            _cursorHandle = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 把「当前帧的某个子矩形 + 画上光标」拷进 target（BGRA，stride = areaW*4）。
    ///
    /// 为什么要走一块临时 DIB 而不是直接改托管字节数组：光标带 8 位 alpha 与 AND 掩码，
    /// 正确合成需要和桌面像素做位运算（DrawIconEx 会处理），托管层自己写一遍
    /// 很容易在 32bpp 与 mask 的边界上出错。一次 BitBlt + 一次 DrawIconEx 更稳。
    /// </summary>
    public bool RenderCursorInto(byte[] target, int areaX, int areaY, int areaW, int areaH)
    {
        try { return RenderCursorIntoCore(target, areaX, areaY, areaW, areaH); }
        catch { return false; }
    }

    private bool RenderCursorIntoCore(byte[] target, int areaX, int areaY, int areaW, int areaH)
    {
        if (CursorRect is not { } cr || _cursorHandle == IntPtr.Zero) return false;
        if (areaW <= 0 || areaH <= 0 || target.Length < areaW * areaH * 4) return false;
        if (!EnsurePatchSurface(areaW, areaH)) return false;

        if (!BitBlt(_patchDc, 0, 0, areaW, areaH, _memDc, areaX, areaY, SRCCOPY)) return false;

        // 局部坐标：贴片左上角是 (areaX, areaY)
        DrawIconEx(_patchDc, cr.X - areaX, cr.Y - areaY, _cursorHandle,
            0, 0, 0, IntPtr.Zero, DI_NORMAL);

        // DIB 的行宽是 _patchW*4（表面可能比本帧的 areaW 大，复用是为了不每帧建 GDI 对象），
        // 而目标缓冲的行宽是 areaW*4。必须逐行拷，整块 Marshal.Copy 会把行尾 padding
        // 当成下一行内容，画面会斜切。
        var srcStride = _patchW * 4;
        var dstStride = areaW * 4;
        for (var row = 0; row < areaH; row++)
        {
            Marshal.Copy(IntPtr.Add(_patchBits, row * srcStride), target, row * dstStride, dstStride);
        }
        return true;
    }

    // ---------- 光标贴片的临时画布 ----------

    private IntPtr _patchDc;
    private IntPtr _patchBmp;
    private IntPtr _patchOld;
    private IntPtr _patchBits;
    private int _patchW;
    private int _patchH;

    /// <summary>贴片尺寸每帧都在变（光标在动），按"够用就复用、不够才重建"管理，避免每帧建 GDI 对象。</summary>
    private bool EnsurePatchSurface(int w, int h)
    {
        if (_patchDc != IntPtr.Zero && w <= _patchW && h <= _patchH) return true;

        ReleasePatchSurface();

        _patchDc = CreateCompatibleDC(_screenDc);
        if (_patchDc == IntPtr.Zero) return false;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,   // top-down，与托管缓冲行序一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            },
        };

        _patchBmp = CreateDIBSection(_patchDc, ref bmi, DIB_RGB_COLORS, out _patchBits, IntPtr.Zero, 0);
        if (_patchBmp == IntPtr.Zero) { ReleasePatchSurface(); return false; }

        _patchOld = SelectObject(_patchDc, _patchBmp);
        _patchW = w;
        _patchH = h;
        return true;
    }

    private void ReleasePatchSurface()
    {
        if (_patchDc != IntPtr.Zero)
        {
            if (_patchOld != IntPtr.Zero) SelectObject(_patchDc, _patchOld);
            DeleteDC(_patchDc);
            _patchDc = IntPtr.Zero;
        }
        if (_patchBmp != IntPtr.Zero) { DeleteObject(_patchBmp); _patchBmp = IntPtr.Zero; }
        _patchOld = IntPtr.Zero;
        _patchBits = IntPtr.Zero;
        _patchW = 0;
        _patchH = 0;
    }

    /// <summary>
    /// 光标的廉价快照，只用来判断「光标动没动」。
    /// 一次用户态结构体拷贝，每秒调用 60~80 次也几乎没有成本——
    /// 但它必须存在：画面管线要靠它在光标移动的第一时间抓帧，
    /// 而不是等下一个画面采样周期（那正是「鼠标一跳一跳」的根源）。
    /// </summary>
    public readonly record struct CursorKey(IntPtr Handle, int X, int Y, bool Visible);

    /// <summary>
    /// 光标在「帧内坐标」下的包围盒（相对虚拟桌面左上角，左上角已扣掉热点）。
    /// 与 <see cref="PxRect"/> 坐标基准一致，控制端才能按画面帧尺寸正确缩放定位。
    /// Handle 是系统光标句柄，用来编码 PNG 图标。
    /// </summary>
    public readonly record struct CursorBox(int X, int Y, int Width, int Height, IntPtr Handle, bool Visible);

    /// <summary>当前光标图标的热点（相对精灵左上角，单位为远端像素）。控制端做本地光标预测时据此对齐箭头尖端。</summary>
    public int CursorHotX { get; private set; }
    public int CursorHotY { get; private set; }

    /// <summary>查询当前系统光标状态。位置为屏幕坐标，不做 Origin 换算（只用于比较）。</summary>
    public static CursorKey QueryCursorKey()
    {
        try
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (!GetCursorInfo(ref ci)) return default;
            return new CursorKey(
                ci.hCursor,
                ci.ptScreenPos.X,
                ci.ptScreenPos.Y,
                ci.hCursor != IntPtr.Zero && (ci.flags & CURSOR_SHOWING) != 0);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// 把整屏像素（或其局部）转成可跨线程使用的冻结位图。
    /// 用于锁屏预览这类低频场景；高频路径请用 <see cref="CopyRegion"/>。
    /// </summary>
    public BitmapSource ToBitmap(int x, int y, int w, int h)
    {
        var stride = _width * 4;
        var offset = y * stride + x * 4;
        // byte[] 重载：w, h, dpiX, dpiY, format, palette, pixels, stride
        // 需要「从 byte[] 的 offset 开始」时没有直接重载，所以先切片再构造
        var slice = new byte[w * h * 4];
        Buffer.BlockCopy(_buffer, offset, slice, 0, slice.Length);

        var bmp = BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32,
            null, slice, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// 把帧内某区域整块拷到调用方提供的缓冲（行紧凑，stride = w*4）。
    ///
    /// 存在的理由：采集线程每帧都要把「整屏 + 光标位置」交给 UI 线程，
    /// 而 <see cref="_buffer"/> 下一帧就会被覆写。所以必须**当帧拷走**，
    /// 且拷贝本身要尽量廉价——两帧大小相同的整屏拷贝，比每帧 new 一个 8MB 数组便宜得多。
    /// </summary>
    public void CopyRegion(int x, int y, int w, int h, byte[] target)
    {
        var srcStride = _width * 4;
        var dstStride = w * 4;
        for (var row = 0; row < h; row++)
        {
            Buffer.BlockCopy(_buffer, (y + row) * srcStride + x * 4, target, row * dstStride, dstStride);
        }
    }

    /// <summary>把整帧拷到调用方的缓冲（尺寸必须与 Width*Height*4 一致）。</summary>
    public void CopyAll(byte[] target)
    {
        if (target.Length < _buffer.Length) return;
        Buffer.BlockCopy(_buffer, 0, target, 0, _buffer.Length);
    }

    /// <summary>
    /// 把系统光标句柄编成 PNG（带 alpha），交给控制端做本机合成。
    ///
    /// 为什么不用 System.Drawing.Icon：混合 DPI 下它会把 32×32 的光标按 96DPI 重新采样，
    /// 箭头边缘发虚；而 Icon.Save 出来的.ico 控制端还得再解一次。
    /// 这里直接走「DIB → BitmapSource → PNG」：一次编码 1KB 左右，
    /// 缓存后半秒才重发一次，开销可以忽略。
    ///
    /// 失败返回 null（控制端会退回自己画的箭头），绝不让"传图标"这种增强项影响画面。
    /// </summary>
    public static byte[]? EncodeIconPng(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return null;
        try
        {
            var bmp = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                hIcon, Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            if (bmp is null) return null;

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));

            using var ms = new System.IO.MemoryStream(2048);
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        ReleasePatchSurface();
        if (_memDc != IntPtr.Zero)
        {
            if (_oldObj != IntPtr.Zero) SelectObject(_memDc, _oldObj);
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        if (_bmp != IntPtr.Zero) { DeleteObject(_bmp); _bmp = IntPtr.Zero; }
        if (_screenDc != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, _screenDc); _screenDc = IntPtr.Zero; }
        _buffer = Array.Empty<byte>();
    }

    // ---------- Win32 ----------

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_CXCURSOR = 13;   // 光标宽度（随 DPI 变化）
    private const int SM_CYCURSOR = 14;   // 光标高度
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const int BI_RGB = 0;
    private const int DIB_RGB_COLORS = 0;

    // 光标绘制：GetCursorInfo / DrawIconEx 所需的结构体与常量
    private const int CURSOR_SHOWING = 0x00000001;
    private const uint DI_NORMAL = 0x0003;       // DRAWICONFLAGS: IMAGE | ICON

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(
        IntPtr hdc, int xLeft, int yTop, IntPtr hIcon,
        int cxWidth, int cyWidth, uint istepIfAniCur,
        IntPtr hbrFlickerFreeDraw, uint diFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public uint[] bmiColors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(
        IntPtr hdcDest, int x, int y, int w, int h, IntPtr hdcSrc, int srcX, int srcY, int rop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO bmi, int usage, out IntPtr bits, IntPtr section, int offset);

    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
