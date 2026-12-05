using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RemoteDesk.App.Themes;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 亚克力下拉菜单容器。
///
/// 为什么不用 WPF 的 ContextMenu：它是独立的弹出窗口（Popup 有自己的 HwndSource），
/// 在弹出窗口里做 scale 动画会被裁剪成「先出现再跳一下」；
/// 而且 Popup 不能应用窗口级的亚克力材质，材质会退化成不透明的灰块。
/// 所以这里用同一窗口内的 Border 自绘，位置靠 <see cref="Anchor"/> 计算。
///
/// 材质本身由 Themes/Controls.Workspace.xaml 的 AcrylicMenu 样式负责（背景、圆角、阴影），
/// 这个类只管显隐、缩放与定位 —— 这样换材质不用改代码。
/// </summary>
public class AcrylicMenu : Border
{
    private bool _open;

    public bool IsOpen => _open;

    /// <summary>展开：scale(0.96) → 1，200ms。锚点由 RenderTransformOrigin 决定。</summary>
    public void Open()
    {
        if (_open) return;
        _open = true;
        Visibility = Visibility.Visible;
        Motion.ExpandMenu(this);
    }

    /// <summary>收起：150ms 淡出。收起后置 Collapsed —— 留在可视树里透明但可点会挡住下面的操作。</summary>
    public void Close()
    {
        if (!_open) return;
        _open = false;
        Motion.CollapseMenu(this, () => Visibility = Visibility.Collapsed);
    }

    /// <summary>
    /// 把菜单放到锚点元素的右下角，并在贴近窗口边缘时自动翻转/收拢。
    /// 不夹紧的话，靠近右下角的按钮弹出的菜单会被窗口裁掉一半 ——
    /// 而「控制中心」按钮正好常驻在右上角，离边缘很近。
    /// </summary>
    public void Anchor(FrameworkElement target, double gap = 6)
    {
        if (Parent is not FrameworkElement host) return;

        var p = target.TranslatePoint(new Point(0, target.ActualHeight), host);
        var hostW = host.ActualWidth;
        var hostH = host.ActualHeight;

        // 先测量：否则 DesiredSize 还是空的
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = DesiredSize.Width;
        var h = DesiredSize.Height;

        var x = p.X + target.ActualWidth - w;   // 右对齐按钮
        var y = p.Y + gap;

        x = Math.Max(8, Math.Min(x, Math.Max(8, hostW - w - 8)));
        if (y + h > hostH - 8) y = Math.Max(8, p.Y - target.ActualHeight - h - gap);

        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(x, y, 0, 0);
    }

    /// <summary>
    /// 把菜单挂到某个元素右侧（子菜单用）。纵向对齐该元素顶部，超出底部则整体上移。
    /// 这是「子菜单向右展开」的唯一定义处 —— 别在视图里手算 Margin。
    /// </summary>
    public void AnchorRightOf(FrameworkElement item, double gap = 4)
    {
        if (Parent is not FrameworkElement host) return;

        var p = item.TranslatePoint(new Point(item.ActualWidth, 0), host);
        var hostW = host.ActualWidth;
        var hostH = host.ActualHeight;

        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = DesiredSize.Width;
        var h = DesiredSize.Height;

        var x = p.X + gap;
        var y = p.Y - 6;

        // 右侧放不下就翻到左边：总比被裁掉好
        if (x + w > hostW - 8) x = Math.Max(8, p.X - item.ActualWidth - w - gap);
        if (y + h > hostH - 8) y = Math.Max(8, hostH - h - 8);

        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(x, y, 0, 0);
    }
}
