using System.Windows;
using System.Windows.Controls;

namespace RemoteDesk.App.Controls;

/// <summary>
/// PasswordBox.Password 不是依赖属性，不能直接参与 Trigger / 绑定。
/// 本附加属性在 PasswordChanged 时把「是否有输入」投影成依赖属性，
/// 供占位符（Placeholder）按输入状态显隐 —— 空时显示、输入后隐藏。
/// 用法：在 PasswordBox 上设 TrackInput="True"，模板里对 HasText 做 Trigger。
/// </summary>
public static class PasswordBoxHelper
{
    /// <summary>只读投影：当前密码框是否有输入。</summary>
    public static readonly DependencyProperty HasTextProperty = DependencyProperty.RegisterAttached(
        "HasText", typeof(bool), typeof(PasswordBoxHelper),
        new PropertyMetadata(false));

    public static bool GetHasText(DependencyObject obj) => (bool)obj.GetValue(HasTextProperty);
    public static void SetHasText(DependencyObject obj, bool value) => obj.SetValue(HasTextProperty, value);

    /// <summary>开启跟踪：设 True 时订阅 PasswordChanged 并同步 HasText。</summary>
    public static readonly DependencyProperty TrackInputProperty = DependencyProperty.RegisterAttached(
        "TrackInput", typeof(bool), typeof(PasswordBoxHelper),
        new PropertyMetadata(false, OnTrackInputChanged));

    public static bool GetTrackInput(DependencyObject obj) => (bool)obj.GetValue(TrackInputProperty);
    public static void SetTrackInput(DependencyObject obj, bool value) => obj.SetValue(TrackInputProperty, value);

    private static void OnTrackInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box) return;
        if ((bool)e.NewValue)
        {
            box.PasswordChanged -= OnPasswordChanged;
            box.PasswordChanged += OnPasswordChanged;
            SetHasText(box, box.Password.Length > 0);
        }
        else
        {
            box.PasswordChanged -= OnPasswordChanged;
        }
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box)
            SetHasText(box, box.Password.Length > 0);
    }
}
