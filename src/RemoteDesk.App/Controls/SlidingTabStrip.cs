using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RemoteDesk.App.Themes;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 带滑动指示器的 Tab 条。
///
/// 规范要求指示器「同时动画位置与宽度，220ms 空间曲线」。纯 XAML 有两个问题：
///   · 每个 Tab 自带一条下划线，切换时是「旧的消失、新的出现」，不是滑移
///   · 若动画 Width，会触发容器重排，切换时有 1px 的抖动
/// 所以这里用一条独立的指示器，靠 MatrixTransform 同时做平移与水平缩放：
/// 位置用 Margin 之外的 Transform，宽度用 ScaleX，两者都在合成层完成，不重排。
/// </summary>
public class SlidingTabStrip : Panel
{
    private readonly Border _indicator;
    private FrameworkElement? _current;
    private double _targetX, _targetW = 1;

    public SlidingTabStrip()
    {
        _indicator = new Border
        {
            Width = 1,   // 必须有确定宽度：Width 默认 NaN，会让 Arrange 的 Rect 含 NaN 而抛异常
            Height = 2,
            CornerRadius = new CornerRadius(1),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0, 0.5),
            Visibility = Visibility.Collapsed,
        };
        _indicator.SetResourceReference(Border.BackgroundProperty, "Accent");
        Children.Add(_indicator);
    }

    /// <summary>当前选中的 Tab。改变时指示器滑过去。</summary>
    public FrameworkElement? Selected
    {
        get => _current;
        set
        {
            if (ReferenceEquals(_current, value)) return;
            var animate = _current is not null;
            _current = value;
            UpdateIndicator(animate);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = 0.0;
        var h = 0.0;
        var gap = 0.0;
        foreach (UIElement child in Children)
        {
            if (ReferenceEquals(child, _indicator)) continue;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var d = child.DesiredSize;
            w += d.Width + (gap > 0 ? gap : 0);
            gap = 24;   // 与 TabItem 的 Margin 一致
            h = Math.Max(h, d.Height);
        }
        return new Size(w, h + 2);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        foreach (UIElement child in Children)
        {
            if (ReferenceEquals(child, _indicator)) continue;
            var d = child.DesiredSize;
            var cw = double.IsFinite(d.Width) && d.Width > 0 ? d.Width : 0;
            var ch = double.IsFinite(d.Height) && d.Height > 0 ? d.Height : 0;
            child.Arrange(new Rect(x, 0, cw, ch));
            x += cw + 24;
        }
        // Width 可能被动画/绑定改成 NaN 或 Infinity， defensively 回退到 1，
        // 否则 Rect 含 NaN 会让 WPF 在 Arrange 阶段抛"无法在无穷大或具有 NaN 的 UIElement 上调用 Arrange"。
        var indicatorWidth = double.IsFinite(_indicator.Width) && _indicator.Width > 0 ? _indicator.Width : 1;
        _indicator.Arrange(new Rect(0, finalSize.Height - 2, indicatorWidth, 2));
        UpdateIndicator(animate: false);
        return finalSize;
    }

    private void UpdateIndicator(bool animate)
    {
        if (_current is null) { _indicator.Visibility = Visibility.Collapsed; return; }

        var x = 0.0;
        foreach (UIElement child in Children)
        {
            if (ReferenceEquals(child, _indicator)) continue;
            if (ReferenceEquals(child, _current)) break;
            x += (double.IsFinite(child.DesiredSize.Width) ? child.DesiredSize.Width : 0) + 24;
        }
        var w = Math.Max(1, double.IsFinite(_current.DesiredSize.Width) ? _current.DesiredSize.Width : 1);
        if (!double.IsFinite(x)) x = 0;

        _indicator.Visibility = Visibility.Visible;

        // 用一个宽度为 1 的 Border 做「标尺」，ScaleX 直接把宽度拉到目标值：
        // 动画 ScaleX 不触发重排，动画 Width 会。
        if (!animate || Motion.Reduced)
        {
            _targetX = x;
            _targetW = w;
            ApplyImmediate();
            return;
        }

        var fromX = _targetX;
        var fromW = _targetW;
        _targetX = x;
        _targetW = w;

        var dur = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = Motion.Position;

        var tx = new DoubleAnimation(fromX, x, dur) { EasingFunction = ease };
        var tw = new DoubleAnimation(fromW, w, dur) { EasingFunction = ease };
        var tt = new TranslateTransform(fromX, 0);
        var st = new ScaleTransform(fromW, 1);

        _indicator.Width = 1;
        _indicator.RenderTransform = new TransformGroup { Children = { tt, st } };
        _indicator.Margin = new Thickness(0);

        tt.BeginAnimation(TranslateTransform.XProperty, tx);
        st.BeginAnimation(ScaleTransform.ScaleXProperty, tw);
    }

    private void ApplyImmediate()
    {
        _indicator.Width = _targetW;
        _indicator.RenderTransform = new TranslateTransform(_targetX, 0);
    }
}
