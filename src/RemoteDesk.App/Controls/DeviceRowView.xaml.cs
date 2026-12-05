using System.Windows;
using System.Windows.Controls;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 侧边栏的一行。
///
/// 三态（悬停 / 选中 / 按压）由 Controls.xaml 的 DeviceRow 模板负责；
/// 这里只负责一件事：把「行的状态」暴露成依赖属性，让内部图标能跟着变色。
/// 规范要求选中态**同时**改变三处——图标变蓝、背景变浅蓝、左侧 2px 蓝条——
/// 只改颜色是不合格的（色弱用户无法分辨），所以图标着色必须由行状态驱动。
/// </summary>
public partial class DeviceRowView : UserControl
{
    public static readonly DependencyProperty IsRowSelectedProperty = DependencyProperty.Register(
        nameof(IsRowSelected), typeof(bool), typeof(DeviceRowView),
        new PropertyMetadata(false));

    public static readonly DependencyProperty IsRowOnlineProperty = DependencyProperty.Register(
        nameof(IsRowOnline), typeof(bool), typeof(DeviceRowView),
        new PropertyMetadata(false));

    public DeviceRowView() => InitializeComponent();

    /// <summary>由 ListBoxItem 的 IsSelected 单向绑定过来。</summary>
    public bool IsRowSelected
    {
        get => (bool)GetValue(IsRowSelectedProperty);
        set => SetValue(IsRowSelectedProperty, value);
    }

    public bool IsRowOnline
    {
        get => (bool)GetValue(IsRowOnlineProperty);
        set => SetValue(IsRowOnlineProperty, value);
    }
}
