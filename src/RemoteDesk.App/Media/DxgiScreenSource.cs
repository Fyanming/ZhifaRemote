using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Linq;
using RemoteDesk.App.Services;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace RemoteDesk.App.Media;

/// <summary>
/// Desktop Duplication API（DXGI）抓屏源（v1.2.40）。
///
/// 与 GDI BitBlt 的本质区别：帧直接从 DWM 的桌面纹理复制，走 GPU，
///   · 硬件加速窗口 / 全屏独占游戏 / 视频Overlay 都能抓到（BitBlt 会黑屏）
///   · CPU 占用低很多（没有 BitBlt + Marshal.Copy 的整屏 CPU 搬运压力）
///   · 天然带脏矩形元数据（本实现暂不用，管线仍走 BlockDiffer 以保持契约一致）
///
/// 已在目标服务器实测可行：Adapter 0 / Output 0（Intel HD 6000，DISPLAY34，1920×1080）
/// DuplicateOutput 成功、AcquireNextFrame hr=0、Map 成功、rowPitch=7680、像素正确。
///
/// 设计取舍：
///   · 光标仍走 GDI GetCursorInfo（DXGI 复制的桌面纹理本就不含光标，与整套
///     「控制端本机合成光标」架构天然契合）。内部组合一个 GdiScreenSource，
///     只用它更新光标状态（Capture(false) 不碰 BitBlt，零像素开销）。
///   · 不支持「只抓虚拟桌面里任意矩形」——DXGI 一次只能复制一个 output 的整屏。
///     虚拟屏模式由 AutoScreenSource 回退到 GDI。
///   · 任何 DXGI 失败都返回 false，由上层 AutoScreenSource 回退 GDI，绝不吞掉画面。
/// </summary>
public sealed class DxgiScreenSource : IScreenSource
{
    /// <summary>采集源名称（日志确认走的是 GDI 还是 DXGI）。</summary>
    public string Name => "DXGI Desktop Duplication";

    // DXGI_ERROR_WAIT_TIMEOUT：没有新帧（桌面静止）。这是正常情况，不是失败。
    //
    // v1.2.46 修正：旧值是 0x80070102（那是 Win32 ERROR_TIMEOUT 的编码，不是 DXGI 的）。
    // 真实 DXGI_ERROR_WAIT_TIMEOUT = 0x887A0027，于是「桌面静止」被当成「采集失败」：
    // 静止桌面每隔 60ms 返回一次失败，画面管线从不发帧——现场就是连上了但 HUD 一直
    // 0fps，一动窗口立刻恢复。这个错值把「正常静止」永久判成故障，是本版最关键的一处修复。
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);

    // DXGI_ERROR_ACCESS_LOST (0x887A0026)：Desktop Duplication 会话因显示拓扑变化
    // （设主屏、关物理屏的隐私屏开关、分辨率切换、驱动重置）而失效。
    // v1.2.66：这是可立即恢复的错误——重建 DuplicateOutput 即可，不再等上层 30 连败。
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);

    private Factory1? _factory;
    private Adapter1? _adapter;
    private Device? _device;
    private OutputDuplication? _dup;
    private Texture2D? _staging;
    // v1.2.66：保存当前 output 的 Output1 引用，ACCESS_LOST 平滑重建时用它
    // 重新 DuplicateOutput（分辨率没变就只换 duplication 会话，无缝恢复）。
    private Output1? _output1;

    /// <summary>上次平滑重建尝试时刻（TickCount64），节流 800ms 防拓扑重排风暴。</summary>
    private long _lastReopenAt;

    /// <summary>光标状态复用已验证的 GDI 逻辑（热点、DPI、帧内坐标换算）。</summary>
    private readonly GdiScreenSource _cursor = new();

    private byte[] _buffer = Array.Empty<byte>();
    private int _width;
    private int _height;

    public int Width => _width;
    public int Height => _height;
    public int OriginX { get; private set; }
    public int OriginY { get; private set; }

    /// <summary>最近一帧画面（BGRA，top-down，stride = Width*4）。</summary>
    public ReadOnlySpan<byte> Pixels => _buffer.AsSpan(0, _width * _height * 4);

    public GdiScreenSource.CursorBox Cursor => _cursor.Cursor;
    public int CursorHotX => _cursor.CursorHotX;
    public int CursorHotY => _cursor.CursorHotY;

    /// <summary>是否真的拿到过至少一帧桌面像素（诊断/首帧预填充用）。</summary>
    public bool HasFrame { get; private set; }

    /// <summary>最近一次 AcquireNextFrame 的 HRESULT（诊断 0fps 用；0 表示成功）。</summary>
    public int LastAcquireHr { get; private set; }

    /// <summary>连续真实失败次数（WAIT_TIMEOUT 不算失败）。</summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>
    /// 采集整个虚拟桌面：DXGI 下等价为「主显示器整屏」（第一个挂了 output 的适配器）。
    /// 目标服务器只有一块有效输出，因此与虚拟桌面完全一致。
    /// </summary>
    public bool Open()
    {
        Reset();
        try
        {
            _factory = new Factory1();

            // v1.2.57：不再盲取「第一块适配器的第一个输出」。装了隐私屏虚拟显示器后，
            // 输出枚举顺序不再保证 output0 = 用户正在看的主屏——抓错输出就是「连上了、
            // 注入也生效，但画面永远 dirty=0」（采集区域是一块静态输出，真实桌面在
            // 另一块输出上），用户看到的就是"时好时坏"。主屏在桌面坐标里恒以 (0,0)
            // 为左上角（克隆屏共享同一 bounds，抓哪块都一样），按这个标准挑输出，
            // 主屏候选排最前，其余按枚举顺序兜底。
            var candidates = new List<(int Adapter, int Output, int Width, int Height,
                                       int Left, int Top, bool Primary)>();
            for (var a = 0; a < _factory.GetAdapterCount(); a++)
            {
                try
                {
                    using var adapter = _factory.GetAdapter1(a);
                    var count = adapter.GetOutputCount();
                    for (var o = 0; o < count; o++)
                    {
                        try
                        {
                            using var output = adapter.GetOutput(o);
                            var desc = output.Description;
                            var w = desc.DesktopBounds.Right - desc.DesktopBounds.Left;
                            var h = desc.DesktopBounds.Bottom - desc.DesktopBounds.Top;
                            if (w <= 0 || h <= 0) continue;
                            var l = desc.DesktopBounds.Left;
                            var t = desc.DesktopBounds.Top;
                            var primary = l <= 0 && t <= 0 && desc.DesktopBounds.Right > 0
                                          && desc.DesktopBounds.Bottom > 0;
                            candidates.Add((a, o, w, h, l, t, primary));
                        }
                        catch { /* 单个输出枚举失败，跳过 */ }
                    }
                }
                catch { /* 适配器枚举失败，跳过 */ }
            }

            foreach (var c in candidates.OrderByDescending(x => x.Primary))
            {
                Adapter1? adapter = null;
                Device? device = null;
                try
                {
                    adapter = _factory.GetAdapter1(c.Adapter);
                    using var output = adapter.GetOutput(c.Output);

                    // 用「同一块 adapter」创建 D3D11 设备——跨适配器 DuplicateOutput 会失败。
                    device = new Device(adapter, DeviceCreationFlags.BgraSupport);
                    var output1 = output.QueryInterface<Output1>();
                    var dup = output1.DuplicateOutput(device);

                    // 全部初始化成功才提交给字段，避免半成品状态。
                    _adapter = adapter;
                    _device = device;
                    _dup = dup;
                    _output1 = output1; // v1.2.66：ACCESS_LOST 平滑重建需要它
                    _width = c.Width;
                    _height = c.Height;
                    OriginX = c.Left;
                    OriginY = c.Top;
                    _buffer = new byte[c.Width * c.Height * 4];

                    _staging = new Texture2D(device, new Texture2DDescription
                    {
                        Width = c.Width,
                        Height = c.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CpuAccessFlags = CpuAccessFlags.Read,
                        OptionFlags = ResourceOptionFlags.None,
                    });

                    // 光标源开到与 DXGI 完全相同的帧区域，帧内坐标换算才一致。
                    // Capture(false) 不 BitBlt，多出的 DIB 只是内存，不增加每帧开销。
                    if (!_cursor.Open(OriginX, OriginY, _width, _height))
                    {
                        Reset();
                        continue; // 这个输出连不上光标源，换下一个候选
                    }

                    // 预热：拿到第一帧真实像素，避免首帧发出全黑全量帧。
                    for (var i = 0; i < 10; i++)
                        if (TryAcquireFrame()) break;

                    // 静止桌面不会产生新帧（Acquire 一直是 TIMEOUT），此时托管缓冲还是全 0。
                    // 直接发出去就是「连上了但一片黑，直到用户动窗口」。这里用一次 GDI 抓屏
                    // 把初始画面填上；后续只要桌面变化，DXGI 会自然接管（GPU 路径不受影响）。
                    if (!HasFrame)
                    {
                        try
                        {
                            using var gdi = new GdiScreenSource();
                            if (gdi.Open(OriginX, OriginY, _width, _height) && gdi.Capture(needsPixels: true))
                            {
                                var src = gdi.Pixels;
                                if (src.Length == _buffer.Length)
                                {
                                    src.CopyTo(_buffer);
                                    HasFrame = true;
                                }
                            }
                        }
                        catch { /* 预填充失败不影响 DXGI 主路径 */ }
                    }

                    AppLog.Info($"DXGI 采集目标：adapter={c.Adapter} output={c.Output} "
                                + $"{c.Width}×{c.Height} @({c.Left},{c.Top})"
                                + (c.Primary ? "（主屏）" : "（非主屏！）"));
                    return true;
                }
                catch
                {
                    device?.Dispose();
                    adapter?.Dispose();
                    Reset();
                    // 这个 output 打不开（被 OBS/录屏占用、不支持复制等），试下一个候选
                }
            }
        }
        catch
        {
            Reset();
        }
        return false;
    }

    /// <summary>
    /// 区域采集（虚拟屏锁定）不支持：DXGI 只能复制整块 output。
    /// 返回 false 让 AutoScreenSource 回退 GDI。
    /// </summary>
    public bool Open(int x, int y, int width, int height) => false;

    public bool Capture(bool needsPixels = true)
    {
        // 光标是独立一路：DXGI 画面本就不含光标，这里只更新光标状态。
        if (!_cursor.Capture(needsPixels: false)) return false;
        if (!needsPixels) return true;
        return TryAcquireFrame();
    }

    /// <summary>
    /// 取一帧：AcquireNextFrame → CopyResource → Map 逐行拷进托管缓冲 → ReleaseFrame。
    /// 没有新帧（超时）时保留上一帧并返回 true——差分器认为画面静止，不会误判为采集失败。
    /// 真正的失败（ACCESS_LOST / 设备丢失）返回 false，由上层连续错误计数触发重建。
    /// </summary>
    private bool TryAcquireFrame()
    {
        var dup = _dup;
        var device = _device;
        var staging = _staging;
        if (dup is null || device is null || staging is null) return false;

        var hr = dup.TryAcquireNextFrame(60, out _, out var desktopResource);
        if (!hr.Success)
        {
            // 桌面静止没有新帧是正常现象，复用上一帧缓冲即可
            if (hr.Code == DxgiErrorWaitTimeout)
            {
                LastAcquireHr = hr.Code;
                ConsecutiveFailures = 0;
                return true;
            }

            // ACCESS_LOST：显示拓扑变化（隐私屏开关/设主屏/分辨率切换）让 duplication
            // 会话失效。v1.2.66 不再把它当普通采集失败——那会让上层连续失败 30 次
            // （约 6~12 秒画面完全冻结）才静默重开整个采集源，每次重开伴随 GDI 预填充
            // + 全量帧 + 控制端黑块。现在立即平滑重建；分辨率已变或重建失败才交上层。
            if (hr.Code == DxgiErrorAccessLost && TrySmoothReopen())
            {
                LastAcquireHr = 0;
                ConsecutiveFailures = 0;
                return true;
            }

            // 其他真实失败：例如别的采集程序（UU 远程、OBS）抢占了这个 output。
            LastAcquireHr = hr.Code;
            ConsecutiveFailures++;
            return false;
        }

        ConsecutiveFailures = 0;
        LastAcquireHr = 0;

        try
        {
            using var texture = desktopResource.QueryInterface<Texture2D>();
            var ctx = device.ImmediateContext;
            ctx.CopyResource(texture, staging);

            var box = ctx.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                var rowBytes = _width * 4;
                var dst = _buffer;
                var ptr = box.DataPointer;
                // RowPitch 可能因显存对齐大于 width*4，必须逐行拷，不能整块 Marshal.Copy
                for (var row = 0; row < _height; row++)
                    Marshal.Copy(IntPtr.Add(ptr, row * box.RowPitch), dst, row * rowBytes, rowBytes);
            }
            finally
            {
                ctx.UnmapSubresource(staging, 0);
            }
            HasFrame = true;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            // 无论成功失败都要释放帧，否则下一次 Acquire 立刻报 DXGI_ERROR_FRAME_ACQUIRED
            dup.ReleaseFrame();
        }
    }

    /// <summary>
    /// v1.2.66：ACCESS_LOST 平滑自愈。重建 DuplicateOutput 会话本身：
    ///   · 分辨率/位置没变 → 只换 duplication 会话，staging/缓冲/差分器基准全部
    ///     保留，亚秒级无缝恢复，不产生全量帧和黑块；
    ///   · 分辨率已变或 output 已消失 → 返回 false，交上层完整重建采集源
    ///     （此时发全量帧是合理的）。
    /// 节流 800ms：拓扑重排（关物理屏 + 设主屏）往往连续抛多次 ACCESS_LOST，
    /// 避免重建风暴。
    /// </summary>
    private bool TrySmoothReopen()
    {
        var now = Environment.TickCount64;
        if (now - _lastReopenAt < 800) return false;
        _lastReopenAt = now;

        var output1 = _output1;
        var device = _device;
        if (output1 is null || device is null) return false;

        try
        {
            // 拓扑变化后 output 可能已被移除/禁用，读 Description 就会抛异常——按失败处理
            var desc = output1.Description;
            var w = desc.DesktopBounds.Right - desc.DesktopBounds.Left;
            var h = desc.DesktopBounds.Bottom - desc.DesktopBounds.Top;
            if (w != _width || h != _height)
                return false; // 分辨率变了：staging/缓冲尺寸全部失效，交上层完整重建

            AppLog.Info("DXGI 通道失效（ACCESS_LOST）：平滑重建 Desktop Duplication");
            _dup?.Dispose();
            _dup = output1.DuplicateOutput(device);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("DXGI 平滑重建失败：" + ex.Message + "（交上层完整重建采集源）");
            return false;
        }
    }

    private void Reset()
    {
        _cursor.Dispose();
        _staging?.Dispose(); _staging = null;
        _dup?.Dispose(); _dup = null;
        _output1?.Dispose(); _output1 = null;
        _device?.Dispose(); _device = null;
        _adapter?.Dispose(); _adapter = null;
        _factory?.Dispose(); _factory = null;
        _buffer = Array.Empty<byte>();
        _width = _height = 0;
        OriginX = OriginY = 0;
    }

    public void Dispose() => Reset();
}

