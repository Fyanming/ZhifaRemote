using System;
using RemoteDesk.App.Services;

namespace RemoteDesk.App.Media;

/// <summary>
/// 自动采集源（v1.2.40）：优先 Desktop Duplication（DXGI），失败自动回退 GDI BitBlt。
///
/// 为什么需要回退而不是只用 DXGI：
///   · 混合显卡笔记本、RDP/虚拟桌面会话下，DXGI 可能返回 DXGI_ERROR_UNSUPPORTED
///   · 虚拟屏锁定模式要抓「虚拟桌面里的任意矩形」，DXGI 只能复制整块 output，做不到
///   这些场景 GDI 依然稳定出画面。回退逻辑集中在这里，画面管线只认 IScreenSource，
///   不感知底下走的是哪条路。
///
/// 采集源切换后 Name 会变，Open 日志会打印实际走的路——现场一眼就能确认是 GDI 还是 DXGI。
/// </summary>
public sealed class AutoScreenSource : IScreenSource
{
    private IScreenSource? _active;

    /// <summary>实际生效的采集源名称（GDI BitBlt / DXGI Desktop Duplication）。</summary>
    public string Name => _active?.Name ?? "未初始化";

    public int Width => _active?.Width ?? 0;
    public int Height => _active?.Height ?? 0;
    public int OriginX => _active?.OriginX ?? 0;
    public int OriginY => _active?.OriginY ?? 0;

    public ReadOnlySpan<byte> Pixels => _active is null ? ReadOnlySpan<byte>.Empty : _active.Pixels;

    public GdiScreenSource.CursorBox Cursor => _active?.Cursor ?? default;
    public int CursorHotX => _active?.CursorHotX ?? 0;
    public int CursorHotY => _active?.CursorHotY ?? 0;

    /// <summary>采集整个虚拟桌面：先试 DXGI，失败回退 GDI。</summary>
    public bool Open()
    {
        DisposeActive();
        _regionMode = false;

        try
        {
            var dxgi = new DxgiScreenSource();
            if (dxgi.Open())
            {
                _active = dxgi;
                return true;
            }
            dxgi.Dispose();
        }
        catch (Exception)
        {
            // DXGI 这条路的任何异常都不致命，下面回退 GDI
        }

        var gdi = new GdiScreenSource();
        if (gdi.Open())
        {
            _active = gdi;
            return true;
        }
        gdi.Dispose();
        return false;
    }

    /// <summary>
    /// 区域采集（虚拟屏）。v1.2.65 参考 RustDesk 改造：DXGI 只能复制「整块输出」，
    /// 但虚拟屏锁定区域几乎总是恰好等于整个虚拟显示器输出（虚拟屏设为主屏 @(0,0)）——
    /// 这种情况下整块输出的 DXGI 复制就是我们要的画面，不必退回 GDI BitBlt。
    /// GDI BitBlt 是纯 CPU 整屏搬运（1080p 每帧 ~8MB memcpy），是被控端延迟的大头；
    /// DXGI 走 GPU、静止时零拷贝。区域与输出边界不完全一致（真局部矩形）才回退 GDI。
    /// </summary>
    public bool Open(int x, int y, int width, int height)
    {
        DisposeActive();
        _regionMode = true;
        _regionX = x; _regionY = y; _regionW = width; _regionH = height;

        // 先试 DXGI：只有当它选中的输出恰好就是锁定区域时才采用
        try
        {
            var dxgi = new DxgiScreenSource();
            if (dxgi.Open() &&
                dxgi.OriginX == x && dxgi.OriginY == y &&
                dxgi.Width == width && dxgi.Height == height)
            {
                _active = dxgi;
                return true;
            }
            dxgi.Dispose();
        }
        catch (Exception)
        {
            // DXGI 异常不致命，回退 GDI
        }

        var gdi = new GdiScreenSource();
        if (gdi.Open(x, y, width, height))
        {
            _active = gdi;
            return true;
        }
        gdi.Dispose();
        return false;
    }

    public bool Capture(bool needsPixels = true)
    {
        var active = _active;
        if (active is null) return false;

        if (active.Capture(needsPixels))
        {
            _consecutiveFailures = 0;
            return true;
        }

        // 运行期回退：DXGI 在「同一 output 已被别的采集器（UU 远程/OBS/录屏）占用」
        // 或显示器拓扑变化后会持续 ACCESS_LOST。Open() 是成功的，所以启动时的
        // 回退逻辑救不了——表现为连上了、HUD 一直 0fps。
        // 这里连续失败 5 次就换成 GDI BitBlt，画面立刻恢复（清晰度/性能略降但能用）。
        // v1.2.65：回退保持区域语义（区域模式按原矩形回退，不抓整屏）。
        if (active is DxgiScreenSource && ++_consecutiveFailures >= 5)
        {
            var hr = ((DxgiScreenSource)active).LastAcquireHr;
            AppLog.Warn($"DXGI 连续采集失败 5 次（HRESULT=0x{hr:X8}），切换到 GDI BitBlt");
            _consecutiveFailures = 0;
            DisposeActive();

            var gdi = new GdiScreenSource();
            var ok = _regionMode
                ? gdi.Open(_regionX, _regionY, _regionW, _regionH)
                : gdi.Open();
            if (ok)
            {
                _active = gdi;
                return gdi.Capture(needsPixels);
            }
            gdi.Dispose();
        }

        return false;
    }

    private int _consecutiveFailures;

    // 区域模式参数（v1.2.65）：运行期 GDI 回退时按原区域打开
    private bool _regionMode;
    private int _regionX, _regionY, _regionW, _regionH;

    private void DisposeActive()
    {
        _active?.Dispose();
        _active = null;
    }

    public void Dispose() => DisposeActive();
}

