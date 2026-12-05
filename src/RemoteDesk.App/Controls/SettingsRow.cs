using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 设置页的一行：行首 20px 图标 + 标题 + 副标题 + 右侧控件。
///
/// 抽成控件不是为了少写 XAML，是为了让「图标规范」只有一处实现：
///   · 图标 20px（设置页行首档），线宽按 20 反算成 2.1，不随主题变
///   · 图标色恒为 #646A73 一类的次级色，**不随开关状态变色**——
///     规范明确写了「设置页行首图标不随 Switch 状态变色」，
///     如果每行自己写 TextBlock，这条几乎必然被写漏
///   · 行间距、分隔线、最小高度都固定，避免四行里有三行对齐、一行差 2px
/// </summary>
public class SettingsRow : ContentControl
{
    // 不要写 DefaultStyleKeyProperty.OverrideMetadata。
    //
    // 那行会让 WPF 去 Themes/Generic.xaml 找默认样式 —— 本项目没有那个文件，
    // 所有控件样式都在 Themes/*.xaml 里由 App.xaml 合并成普通资源字典。
    // 于是模板从未应用，而 ContentControl 没有模板时一旦渲染内容就抛异常：
    // 「初始化 RemoteDesk.App.Controls.SettingsRow 时引发了异常」。
    //
    // 不写 metadata，就回到常规资源查找链，命中 Controls.Settings.xaml 里的隐式样式。

    public static readonly DependencyProperty IconPathProperty = DependencyProperty.Register(
        nameof(IconPath), typeof(string), typeof(SettingsRow), new PropertyMetadata(null));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingsRow), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsRow), new PropertyMetadata(null));

    /// <summary>24×24 网格上的路径数据。</summary>
    public string? IconPath
    {
        get => (string?)GetValue(IconPathProperty);
        set => SetValue(IconPathProperty, value);
    }

    /// <summary>有图标时才显示图标列。模板用它收起整列，避免行首留一个 20px 空洞。</summary>
    public bool HasIcon => !string.IsNullOrEmpty(IconPath);

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>没有副标题时收起那一行，避免留出 20px 空洞。</summary>
    public bool HasDescription => !string.IsNullOrEmpty(Description);
}

/// <summary>行与行之间的分隔线。规范：分割线不参与任何过渡，保持静态。</summary>
public class RowSeparator : Control
{
    // 同 SettingsRow：不覆写 DefaultStyleKey，否则会去不存在的 Themes/Generic.xaml 找样式。
}
