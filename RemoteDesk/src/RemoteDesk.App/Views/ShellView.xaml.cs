using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.App.ViewModels;

namespace RemoteDesk.App.Views;

public partial class ShellView : UserControl
{
    private readonly ShellViewModel _vm = new();
    private bool _skeletonRunning;

    // 设备在线状态靠服务端 last_seen_at 判定，会随时间变化。
    // 早期版本只在进入页面时拉一次：对方上线后这里不刷新，用户得等几分钟。
    // 现在 5 秒轮询：配合服务端 10s 心跳 / 30s 离线阈值，
    // 「对方上线」最坏 10s + 5s = 15s 内可见，「对方下线」最坏 30s + 5s = 35s 内可见。
    // 轮询走 silent 模式：在线集合没变就完全不动 UI，5 秒一次几乎没有开销。
    private readonly System.Windows.Threading.DispatcherTimer _refreshTimer =
        new() { Interval = TimeSpan.FromSeconds(5) };

    public ShellView()
    {
        InitializeComponent();
        DataContext = _vm;

        _refreshTimer.Tick += async (_, _) =>
        {
            // 轮询用 silent：在线上集合没变时不动 UI，避免 5 秒一次重建列表容器。
            // 不再因 Busy 跳过：Busy 只用于首次加载骨架屏，不能让它挡住在线状态更新。
            await _vm.RefreshAsync(silent: true);
        };

        Loaded += OnLoaded;
        Unloaded += (_, _) => _refreshTimer.Stop();

        SidebarControl.RefreshRequested += async () => await _vm.RefreshAsync();
        SidebarControl.ConnectByCodeRequested += () => ConnectByCodeRequested?.Invoke();
        SidebarControl.SettingsRequested += () => SettingsRequested?.Invoke();
        SidebarControl.LogoutRequested += () => LogoutRequested?.Invoke();
        SidebarControl.DeviceActivated += OnDeviceActivated;

        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.Selected) or nameof(ShellViewModel.HasSelection))
                UpdatePreview();
        };

        // 空状态悬停：边框在模板里变蓝，这里补「底板 + 图标」两个通道。
        // 规范要求状态变化至少两个通道同时表达，只有边框变色合格度不够。
        EmptyStateButton.MouseEnter += (_, _) => SetEmptyStateHover(true);
        EmptyStateButton.MouseLeave += (_, _) => SetEmptyStateHover(false);

        // 预览卡上浮由内容区的鼠标进出驱动
        PreviewContent.MouseEnter += (_, _) => AnimatePreviewLift(true);
        PreviewContent.MouseLeave += (_, _) => AnimatePreviewLift(false);

        // 内容淡入：进入主界面时不要「啪」地出现
        Opacity = 0;
        Loaded += (_, _) => Motion.EnterIn(this, fromY: 6);
    }

    public event Action? ConnectByCodeRequested;
    public event Action? SettingsRequested;
    public event Action? LogoutRequested;

    /// <summary>用户要连接某台设备。参数为 null 表示「本机设备码流程」。</summary>
    public event Action<DeviceRowViewModel, bool>? ConnectRequested;

    /// <summary>用户要打开某个扩展功能的独立窗口。</summary>
    public event Action<DeviceRowViewModel, ShellTool>? ToolRequested;

    public enum ShellTool { Terminal, Files }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SidebarControl.SetUser(_vm.Username);
        await _vm.RefreshAsync();
        SidebarControl.SetDevices(_vm.Devices, _vm.SelfDeviceId);
        UpdatePreview();
        _refreshTimer.Start();
    }

    /// <summary>外部（登录后）刷新：重建列表并保持选中。</summary>
    public async Task ReloadAsync()
    {
        SidebarControl.SetUser(_vm.Username);
        await _vm.RefreshAsync();
        SidebarControl.SetDevices(_vm.Devices, _vm.SelfDeviceId);
        UpdatePreview();
    }

    private void OnDeviceActivated(DeviceRowViewModel row)
    {
        _vm.Selected = row;
    }

    /// <summary>空状态整块可点：与「输入设备码」同一入口，减少一次寻找。</summary>
    private void OnEmptyStateClick(object sender, RoutedEventArgs e) => ConnectByCodeRequested?.Invoke();

    /// <summary>
    /// 空状态悬停：底板 150ms 浅灰→浅蓝，图标同色变主色。
    /// 用 ColorAnimation 而不是直切 Brush，否则 150ms 内会「跳色」。
    /// </summary>
    private void SetEmptyStateHover(bool on)
    {
        // 常态：白底 + 强调线边框 + 主色「+」；悬停：浅蓝底 + 同一根线，但整块更亮。
        // 底板常态用 Surface（白）而不是 SurfaceSunken —— 它坐在 SurfaceSunken
        // 的卡里，用下沉色会和卡底糊成一片，看不出那里有个底板。
        var plate = (SolidColorBrush)FindResource(on ? "AccentSoft" : "Surface");

        EmptyPlusPlate.Background = plate;
        EmptyPlusPlate.BorderBrush = (SolidColorBrush)FindResource(on ? "Accent" : "AccentLine");
        EmptyPlusIcon.Stroke = (SolidColorBrush)FindResource("Accent");

        if (Motion.Reduced) return;

        // 图标缩放：1 → 1.06，只在悬停时略微「抬起」，不改布局。
        // 缩放已经说明了「这里可以点」，所以「+」本身的颜色不再变 ——
        // 同一次悬停里改两个属性，观感是「闪」，不是「响应」。
        var scale = Motion.ScaleOf(EmptyPlusIcon);
        var to = on ? 1.06 : 1.0;
        var d = new Duration(TimeSpan.FromMilliseconds(150));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, d) { EasingFunction = Motion.EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, d) { EasingFunction = Motion.EaseOut });
    }

    /// <summary>
    /// 切换预览。空 → 有内容用交叉淡入（8px 方向位移），
    /// 有 → 有只更新文字，不做动画：同一屏内换信息不该有「换页」感。
    /// </summary>
    private void UpdatePreview()
    {
        var row = _vm.Selected;
        var has = row is not null;

        if (!has)
        {
            if (EmptyStateButton.Visibility != Visibility.Visible)
                Motion.CrossFade(PreviewContent, EmptyStateButton, offsetPx: 8, forward: false);
            return;
        }

        var wasEmpty = EmptyStateButton.Visibility == Visibility.Visible;
        PreviewDeviceName.Text = row!.Name;
        PreviewDeviceMeta.Text = row.Online ? "在线，可以立即连接" : "当前离线，无法连接";
        PreviewDeviceMeta.Foreground = row.Online
            ? (Brush)FindResource("TextSecondary")
            : (Brush)FindResource("TextTertiary");

        TitleText.Text = row.Name;
        SubtitleText.Text = row.Online ? "对方在线，连接后会请求建立加密通道。" : "对方离线，请确认被控端已运行。";

        EnterButton.IsEnabled = row.Online && row.AllowView;
        EnterButtonText.Text = row.Online ? "进入桌面" : "对方离线";

        if (wasEmpty) Motion.CrossFade(EmptyStateButton, PreviewContent, offsetPx: 8, forward: true);

        StartSkeleton();
    }

    /// <summary>
    /// 骨架屏高光。1.4s 一轮、线性、无限循环。
    /// 高光宽度取容器宽度，用 TranslateTransform 从 -1 扫到 1（相对自身宽度），
    /// 这样不同窗口宽度下速度一致，不会「大屏扫得飞快」。
    /// </summary>
    private void StartSkeleton()
    {
        if (_skeletonRunning) return;
        _skeletonRunning = true;
        SkeletonLayer.Visibility = Visibility.Visible;
        PreviewImage.Opacity = 0;

        if (Motion.Reduced) { SkeletonSheenRect.Opacity = 0.3; return; }

        var anim = new DoubleAnimation(-1, 1.4, new Duration(TimeSpan.FromMilliseconds(1400)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = Motion.Linear,
        };
        SheenShift.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    /// <summary>收到首帧画面时调用：停骨架屏，画面淡入。</summary>
    public void ShowPreviewFrame(ImageSource frame)
    {
        PreviewImage.Source = frame;
        if (!_skeletonRunning) return;
        _skeletonRunning = false;
        SheenShift.BeginAnimation(TranslateTransform.XProperty, null);

        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = Motion.EaseOut,
        };
        var fadeOut = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = Motion.EaseOut,
        };
        fadeOut.Completed += (_, _) => SkeletonLayer.Visibility = Visibility.Collapsed;
        PreviewImage.BeginAnimation(OpacityProperty, fade);
        SkeletonLayer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnEnterClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } row) return;
        if (!row.Online) { ShakeButton(EnterButton); return; }
        ConnectRequested?.Invoke(row, false);
    }

    private void OnViewOnlyClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } row) { ShakeButton(ToolView); return; }
        ConnectRequested?.Invoke(row, true);
    }

    private void OnControlClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } row) { ShakeButton(ToolControl); return; }
        ConnectRequested?.Invoke(row, false);
    }

    private void OnTerminalClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } row) { ShakeButton(ToolTerminal); return; }
        if (!row.AllowTerminal) { ShowInlineError("对方未开启远程终端权限，请让对方在设置里开启。"); ShakeButton(ToolTerminal); return; }
        ToolRequested?.Invoke(row, ShellTool.Terminal);
    }

    private void OnFilesClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } row) { ShakeButton(ToolFiles); return; }
        if (!row.AllowFile) { ShowInlineError("对方未开启文件传输权限，请让对方在设置里开启。"); ShakeButton(ToolFiles); return; }
        ToolRequested?.Invoke(row, ShellTool.Files);
    }

    /// <summary>
    /// 错误就地显示 + 抖动，不弹 toast。规范要求「失败用 shake，水平 ±3px，原地显示原因」。
    /// </summary>
    private void ShowInlineError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        Motion.Shake(ErrorText);
    }

    private static void ShakeButton(FrameworkElement el) => Motion.Shake(el);

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.SelfCode)) return;
        try
        {
            Clipboard.SetText(_vm.SelfCode);
            // 成功不弹 toast，只做一次脉冲
            Motion.Pulse(CopyCodeButton);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ShowInlineError("复制失败：剪贴板被其他程序占用，请重试。");
        }
    }

    private void OnChangePasswordClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    /// <summary>
    /// 预览卡悬停：卡片上浮 2px。规范要求 200ms ease-out，
    /// 且只在卡片外部留白充足时使用——这里卡片下方有 20px 间距、右侧有 32px 边距，
    /// 满足条件；位移用 RenderTransform，不触发重排。
    /// </summary>
    private void AnimatePreviewLift(bool up)
    {
        if (Motion.Reduced) return;
        var tt = Motion.TranslateOf(PreviewContent);
        var to = up ? -2.0 : 0.0;
        var anim = new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(200)))
        {
            EasingFunction = Motion.EaseOut,
        };
        tt.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    /// <summary>「进入桌面」按钮悬停：箭头右移 2px。纯视觉，不改变布局。</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var inside = EnterButton.IsMouseOver;
        var target = inside ? 2.0 : 0.0;
        if (Math.Abs(ArrowShift.X - target) < 0.01) return;
        ArrowShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(target, new Duration(TimeSpan.FromMilliseconds(150)))
            { EasingFunction = Motion.EaseOut });
    }

    public void ShowStatus(string text) => _vm.StatusText = text;

    public void ShowError(string text)
    {
        _vm.ErrorText = text;
        ShowInlineError(text);
    }
}
