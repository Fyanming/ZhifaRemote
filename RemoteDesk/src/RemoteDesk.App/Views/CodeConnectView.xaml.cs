using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Api;

namespace RemoteDesk.App.Views;

public partial class CodeConnectView : UserControl
{
    private bool _busy;

    public CodeConnectView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Motion.EnterIn(this, fromY: 10);
            CodeBox.Focus();
            LoadRecent();
        };
    }

    public event Action? BackRequested;

    /// <summary>授权成功，带票据信息交给上层去建会话。</summary>
    public event Action<ConnectTarget>? Authorized;

    private void LoadRecent()
    {
        var codes = Settings.Current.RecentCodes;
        if (codes.Count == 0) return;
        RecentPanel.Visibility = Visibility.Visible;
        RecentList.ItemsSource = codes;
    }

    /// <summary>
    /// 输入时自动加空格：<c>123 456 789</c>。用户眼睛更好核对，
    /// 但底层永远只取数字，所以粘贴带空格的码也不会出错。
    /// </summary>
    private void OnCodeChanged(object sender, TextChangedEventArgs e)
    {
        var digits = new string(CodeBox.Text.Where(char.IsDigit).ToArray());
        if (digits.Length > 9) digits = digits[..9];

        var formatted = digits.Length <= 3 ? digits
            : digits.Length <= 6 ? $"{digits[..3]} {digits[3..]}"
            : $"{digits[..3]} {digits[3..6]} {digits[6..]}";

        if (formatted != CodeBox.Text)
        {
            CodeBox.Text = formatted;
            CodeBox.CaretIndex = formatted.Length;
        }

        CodeHint.Text = digits.Length == 9 ? "格式正确" : $"还需要 {9 - digits.Length} 位";
        CodeHint.Foreground = digits.Length == 9
            ? (System.Windows.Media.Brush)FindResource("TextTertiary")
            : (System.Windows.Media.Brush)FindResource("TextTertiary");

        if (digits.Length == 9 && string.IsNullOrEmpty(PassBox.Password))
            PassBox.Focus();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = ConnectAsync();
    }

    private void OnConnectClick(object sender, RoutedEventArgs e) => _ = ConnectAsync();

    private async Task ConnectAsync()
    {
        if (_busy) return;

        var code = new string(CodeBox.Text.Where(char.IsDigit).ToArray());
        var pass = PassBox.Password;

        if (code.Length != 9) { Fail("设备码应为 9 位数字"); Motion.Shake(CodeBox); return; }
        if (pass.Length == 0) { Fail("请输入该设备的连接密码"); Motion.Shake(PassBox); return; }

        SetBusy(true);
        HideError();

        try
        {
            var target = await AppServices.Linker.FromCodeAsync(code, pass).ConfigureAwait(true);
            if (!RememberBox.IsChecked!.Value)
                Settings.Current.RecentCodes.Remove(DeviceLinker.FormatCode(code));

            SetBusy(false);
            Motion.Pulse(ConnectButton);
            Authorized?.Invoke(target);
        }
        catch (ApiException ex)
        {
            SetBusy(false);
            Fail(ex.FriendlyMessage);
            // 密码错通常要重输，把焦点放回密码框
            if (ex.Status is 401 or 403) { PassBox.Clear(); PassBox.Focus(); }
        }
        catch (Exception ex)
        {
            AppLog.Error("设备码连接失败", ex);
            SetBusy(false);
            Fail("无法连接服务器，请检查网络");
        }
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        Motion.Shake(ErrorText);
    }

    private void HideError() => ErrorText.Visibility = Visibility.Collapsed;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ConnectButton.IsEnabled = !busy;
        ConnectLabel.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        ConnectSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CodeBox.IsEnabled = !busy;
        PassBox.IsEnabled = !busy;

        if (busy && !Motion.Reduced)
        {
            SpinnerRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(800)))
                { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            SpinnerRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        }
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string code })
        {
            CodeBox.Text = code;
            CodeBox.CaretIndex = CodeBox.Text.Length;
            PassBox.Focus();
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
}
