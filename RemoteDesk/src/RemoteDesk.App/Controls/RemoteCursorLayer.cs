using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 远端光标层：用本机 WPF 合成把被控端的光标画在画面上。
///
/// 为什么值得单独做一层，而不是让被控端把光标编码进画面块：
///
///   · **跟手**。光标位置是一条 59 字节的控制帧，被控端 90Hz 采样就发 90 次/秒，
///     控制端收到就重绘——它完全不受画面帧率的约束。把光标画进画面块的话，
///     光标只能跟着 30fps 的帧走，快速移动时会被切成一跳一跳的。
///   · **清晰**。图标是原始 PNG，按显示缩放重采样一次，没有 JPEG 振铃，
///     也没有"小贴片被 Uniform 拉伸"造成的模糊。
///   · **省带宽**。整屏不再因为光标移动而重传脏块，鼠标满屏飞也只是每秒几十个
///     小包；早期实现一次移动要重编 2 个 128×128 块（8~16KB）。
///
/// 坐标系：被控端发来的是「帧内坐标」（相对虚拟桌面左上角），这里按画面帧尺寸
/// 换算成画面在窗口里的显示矩形（Letterbox 内缩后的区域）。
/// </summary>
public sealed class RemoteCursorLayer : FrameworkElement
{
    private readonly Image _sprite;
    private readonly TranslateTransform _move;

    private BitmapSource? _icon;
    private double _iconNativeW = 32;
    private double _iconNativeH = 32;

    // 远端光标状态（帧内坐标）
    private bool _visible;
    private int _x;
    private int _y;
    private int _w = 32;
    private int _h = 32;

    // 画面映射参数（由外部每次布局/尺寸变化时喂进来）
    private int _remoteW;
    private int _remoteH;

    public RemoteCursorLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
        Visibility = Visibility.Collapsed;

        _move = new TranslateTransform();
        _sprite = new Image
        {
            Stretch = Stretch.Fill,
            SnapsToDevicePixels = false,
            RenderTransform = _move,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        RenderOptions.SetBitmapScalingMode(_sprite, BitmapScalingMode.HighQuality);

        AddVisualChild(_sprite);
        AddLogicalChild(_sprite);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _sprite;

    protected override Size MeasureOverride(Size availableSize)
    {
        _sprite.Measure(availableSize);
        return new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _sprite.Arrange(new Rect(finalSize));
        Reposition();
        return finalSize;
    }

    /// <summary>远端的画面像素尺寸（用于把屏幕坐标换算到显示坐标）。</summary>
    public void SetRemoteSize(int width, int height)
    {
        if (width == _remoteW && height == _remoteH) return;
        _remoteW = width;
        _remoteH = height;
        Reposition();
    }

    /// <summary>
    /// 收到一帧光标消息（被控端回报的真实位置）。
    /// <paramref name="iconPng"/> 为 null 表示「这次只更新位置」，沿用上一次的图标。
    /// <paramref name="hotX"/>/<paramref name="hotY"/> 为热点，老端发来 -1 表示没有。
    /// 调用后退出预测模式：位置以被控端回报为准。
    /// </summary>
    public void Update(int x, int y, int w, int h, bool visible, byte[]? iconPng, int hotX = -1, int hotY = -1)
    {
        _predicted = false;
        _x = x;
        _y = y;
        if (w > 0) _w = w;
        if (h > 0) _h = h;

        if (hotX >= 0 && hotY >= 0)
        {
            _hotX = hotX;
            _hotY = hotY;
        }

        ApplyAppearance(visible, iconPng);
        Reposition();
    }

    /// <summary>
    /// 预测模式：把精灵画在本机指针处（v1.2.37「跟手」的关键）。
    ///
    /// 被控端的光标只是控制端输入的回声：指针一动就发移动帧，被控端 SendInput，
    /// 再把位置回报回来——这一圈往返就是用户感到"慢半拍"的全部来源。
    /// 既然回声终归会追上指针，不如指针一动就先把精灵画在指针下（零延迟），
    /// 被控端回报只负责图标形状与停手后的精确校正。
    /// </summary>
    public void PredictAt(Point pointerInLayer)
    {
        _predicted = true;
        _px = pointerInLayer.X;
        _py = pointerInLayer.Y;

        // 从没收到过图标（连接刚建立、首包丢了）：先用本机箭头顶上，指针不能"消失"
        if (_sprite.Source is null)
        {
            _sprite.Source = _icon ??= SystemCursorArrow();
            if (_sprite.Source is null) return;
        }

        _visible = true;
        Visibility = Visibility.Visible;
        Reposition();
    }

    /// <summary>结束预测、回到被控端回报的位置（没有新回报时沿用上一次的）。</summary>
    public void EndPredict()
    {
        _predicted = false;
        Reposition();
    }

    /// <summary>正在按本机指针位置显示（被控端回报的位置暂不采信）。</summary>
    public bool IsPredicting => _predicted;

    /// <summary>
    /// 预测期间收到被控端光标帧：只更新尺寸/可见性/图标，位置仍跟本机指针。
    /// 光标形状变了（箭头→工字梁→手型）必须立刻换图标，否则用户会拿着箭头去点输入框。
    /// </summary>
    public void UpdateAppearance(int w, int h, bool visible, byte[]? iconPng, int hotX = -1, int hotY = -1)
    {
        if (w > 0) _w = w;
        if (h > 0) _h = h;
        if (hotX >= 0 && hotY >= 0)
        {
            _hotX = hotX;
            _hotY = hotY;
        }

        var hadIcon = _sprite.Source is not null;
        ApplyAppearance(visible, iconPng);

        // 被控端说光标隐藏了（全屏视频、输入法候选窗），但本机指针正在动：
        // 以本机为准继续显示，否则用户会"看不见自己在哪"
        if (!visible && hadIcon && _predicted)
        {
            _visible = true;
            Visibility = Visibility.Visible;
        }

        Reposition();
    }

    private bool _predicted;
    private double _px;
    private double _py;

    // 热点（远端像素）：箭头尖端在精灵内的位置，老端不知道时按 0,0 兜底
    private int _hotX;
    private int _hotY;

    private void ApplyAppearance(bool visible, byte[]? iconPng)
    {
        if (iconPng is { Length: > 8 })
        {
            var bmp = TryDecode(iconPng);
            if (bmp is not null)
            {
                _icon = bmp;
                _iconNativeW = bmp.PixelWidth;
                _iconNativeH = bmp.PixelHeight;
                _sprite.Source = bmp;
            }
        }

        // 没有图标可画时退回一个本机箭头：宁可形状不准，也不能让用户"看不到鼠标"。
        if (_sprite.Source is null && visible)
            _sprite.Source = _icon ??= SystemCursorArrow();

        _visible = visible && _sprite.Source is not null;
        Visibility = _visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>画面尺寸或窗口尺寸变了：重新算一次落点。</summary>
    public void Reposition()
    {
        if (!_visible || _remoteW <= 0 || _remoteH <= 0) return;

        var area = ActualWidth;
        var areaH = ActualHeight;
        if (area <= 0 || areaH <= 0) return;

        // 与 Image Stretch=Uniform 完全一致：等比缩放 + 居中留黑边
        var scale = Math.Min(area / _remoteW, areaH / _remoteH);

        var dw = Math.Max(1.0, _w * scale);
        var dh = Math.Max(1.0, _h * scale);
        _sprite.Width = dw;
        _sprite.Height = dh;

        if (_predicted)
        {
            // 精灵左上角 = 指针位置 - 热点×缩放：箭头尖端正好落在指针下
            _move.X = _px - _hotX * scale;
            _move.Y = _py - _hotY * scale;
            return;
        }

        var offX = (area - _remoteW * scale) / 2;
        var offY = (areaH - _remoteH * scale) / 2;
        _move.X = offX + _x * scale;
        _move.Y = offY + _y * scale;
    }

    private static BitmapSource? TryDecode(byte[] png)
    {
        try
        {
            using var ms = new System.IO.MemoryStream(png, writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>兜底箭头：系统标准箭头，按当前 DPI 取真实的那个（不是画一个近似图形）。</summary>
    private static BitmapSource? SystemCursorArrow()
    {
        try
        {
            var h = LoadCursor(IntPtr.Zero, 32512 /* IDC_ARROW */);
            if (h == IntPtr.Zero) return null;
            var bmp = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursorId);
}
