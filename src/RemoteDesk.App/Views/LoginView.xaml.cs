using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Api;

namespace RemoteDesk.App.Views;

public partial class LoginView : UserControl
{
    private bool _isRegisterMode;
    private bool _busy;

    public LoginView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Motion.EnterIn(this, fromY: 10);
            UsernameBox.Focus();
            ServerHint.Text = "服务器 " + AppServices.Api.BaseUrl;
        };
    }

    public event Action? LoggedIn;
    public event Action? CodeConnectRequested;
    /// <summary>
    /// 登录页上的「服务器设置」入口。目前主窗口直接把它忽略掉，
    /// 但事件保留：没有它，用户在登录页连不上服务器时就没有任何改地址的路径。
    /// 触发点见 OnSettingsClick。
    /// </summary>
    public event Action? SettingsRequested;

    /// <summary>点服务器提示：去改地址。连不上服务器时这是唯一的出路。</summary>
    private void OnSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void OnSwitchModeClick(object sender, RoutedEventArgs e)
    {
        _isRegisterMode = !_isRegisterMode;
        ApplyMode(animate: true);
    }

    /// <summary>
    /// 切换登录/注册。标题交叉淡入（8px 位移，200ms），表单字段不变，
    /// 所以不做整页切换 —— 换一种模式不该让用户重新找输入框。
    /// </summary>
    private void ApplyMode(bool animate)
    {
        HeadingText.Text = _isRegisterMode ? "注册" : "登录";
        SubheadingText.Text = _isRegisterMode
            ? "注册后即可在多台设备间互相远程"
            : "登录后可以与同账号下的设备互相远程";
        SubmitLabel.Text = _isRegisterMode ? "注册并登录" : "登录";
        SwitchModeText.Text = _isRegisterMode ? "已有账号？直接登录" : "没有账号？注册一个";
        PasswordBox.Tag = _isRegisterMode ? "至少 8 位，包含字母与数字" : "密码";
        HideError();

        if (!animate || Motion.Reduced) return;
        var sb = new Storyboard();
        foreach (var t in new FrameworkElement[] { HeadingText, SubheadingText, SubmitButton })
        {
            var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180)))
            { EasingFunction = Motion.EaseOut };
            Storyboard.SetTarget(fade, t);
            Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
            t.Opacity = 0;
            sb.Children.Add(fade);
        }
        sb.Begin();
    }

    private void OnFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _ = SubmitAsync(); }
    }

    private void OnSubmitClick(object sender, RoutedEventArgs e) => _ = SubmitAsync();

    private async Task SubmitAsync()
    {
        if (_busy) return;

        var user = UsernameBox.Text.Trim();
        var pass = PasswordBox.Password;

        if (user.Length < 3) { Fail("用户名至少 3 个字符"); return; }
        if (pass.Length < 8) { Fail("密码至少 8 位"); return; }

        SetBusy(true);
        HideError();

        try
        {
            if (_isRegisterMode)
                await AppServices.Auth.RegisterAsync(user, pass).ConfigureAwait(true);
            else
                await AppServices.Auth.LoginAsync(user, pass).ConfigureAwait(true);

            AppLog.Info($"{( _isRegisterMode ? "注册" : "登录")}成功：{user}");
            // Presence.RegisterAsync 内部会按 pair.User 的账号切换专属设备身份再注册
            await AppServices.Presence.RegisterAsync().ConfigureAwait(true);

            SetBusy(false);
            Motion.Pulse(SubmitButton);
            LoggedIn?.Invoke();
        }
        catch (ApiException ex)
        {
            SetBusy(false);
            Fail(ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            AppLog.Error("登录失败", ex);
            SetBusy(false);
            Fail("无法连接服务器，请检查网络或服务器地址");
        }
    }

    /// <summary>失败：原地显示 + 抖动。不弹 MessageBox —— 弹窗会打断输入节奏。</summary>
    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        Motion.Shake(ErrorText);
        Motion.Shake(SubmitButton);
    }

    private void HideError() => ErrorText.Visibility = Visibility.Collapsed;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SubmitButton.IsEnabled = !busy;
        SubmitLabel.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        SubmitSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SwitchModeButton.IsEnabled = !busy;
        UsernameBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;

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

    private void OnCodeClick(object sender, RoutedEventArgs e)
    {
        if (Motion.Reduced) CodeConnectRequested?.Invoke();
        else
        {
            // 轻层弹层：这里用页面级切换（由外部路由处理），故直接触发
            CodeConnectRequested?.Invoke();
        }
    }

    public void ShowServer(string url) => ServerHint.Text = "服务器 " + url;
}
