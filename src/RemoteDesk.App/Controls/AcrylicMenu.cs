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
    /// 把子菜单贴到父菜单某一项的右侧（v1.2.63 重写）。
    ///
    /// 旧实现直接对根容器求 item 的 TranslatePoint：父菜单刚从 Collapsed 变 Visible
    /// 的几帧里（或父菜单已被收起时定时器晚到触发），菜单项没有布局坐标，
    /// TranslatePoint 返回 (0,0) 脏值，子菜单被钳位到窗口左上角——这就是
    /// 「悬停发送组合键子菜单跳到左上角」的根因。
    /// 现在横坐标以父菜单自己的 Margin 为基准（那是 <see cref="Anchor"/> 亲手设置的，
    /// 永远可信），纵坐标取 item 相对父菜单的偏移。父菜单未完成布局（ActualWidth=0）
    /// 时直接不动，绝不用脏值覆盖 —— 子菜单与父菜单在几何上不可能再分离。
    /// </summary>
    public void AnchorRightOf(FrameworkElement item, FrameworkElement parentMenu, double gap = 4)
    {
        if (Parent is not FrameworkElement host) return;
        if (item is null || parentMenu is null) return;
        if (parentMenu.ActualWidth <= 0) return; // 父菜单还没布局：保持原位，等下次锚定

        var hostW = host.ActualWidth;
        var hostH = host.ActualHeight;

        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = DesiredSize.Width;
        var h = DesiredSize.Height;

        var menuW = parentMenu.ActualWidth;
        var baseX = parentMenu.Margin.Left;
        var baseY = parentMenu.Margin.Top;

        // item 相对父菜单的纵向偏移；链路短（item → StackPanel → 父菜单），布局后永远准确
        var itemY = item.TranslatePoint(new Point(0, 0), parentMenu).Y;

        var x = baseX + menuW + gap;
        var y = baseY + itemY - 6;

        // 右侧放不下就翻到父菜单左边：总比被裁掉好
        if (x + w > hostW - 8) x = Math.Max(8, baseX - w - gap);
        if (y + h > hostH - 8) y = Math.Max(8, hostH - h - 8);
        if (y < 8) y = 8;

        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(x, y, 0, 0);
    }
}
