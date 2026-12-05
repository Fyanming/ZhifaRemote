using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RemoteDesk.App.Themes;

/// <summary>
/// 动效的唯一出口。
///
/// 为什么不让 XAML 直接写 Storyboard：规范里有三条硬性要求，纯 XAML 做不到——
///   1. 尊重 prefers-reduced-motion（Windows 的「动画效果」开关），开启时必须整体降级
///   2. 只动画 transform / opacity，且 transform 要自己管生命周期（用完移除 will-change 等价物）
///   3. Tab 指示器要同时动画位置与宽度；宽度动画在 XAML 里会触发重排，这里统一用
///      ScaleTransform 近似，避免每次切换都重新布局
///
/// 所有时长都取自 Tokens.xaml，代码里不出现魔法数字。
/// </summary>
public static class Motion
{
    /// <summary>系统是否关闭了动画（设置 → 辅助功能 → 视觉效果 → 动画效果）。</summary>
    public static bool Reduced =>
        !SystemParameters.ClientAreaAnimation || !SystemParameters.MenuAnimation;

    public static readonly Duration Instant = new(TimeSpan.FromMilliseconds(90));
    public static readonly Duration Fast = new(TimeSpan.FromMilliseconds(150));
    public static readonly Duration Normal = new(TimeSpan.FromMilliseconds(220));
    public static readonly Duration Slow = new(TimeSpan.FromMilliseconds(320));
    public static readonly Duration Enter = new(TimeSpan.FromMilliseconds(200));
    public static readonly Duration Exit = new(TimeSpan.FromMilliseconds(150));
    public static readonly Duration EnterDelay = new(TimeSpan.FromMilliseconds(80));

    /// <summary>页面级切换时，新页相对旧页的起跑延迟。规范区间 80–100ms。</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMilliseconds(90);

    // 曲线：与 Tokens.xaml 的 KeySpline 保持同一组控制点。
    // 命名带 Curve 后缀：Entry/Exit 这两个词已被上面的 Duration 常量占用，
    // 同名会 CS0102；加后缀反而让「这是曲线不是时长」在调用点可读。
    public static readonly IEasingFunction EntryCurve = new CubicBezierEase(0.16, 1, 0.3, 1);
    public static readonly IEasingFunction ExitCurve = new CubicBezierEase(0.7, 0, 0.84, 0);
    public static readonly IEasingFunction Position = new CubicBezierEase(0.65, 0, 0.35, 1);
    public static readonly IEasingFunction Overshoot = new CubicBezierEase(0.34, 1.56, 0.64, 1);
    public static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    public static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };
    public static readonly IEasingFunction Linear = new LinearEase();

    // 语义别名：调用点用 OutCurve / InCurve，读代码的人不用回头确认曲线方向。
    // 注意不能叫 Exit / Entry —— Duration 常量已经占了这两个名字（CS0102）。
    public static IEasingFunction OutCurve => ExitCurve;
    public static IEasingFunction InCurve => EntryCurve;

    /// <summary>
    /// 交叉淡入淡出 + 方向位移（Tab 面板、页面级切换共用）。
    /// 规范要求的「旧先退、新再进、可轻微重叠」就靠这里的 exit 与 enter 两条时间线拼出来。
    /// </summary>
    public static void CrossFade(
        UIElement? outgoing, UIElement incoming,
        double offsetPx = 8,
        bool forward = true,
        Action? onDone = null)
    {
        if (Reduced)
        {
            // 降级：只做瞬时切换，不播放过程
            if (outgoing is not null) { outgoing.Opacity = 0; outgoing.Visibility = Visibility.Collapsed; }
            incoming.Opacity = 1; incoming.Visibility = Visibility.Visible;
            onDone?.Invoke();
            return;
        }

        var dir = forward ? 1 : -1;
        var sb = new Storyboard();

        if (outgoing is not null)
        {
            var tt = EnsureTranslate(outgoing);
            sb.Children.Add(Fade(outgoing, outgoing.Opacity, 0, Exit, OutCurve));
            sb.Children.Add(Slide(tt, 0, -offsetPx * 1.5 * dir, Exit, OutCurve));
        }

        var inTt = EnsureTranslate(incoming);
        inTt.X = offsetPx * dir;
        incoming.Opacity = 0;
        incoming.Visibility = Visibility.Visible;

        var fadeIn = Fade(incoming, 0, 1, Enter, EntryCurve);
        fadeIn.BeginTime = EnterDelay.TimeSpan;
        sb.Children.Add(fadeIn);

        var slideIn = Slide(inTt, offsetPx * dir, 0, Enter, EntryCurve);
        slideIn.BeginTime = EnterDelay.TimeSpan;
        sb.Children.Add(slideIn);

        sb.Completed += (_, _) =>
        {
            if (outgoing is not null)
            {
                outgoing.Visibility = Visibility.Collapsed;
                // 动画结束把 transform 归零：长期挂着 RenderTransform 会多占一层合成缓存
                if (outgoing.RenderTransform is TranslateTransform ot) ot.X = 0;
            }
            onDone?.Invoke();
        };
        sb.Begin();
    }

    /// <summary>元素进场：淡入 + 从指定方向位移到原位。用于面板展开、弹层出现。</summary>
    public static void EnterIn(UIElement element, double fromY = 8, double fromScale = 1)
    {
        if (Reduced) { element.Opacity = 1; element.Visibility = Visibility.Visible; return; }

        element.Visibility = Visibility.Visible;
        element.Opacity = 0;
        var tt = EnsureTranslate(element);
        tt.Y = fromY;

        element.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = EnsureScale(element);
        scale.ScaleX = fromScale;
        scale.ScaleY = fromScale;

        var sb = new Storyboard();
        sb.Children.Add(Fade(element, 0, 1, Enter, EntryCurve));
        sb.Children.Add(Slide(tt, fromY, 0, Enter, EntryCurve, isY: true));
        if (Math.Abs(fromScale - 1) > 0.001)
        {
            sb.Children.Add(ScaleTo(scale, "ScaleX", fromScale, 1, Enter, EntryCurve));
            sb.Children.Add(ScaleTo(scale, "ScaleY", fromScale, 1, Enter, EntryCurve));
        }
        sb.Begin();
    }

    /// <summary>元素退场：淡出 + 轻微位移。总时长不超过 150ms，用户不必等它演完。</summary>
    public static void ExitOut(UIElement element, double toY = -6, Action? onDone = null)
    {
        if (Reduced)
        {
            element.Opacity = 0;
            element.Visibility = Visibility.Collapsed;
            onDone?.Invoke();
            return;
        }

        var tt = EnsureTranslate(element);
        var sb = new Storyboard();
        sb.Children.Add(Fade(element, element.Opacity, 0, Exit, OutCurve));
        sb.Children.Add(Slide(tt, tt.Y, toY, Exit, OutCurve, isY: true));
        sb.Completed += (_, _) =>
        {
            element.Visibility = Visibility.Collapsed;
            tt.Y = 0;
            onDone?.Invoke();
        };
        sb.Begin();
    }

    /// <summary>
    /// 错误抖动：水平 ±3px，360ms 内衰减。规范指定的反馈方式——
    /// 不弹 toast，就地抖一下 + 原地显示原因，用户视线不用离开出错的位置。
    /// </summary>
    public static void Shake(UIElement element)
    {
        if (Reduced) return;
        var tt = EnsureTranslate(element);
        var sb = new Storyboard();
        var amp = 3.0;
        var t = 0.0;
        // 四次往返，幅度逐次衰减：3 → -3 → 2.1 → -2.1 → 1.2 → 0
        foreach (var v in new[] { -amp, amp, -amp * 0.7, amp * 0.7, -amp * 0.4, 0.0 })
        {
            var kf = new DoubleAnimationUsingKeyFrames();
            Storyboard.SetTarget(kf, tt);
            Storyboard.SetTargetProperty(kf, new PropertyPath(TranslateTransform.XProperty));
            t += 0.06;
            kf.KeyFrames.Add(new EasingDoubleKeyFrame(v, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(t)),
                OutCurve));
            sb.Children.Add(kf);
        }
        sb.Begin();
    }

    /// <summary>成功脉冲：1 → 1.03 → 1，250ms。用于按钮内确认，不打断流程。</summary>
    public static void Pulse(UIElement element)
    {
        if (Reduced) return;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = EnsureScale(element);
        var sb = new Storyboard();
        var up = ScaleTo(scale, "ScaleX", 1, 1.03, new Duration(TimeSpan.FromMilliseconds(110)), EaseOut);
        up.BeginTime = TimeSpan.Zero;
        sb.Children.Add(up);
        sb.Children.Add(ScaleTo(scale, "ScaleY", 1, 1.03, new Duration(TimeSpan.FromMilliseconds(110)), EaseOut));
        var down = ScaleTo(scale, "ScaleX", 1.03, 1, new Duration(TimeSpan.FromMilliseconds(140)), EaseInOut);
        down.BeginTime = TimeSpan.FromMilliseconds(110);
        sb.Children.Add(down);
        var down2 = ScaleTo(scale, "ScaleY", 1.03, 1, new Duration(TimeSpan.FromMilliseconds(140)), EaseInOut);
        down2.BeginTime = TimeSpan.FromMilliseconds(110);
        sb.Children.Add(down2);
        sb.Begin();
    }

    /// <summary>骨架屏高光：一条渐变从左扫到右，1.4s 循环。比转圈更能稳住布局感知。</summary>
    public static void StartSkeleton(Border sheen)
    {
        if (Reduced) { sheen.Opacity = 0.4; return; }
        var tt = new TranslateTransform(-1, 0);
        sheen.RenderTransform = tt;
        var anim = new DoubleAnimation(-1, 1, new Duration(TimeSpan.FromMilliseconds(1400)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = Linear,
        };
        tt.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    public static void StopSkeleton(Border sheen)
    {
        if (sheen.RenderTransform is TranslateTransform tt)
            tt.BeginAnimation(TranslateTransform.XProperty, null);
    }

    // ---------- 工作区浮层（本轮新增） ----------

    /// <summary>
    /// 下拉菜单展开：scale(0.96) → 1，200ms。
    ///
    /// 只动 ScaleTransform，不动 Width/Height —— 后者会触发整棵子树重新测量，
    /// 菜单里还有图标与文字，重排一次的代价比一次缩放合成高一个数量级。
    /// 起点锚点在调用方通过 RenderTransformOrigin 指定（菜单是 1,0，从右上角长出来）。
    /// </summary>
    public static void ExpandMenu(FrameworkElement menu, Action? onDone = null)
    {
        if (Reduced)
        {
            menu.Opacity = 1;
            onDone?.Invoke();
            return;
        }

        var scale = ScaleOf(menu);
        var sb = new Storyboard();

        sb.Children.Add(Fade(menu, 0, 1, Normal, EntryCurve));

        var sx = ScaleTo(scale, "ScaleX", 0.96, 1, Normal, EntryCurve);
        var sy = ScaleTo(scale, "ScaleY", 0.96, 1, Normal, EntryCurve);
        sb.Children.Add(sx);
        sb.Children.Add(sy);

        if (onDone is not null)
        {
            sb.Completed += (_, _) => onDone();
        }

        sb.Begin();
    }

    /// <summary>
    /// 下拉菜单收起：150ms 淡出 + 缩回 0.98（收得比展开快，退场不该让用户等）。
    /// </summary>
    public static void CollapseMenu(FrameworkElement menu, Action? onDone = null)
    {
        if (Reduced)
        {
            menu.Opacity = 0;
            onDone?.Invoke();
            return;
        }

        var scale = ScaleOf(menu);
        var sb = new Storyboard();

        sb.Children.Add(Fade(menu, menu.Opacity, 0, Exit, ExitCurve));

        var sx = ScaleTo(scale, "ScaleX", scale.ScaleX, 0.98, Exit, ExitCurve);
        var sy = ScaleTo(scale, "ScaleY", scale.ScaleY, 0.98, Exit, ExitCurve);
        sb.Children.Add(sx);
        sb.Children.Add(sy);

        if (onDone is not null)
        {
            sb.Completed += (_, _) => onDone();
        }

        sb.Begin();
    }

    /// <summary>
    /// 淡入：只改 Opacity。HUD 的自动显隐用它 ——
    /// 位移会让人误以为工具栏「换了位置」，而它其实一直在那儿。
    /// </summary>
    public static void FadeIn(UIElement element, Duration? duration = null)
    {
        if (Reduced)
        {
            element.Opacity = 1;
            return;
        }

        var sb = new Storyboard();
        sb.Children.Add(Fade(element, element.Opacity, 1, duration ?? Normal, EntryCurve));
        sb.Begin();
    }

    /// <summary>淡出。位移为零，只留透明度通道。</summary>
    public static void FadeOut(UIElement element, Duration? duration = null, Action? onDone = null)
    {
        if (Reduced)
        {
            element.Opacity = 0;
            onDone?.Invoke();
            return;
        }

        var sb = new Storyboard();
        sb.Children.Add(Fade(element, element.Opacity, 0, duration ?? Fast, ExitCurve));
        if (onDone is not null) sb.Completed += (_, _) => onDone();
        sb.Begin();
    }

    // ---------- 基础设施 ----------

    /// <summary>
    /// 取（必要时创建）元素上的 TranslateTransform。
    /// 公开出来是给 PageHost 这类需要自己拼时间线的地方用的——
    /// 它们必须拿到同一个 transform 实例，各建一个会互相覆盖。
    /// </summary>
    public static TranslateTransform TranslateOf(UIElement e) => EnsureTranslate(e);

    /// <summary>
    /// 取（必要时创建）元素上的 ScaleTransform。
    /// 与 <see cref="TranslateOf"/> 共用同一个 TransformGroup，
    /// 否则「先缩放再位移」时后者会覆盖前者，表现为动画只生效一个。
    /// </summary>
    public static ScaleTransform ScaleOf(UIElement e) => EnsureScale(e);

    public static Timeline FadeTo(UIElement e, double from, double to, Duration d, IEasingFunction? ease)
        => Fade(e, from, to, d, ease);

    public static Timeline SlideX(TranslateTransform tt, double from, double to, Duration d, IEasingFunction? ease)
        => Slide(tt, from, to, d, ease, isY: false);

    public static Timeline SlideY(TranslateTransform tt, double from, double to, Duration d, IEasingFunction? ease)
        => Slide(tt, from, to, d, ease, isY: true);

    private static Timeline Fade(UIElement e, double from, double to, Duration d, IEasingFunction? ease)
    {
        var a = new DoubleAnimation(from, to, d) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(a, e);
        Storyboard.SetTargetProperty(a, new PropertyPath(UIElement.OpacityProperty));
        return a;
    }

    private static Timeline Slide(TranslateTransform tt, double from, double to, Duration d,
        IEasingFunction? ease, bool isY = false)
    {
        var a = new DoubleAnimation(from, to, d) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(a, tt);
        Storyboard.SetTargetProperty(a, new PropertyPath(isY ? TranslateTransform.YProperty : TranslateTransform.XProperty));
        return a;
    }

    private static Timeline ScaleTo(ScaleTransform st, string prop, double from, double to,
        Duration d, IEasingFunction? ease)
    {
        var a = new DoubleAnimation(from, to, d) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(a, st);
        Storyboard.SetTargetProperty(a, new PropertyPath(prop));
        return a;
    }

    /// <summary>
    /// 保证元素上挂着一个 TranslateTransform，且不覆盖已有的 Scale（用 TransformGroup 组合）。
    /// 注意 Identity 不能直接塞进 TransformGroup：WPF 要求 TransformGroup 的子项
    /// 必须是可动画的具体类型，Identity 是单例、无法参与动画。
    /// </summary>
    private static TranslateTransform EnsureTranslate(UIElement e)
    {
        switch (e.RenderTransform)
        {
            case TranslateTransform t:
                return t;

            case TransformGroup g:
                if (g.Children.OfType<TranslateTransform>().FirstOrDefault() is { } existing) return existing;
                var nt = new TranslateTransform();
                g.Children.Add(nt);
                return nt;

            default:
            {
                var group = new TransformGroup();
                if (e.RenderTransform is { } original && original != Transform.Identity)
                    group.Children.Add(original);
                var created = new TranslateTransform();
                group.Children.Add(created);
                e.RenderTransform = group;
                return created;
            }
        }
    }

    /// <summary>保证元素上挂着一个 ScaleTransform，原点默认在中心。</summary>
    private static ScaleTransform EnsureScale(UIElement e)
    {
        if (e.RenderTransform is TransformGroup g0 &&
            g0.Children.OfType<ScaleTransform>().FirstOrDefault() is { } existing)
            return existing;

        var st = new ScaleTransform(1, 1);
        var group = e.RenderTransform as TransformGroup;

        if (group is null)
        {
            group = new TransformGroup();
            if (e.RenderTransform is { } original && original != Transform.Identity)
                group.Children.Add(original);
            e.RenderTransform = group;
        }

        group.Children.Add(st);
        return st;
    }
}

/// <summary>WPF 没有现成的「任意控制点」缓动，这里按三次贝塞尔补一个。</summary>
public sealed class CubicBezierEase : EasingFunctionBase
{
    private readonly KeySpline _spline;

    public CubicBezierEase(double x1, double y1, double x2, double y2)
        => _spline = new KeySpline(x1, y1, x2, y2);

    protected override double EaseInCore(double normalizedTime)
    {
        // KeySpline 本身就是「给定 x 求 y」，正是 CSS cubic-bezier 的语义
        return _spline.GetSplineProgress(normalizedTime);
    }

    protected override Freezable CreateInstanceCore() => new CubicBezierEase(0, 0, 1, 1);
}

public sealed class LinearEase : EasingFunctionBase
{
    protected override double EaseInCore(double normalizedTime) => normalizedTime;
    protected override Freezable CreateInstanceCore() => new LinearEase();
}
