using System;

namespace RemoteDesk.App.Media;

/// <summary>
/// 屏幕采集源的抽象（v1.2.40）。
///
/// 为什么要有接口：抓屏有两条路——GDI BitBlt（兼容性强，CPU 拷贝）与
/// Desktop Duplication API（DXGI，GPU 侧取帧，快且能抓到硬件加速/全屏独占内容）。
/// 两者都产出同一种「BGRA、top-down、stride=width*4」的缓冲，画面管线只认这个契约，
/// 于是不必关心帧是从 DIB 还是从 D3D11 staging texture 来的。
///
/// 关键约定：
///   · 返回的画面**不含光标**（GDI BitBlt 本就不含；DXGI 复制的桌面纹理也不含）。
///     光标一律走 GetCursorInfo 单独一路（见 <see cref="QueryCursor"/>），
///     由控制端用本机合成画——这是整套设计「跟手」的基石。
///   · 坐标是「帧内坐标」：相对虚拟桌面左上角（多显示器时 Origin 可能为负）。
/// </summary>
public interface IScreenSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    int OriginX { get; }
    int OriginY { get; }

    /// <summary>最近一帧画面（BGRA，top-down，stride = Width*4）。调用方不要长期持有。</summary>
    ReadOnlySpan<byte> Pixels { get; }

    /// <summary>最近一次采集到的光标状态（与抓屏方式无关，用 user32 查询）。</summary>
    GdiScreenSource.CursorBox Cursor { get; }
    int CursorHotX { get; }
    int CursorHotY { get; }

    bool Open();
    bool Open(int x, int y, int width, int height);

    /// <summary>
    /// 采集一帧。<paramref name="needsPixels"/> 为 false 时只更新光标状态、不取画面像素——
    /// 高频光标跟踪（1000Hz 鼠标）时不碰 GPU/显存，这是省 CPU 的关键。
    /// </summary>
    bool Capture(bool needsPixels = true);

    /// <summary>这个采集源的名字（日志/HUD 显示，便于现场确认走的是哪条路）。</summary>
    string Name { get; }
}

/// <summary>光标探测工具：GDI 与 DXGI 两种抓屏源共用同一套 user32 光标查询。</summary>
public static class CursorProbe
{
    /// <summary>只查光标位置/句柄，不抓画面。给独立光标线程 1ms 节拍用。</summary>
    public static GdiScreenSource.CursorKey Query() => GdiScreenSource.QueryCursorKey();

    /// <summary>把光标图标编码成 PNG（控制端用本机合成画箭头）。</summary>
    public static byte[]? EncodeIcon(IntPtr handle) => GdiScreenSource.EncodeIconPng(handle);
}
