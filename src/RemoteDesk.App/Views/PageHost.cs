using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RemoteDesk.App.Themes;

namespace RemoteDesk.App.Views;

/// <summary>
/// 页面宿主。整个应用同时在舞台上的顶层页面只有一个，
/// 所以「页面级切换」的动效只需要在这里实现一次，各页面自己不做转场。
///
/// 规范要求（这条最容易被做错）：
///   · 总时长 300–350ms
///   · 旧页 opacity→0 + translateX(-12px)，150ms，ease-in
///   · 新页 opacity→1 + translateX(12px→0)，200ms，ease-out，**延迟 80–100ms**
///   · 方向随前后层级反转：进设置朝左，退回朝右
/// 位移与透明度各自独立成两条时间线，靠 BeginTime 错开——不是一条动画串两个属性。
/// </summary>
public class PageHost : ContentControl
{
    /// <summary>位移距离。规范硬上限 12px，超过会有「整屏在飞」的廉价感。</summary>
    private const double Offset = 12;

    private bool _busy;

    /// <summary>
    /// 切换到新页面。<paramref name="forward"/> = true 表示「往深处走」（主界面 → 设置）。
    /// </summary>
    public void NavigateTo(FrameworkElement next, bool forward = true)
    {
        if (Content is FrameworkElement current && ReferenceEquals(current, next)) return;

        var previous = Content as FrameworkElement;

        Content = next;
        Attach(next);

        if (Motion.Reduced || previous is null)
        {
            next.Opacity = 1;
            next.Visibility = Visibility.Visible;
            if (previous is not null) previous.Visibility = Visibility.Collapsed;
            next.Focus();
            return;
        }

        // 复用的过渡层：同一时刻只允许一次转场，连点导航按钮时后来的那次直接接管
        if (_busy)
        {
            if (previous is not null) previous.Visibility = Visibility.Collapsed;
            next.Opacity = 1;
            Reset(next);
            _busy = false;
            return;
        }

        _busy = true;
        var dir = forward ? 1 : -1;

        var outTt = Motion.TranslateOf(previous!);
        var inTt = Motion.TranslateOf(next);

        inTt.X = Offset * dir;
        next.Opacity = 0;

        var sb = new Storyboard();

        // 旧页：150ms，ease-in，位移只走一半（12 → -6 的观感），不抢视线
        sb.Children.Add(Motion.FadeTo(previous!, previous!.Opacity, 0, Motion.Exit, Motion.OutCurve));
        sb.Children.Add(Motion.SlideX(outTt, outTt.X, -Offset * 0.75 * dir, Motion.Exit, Motion.OutCurve));

        // 新页：200ms，ease-out，延迟 90ms 起跑，与旧页有 60ms 重叠
        var fadeIn = Motion.FadeTo(next, 0, 1, Motion.Enter, Motion.InCurve);
        fadeIn.BeginTime = Motion.Overlap;
        sb.Children.Add(fadeIn);

        var slideIn = Motion.SlideX(inTt, Offset * dir, 0, Motion.Enter, Motion.InCurve);
        slideIn.BeginTime = Motion.Overlap;
        sb.Children.Add(slideIn);

        sb.Completed += (_, _) =>
        {
            previous!.Visibility = Visibility.Collapsed;
            outTt.X = 0;
            Reset(next);
            _busy = false;
        };
        sb.Begin();
    }

    private static void Attach(FrameworkElement el)
    {
        el.Visibility = Visibility.Visible;
        Motion.TranslateOf(el);
    }

    private static void Reset(FrameworkElement el)
    {
        if (el.RenderTransform is TransformGroup g &&
            g.Children.OfType<TranslateTransform>().FirstOrDefault() is { } t) t.X = 0;
    }
}
