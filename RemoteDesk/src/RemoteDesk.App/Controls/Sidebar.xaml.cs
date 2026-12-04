using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using RemoteDesk.App.Themes;
using RemoteDesk.App.ViewModels;

namespace RemoteDesk.App.Controls;

public partial class Sidebar : UserControl
{
    private bool _skeletonRunning;

    public Sidebar() => InitializeComponent();

    public event Action? RefreshRequested;
    public event Action? ConnectByCodeRequested;
    public event Action? SettingsRequested;
    public event Action? LogoutRequested;
    public event Action<DeviceRowViewModel>? DeviceActivated;

    /// <summary>
    /// 列表数据变化后重新填充。数量少（一般个位数），不做虚拟化。
    /// </summary>
    public void SetDevices(IEnumerable<DeviceRowViewModel> rows, string? selfDeviceId)
    {
        StopSkeleton();

        var items = rows.Where(r => r.DeviceId != selfDeviceId).ToList();
        var previous = (DeviceList.SelectedItem as DeviceRowViewModel)?.DeviceId;

        DeviceList.ItemsSource = items;

        // 重建 ItemsSource 会清掉选中态。保持原选中（刷新不该让用户重新点一次），
        // 选不回来才退回到第一项。
        if (previous is not null && items.FirstOrDefault(r => r.DeviceId == previous) is { } keep)
            DeviceList.SelectedItem = keep;
        else if (items.Count > 0)
            DeviceList.SelectedIndex = 0;

        EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 品牌区第二行：一行就能判断「要不要现在去连」。
        // 不写「共 N 台设备」——台数不是决策依据，在线数是。
        if (items.Count == 0)
        {
            OnlineSummary.Text = "还没有设备";
        }
        else
        {
            var online = items.Count(r => r.Online);
            OnlineSummary.Text = online > 0
                ? $"{online} 台在线，共 {items.Count} 台"
                : $"{items.Count} 台设备，均不在线";
        }
    }

    /// <summary>首次拉列表：展示骨架屏。已经有数据时不要调它，否则会闪。</summary>
    public void ShowSkeleton()
    {
        if (_skeletonRunning) return;
        _skeletonRunning = true;
        Skeleton.Visibility = Visibility.Visible;

        // 三条错开 120ms 起跑：同步扫会显得像一整块在动，错开后像「三行各自加载」
        var sheens = new[] { SkeletonSheen0, SkeletonSheen1, SkeletonSheen2 };
        for (var i = 0; i < sheens.Length; i++)
        {
            if (Motion.Reduced) { sheens[i].Opacity = 0.35; continue; }

            var anim = new DoubleAnimation(-1, 1.4, new Duration(TimeSpan.FromMilliseconds(1400)))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = Motion.Linear,
                BeginTime = TimeSpan.FromMilliseconds(i * 120),
            };
            var tt = new System.Windows.Media.TranslateTransform(-1, 0);
            sheens[i].RenderTransform = tt;
            tt.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, anim);
        }
    }

    public void StopSkeleton()
    {
        if (!_skeletonRunning) return;
        _skeletonRunning = false;

        foreach (var s in new[] { SkeletonSheen0, SkeletonSheen1, SkeletonSheen2 })
        {
            if (s.RenderTransform is System.Windows.Media.TranslateTransform tt)
                tt.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
        }
        Skeleton.Visibility = Visibility.Collapsed;
    }

    public void SetUser(string? username)
    {
        UserNameText.Text = username ?? "未登录";
        AvatarText.Text = string.IsNullOrEmpty(username)
            ? "—"
            : username.Trim()[..1].ToUpperInvariant();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();

    private void OnConnectByCodeClick(object sender, RoutedEventArgs e) => ConnectByCodeRequested?.Invoke();

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void OnLogoutClick(object sender, RoutedEventArgs e) => LogoutRequested?.Invoke();

    private void OnDeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceList.SelectedItem is DeviceRowViewModel vm)
            DeviceActivated?.Invoke(vm);
    }

    /// <summary>选中指定设备的行（例如从「最近连接」点进来）。</summary>
    public void SelectDevice(string deviceId)
    {
        if (DeviceList.ItemsSource is not IEnumerable<DeviceRowViewModel> items) return;
        var target = items.FirstOrDefault(r => r.DeviceId == deviceId);
        if (target is not null) DeviceList.SelectedItem = target;
    }

    public DeviceRowViewModel? Selected => DeviceList.SelectedItem as DeviceRowViewModel;
}
