using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RemoteDesk.App.Themes;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 远程桌面 HUD：顶部悬浮紧凑工具栏 + 自动淡出。
///
/// 为什么不用普通 ToolBar：HUD 压在实时画面上，它的存在本身就在遮挡内容。
/// 所以交互模型是「鼠标动 → 出现；静止 3 秒 → 消失」，而不是「常驻 + 悬停展开」。
/// 用户要的是画面，不是工具栏。
///
/// 淡出用 Opacity 而不是 Visibility：Visibility 切换会让整块重新布局，
/// 在这类每秒重绘的窗口里，一次布局就可能掉一帧；而且 Visibility 不能过渡。
/// 淡出后设 IsHitTestVisible=false，避免「看不见但能点到」。
/// </summary>
public class AutoHideHud : ContentControl
{
    private readonly DispatcherTimer _idle;
    private readonly TranslateTransform _slide;
    private bool _forceShow;

    /// <summary>鼠标静止多久后淡出。规范写的是 3 秒。</summary>
    public TimeSpan IdleDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>用户把鼠标停在 HUD 上时不要隐藏——正在操作的东西不能消失。</summary>
    private bool _pointerInside;

    /// <summary>当前透明度。用字段而不是 Opacity：ReadLocalValue 拿不到动画值，
    /// 而 Opacity 在动画期间被「本地动画值」接管，读出来会一直是动画终点。</summary>
    private double _current = 1;

    public AutoHideHud()
    {
        _slide = new TranslateTransform(0, 0);
        RenderTransform = _slide;
        Opacity = 1;

        _idle = new DispatcherTimer(DispatcherPriority.Background) { Interval = IdleDelay };
        _idle.Tick += (_, _) => TryHide();

        Loaded += (_, _) => Arm();
        Unloaded += (_, _) => _idle.Stop();

        MouseEnter += (_, _) => { _pointerInside = true; Show(); };
        MouseLeave += (_, _) => { _pointerInside = false; Arm(); };
    }

    /// <summary>窗口里任何鼠标移动都调它：重置计时器并确保可见。</summary>
    public void NotifyPointerActivity()
    {
        if (!IsLoaded) return;
        Show();
        Arm();
    }

    /// <summary>强制常显（例如用户在设置里关了自动隐藏，或菜单展开中）。</summary>
    public bool ForceShow
    {
        get => _forceShow;
        set
        {
            _forceShow = value;
            if (value) Show();
            else Arm();
        }
    }

    private void Arm()
    {
        _idle.Stop();
        _idle.Interval = IdleDelay;
        _idle.Start();
    }

    private void TryHide()
    {
        _idle.Stop();
        // 指针还在 HUD 上（或菜单展开中）就不隐藏：正在操作的东西不能消失
        if (_forceShow || _pointerInside || IsMouseOver) return;
        Hide();
    }

    public void Show()
    {
        IsHitTestVisible = true;
        if (_current >= 0.99) return;

        StopFade();

        if (Motion.Reduced)
        {
            _current = 1;
            Opacity = 1;
            return;
        }

        var sb = new Storyboard();
        sb.Children.Add(Motion.FadeTo(this, _current, 1, Motion.Normal, Motion.EntryCurve));
        // 从 -4 滑回 0：只动 transform，不碰布局
        sb.Children.Add(Motion.SlideY(_slide, -4, 0, Motion.Normal, Motion.EntryCurve));
        _fade = sb;
        sb.Completed += (_, _) =>
        {
            _current = 1;
            Opacity = 1;
            _fade = null;
        };
        sb.Begin();
    }

    public void Hide()
    {
        if (_forceShow || _pointerInside) return;
        if (_current <= 0.01)
        {
            IsHitTestVisible = false;
            return;
        }

        StopFade();

        if (Motion.Reduced)
        {
            _current = 0;
            Opacity = 0;
            IsHitTestVisible = false;
            return;
        }

        var sb = new Storyboard();
        sb.Children.Add(Motion.FadeTo(this, _current, 0, Motion.Fast, Motion.ExitCurve));
        sb.Children.Add(Motion.SlideY(_slide, _slide.Y, -4, Motion.Fast, Motion.ExitCurve));
        _fade = sb;
        sb.Completed += (_, _) =>
        {
            _current = 0;
            Opacity = 0;
            IsHitTestVisible = false;
            _slide.Y = 0;
            _fade = null;
        };
        sb.Begin();
    }

    private Storyboard? _fade;

    /// <summary>
    /// 打断正在播放的淡入淡出。不清掉的话，连续的「动一下就显形」会叠出
    /// 一堆并行动画，各自持有一个目标值，Opacity 会在两个值之间来回跳。
    /// </summary>
    private void StopFade()
    {
        if (_fade is null) return;
        _fade.Stop();
        _fade = null;
        BeginAnimation(OpacityProperty, null);
        Opacity = _current;
    }
}

/// <summary>
/// 居中状态药丸：连接中 / 已连接 / 对方断开的提示。
///
/// 与普通 Toast 的区别：不需要用户操作，也不占焦点。它是「当前状态」的可视化，
/// 所以淡出即可——状态变了会有新的内容，不需要用户点掉。
/// </summary>
public class StatusPill : ContentControl
{
    private readonly DispatcherTimer _life;
    private double _current;

    public StatusPill()
    {
        _life = new DispatcherTimer(DispatcherPriority.Background);
        _life.Tick += (_, _) => { _life.Stop(); Dismiss(); };
        Opacity = 0;
        IsHitTestVisible = false;
    }

    /// <summary>显示一句状态。<paramref name="life"/> 为 null 表示常显直到下次调用。</summary>
    public void Show(string text, TimeSpan? life = null, Brush? background = null)
    {
        Content = text;
        Visibility = Visibility.Visible;
        IsHitTestVisible = false;

        if (background is not null) Background = background;

        _life.Stop();
        if (life is { } t)
        {
            _life.Interval = t;
            _life.Start();
        }

        if (Motion.Reduced)
        {
            _current = 1;
            Opacity = 1;
            return;
        }

        // 连续两次 Show 时从上一次的透明度接着淡入，而不是每次都从 0 开始
        // 再跳一下 —— 那在「已连接 → 对方断开」这种快速连续状态下会闪。
        var from = _current;
        _current = 1;
        BeginAnimation(OpacityProperty, null);
        BeginAnimation(OpacityProperty,
            new DoubleAnimation(from, 1, Motion.Normal) { EasingFunction = Motion.EntryCurve });
    }

    public void Dismiss()
    {
        _life.Stop();
        if (Motion.Reduced)
        {
            _current = 0;
            Opacity = 0;
            Visibility = Visibility.Collapsed;
            return;
        }

        var fade = new DoubleAnimation(_current, 0, Motion.Exit)
        {
            EasingFunction = Motion.ExitCurve,
        };
        _current = 0;
        fade.Completed += (_, _) => Visibility = Visibility.Collapsed;
        BeginAnimation(OpacityProperty, fade);
    }
}
