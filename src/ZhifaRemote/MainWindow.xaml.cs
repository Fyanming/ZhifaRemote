using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using ZhifaRemote.Controls;
using ZhifaRemote.Models;
using ZhifaRemote.Services;
using ZhifaRemote.Services.Cloud;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Point = System.Windows.Point;

namespace ZhifaRemote;

public partial class MainWindow : Window
{
    private readonly MainController _controller;
    private readonly ObservableCollection<string> _logs = new();
    private readonly ObservableCollection<TransferItem> _transfers = new();
    private readonly ObservableCollection<RemoteDevice> _devices = new();
    private readonly Dictionary<int, TransferItem> _transferById = new();
    private readonly AppSettingsService _settingsService = new();
    private readonly Stopwatch _dynamicClock = new();
    private static readonly Color[] DynamicPalette =
    {
        Color.FromRgb(0xF7, 0xF4, 0xEF),
        Color.FromRgb(0xE3, 0xD7, 0xC4),
        Color.FromRgb(0xC9, 0xA9, 0x82),
        Color.FromRgb(0xF2, 0xED, 0xE4)
    };
    private AppSettings _appSettings = new();
    private LinearGradientBrush? _dynamicBrush;
    private RemoteWindow? _remoteWindow;
    private bool _initialized;
    private bool _syncingBackgroundUi;
    private bool _lightStreamMode;
    private bool _authenticating;
    private double _dynamicSpeed = 1;

    public MainWindow()
    {
        _appSettings = _settingsService.Load();
        _controller = new MainController(Dispatcher, _appSettings.ServerUrl);
        InitializeComponent();
        LogList.ItemsSource = _logs;
        TransfersList.ItemsSource = _transfers;
        DeviceList.ItemsSource = _devices;
        _controller.Log += AddLog;
        _controller.ServerStateChanged += UpdateServerStatus;
        _controller.ClientStateChanged += UpdateClientStatus;
        _controller.RemoteWindowRequested += CreateRemoteWindow;
        _controller.TransferChanged += OnTransferChanged;
        _controller.Cloud.DevicesChanged += OnDevicesChanged;
        _controller.Cloud.IncomingRequested += OnIncomingRequested;
        _controller.Cloud.AuthExpired += OnAuthExpired;
        Loaded += OnLoaded;
        Closed += OnClosed;
        _initialized = true;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        MainFrame.SizeChanged += MainFrame_OnSizeChanged;
        UpdateMainFrameClip();
        SyncBackgroundUi();
        ApplyBackgroundSettings();
        PlayEntranceAnimation();
        RefreshAudioStatus();
        ServerUrlBox.Text = _appSettings.ServerUrl;
        LoginDeviceBox.Text = _controller.Account.DeviceName;
        LoginUserBox.Text = _controller.Account.Username ?? "";
        UpdateAccountUi();
        UpdateServerStatus();
        UpdateDeviceHint();
        await TryAutoLoginAsync();
    }

    private void PlayEntranceAnimation()
    {
        var cards = new FrameworkElement[]
        {
            ConnectionCard, AudioCard, ModeCard, QualityCard, FileCard, LogCard
        };
        for (var i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            card.Opacity = 0;
            card.RenderTransform = new TranslateTransform(0, 14);
            var storyboard = new Storyboard
            {
                BeginTime = TimeSpan.FromMilliseconds(i * 40)
            };
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var slide = new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));
            Storyboard.SetTargetProperty(slide, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));
            storyboard.Children.Add(fade);
            storyboard.Children.Add(slide);
            storyboard.Begin(card);
        }
    }

    // ---------- 登录 / 注册 ----------

    private async Task TryAutoLoginAsync()
    {
        if (!await _controller.Account.LoadAsync())
        {
            ShowLogin("登录后即可在任意网络下远控同账号设备");
            return;
        }
        UpdateAccountUi();
        LoginOverlay.Visibility = Visibility.Collapsed;
        await _controller.StartServerAsync();
        UpdateServerStatus();
    }

    private void ShowLogin(string message)
    {
        LoginStatusText.Text = message;
        LoginOverlay.Visibility = Visibility.Visible;
        SetAuthBusy(false);
    }

    private void SetAuthBusy(bool busy)
    {
        _authenticating = busy;
        LoginButton.IsEnabled = !busy;
        RegisterButton.IsEnabled = !busy;
    }

    private void UpdateAccountUi()
    {
        var signedIn = _controller.Account.IsSignedIn;
        var name = _controller.Account.Username ?? "未登录";
        var code = _controller.Account.DeviceCode ?? "";
        AccountText.Text = signedIn ? $"{name} · {code}" : "未登录";
        AccountNameText.Text = signedIn ? name : "未登录";
        DeviceCodeText.Text = code.Length > 0 ? $"设备码 {code}" : "登录后自动分配设备码";
        SignOutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
        => await AuthenticateAsync(register: false);

    private async void RegisterButton_Click(object sender, RoutedEventArgs e)
        => await AuthenticateAsync(register: true);

    private async Task AuthenticateAsync(bool register)
    {
        if (_authenticating) return;
        var url = ServerUrlBox.Text.Trim();
        var username = LoginUserBox.Text.Trim();
        var password = LoginPasswordBox.Password;
        var deviceName = LoginDeviceBox.Text.Trim();
        if (url.Length == 0 || username.Length == 0 || password.Length == 0)
        {
            LoginStatusText.Text = "请填写服务端地址、用户名与密码";
            return;
        }
        if (deviceName.Length == 0)
        {
            deviceName = Environment.MachineName;
            LoginDeviceBox.Text = deviceName;
        }

        SetAuthBusy(true);
        LoginStatusText.Text = register ? "正在注册并登录…" : "正在登录…";
        try
        {
            _controller.Cloud.SetServerUrl(url);
            var call = register
                ? _controller.Cloud.RegisterAsync(username, password, deviceName, CancellationToken.None)
                : _controller.Cloud.LoginAsync(username, password, deviceName, CancellationToken.None);
            await call;

            _appSettings.ServerUrl = _controller.Cloud.ServerUrl;
            SaveSettings();
            UpdateAccountUi();
            LoginOverlay.Visibility = Visibility.Collapsed;
            SetAuthBusy(false);
            AddLog(register ? $"注册成功，欢迎 {username}" : $"{username} 已登录");

            // 被控端服务随软件启动：登录成功即自动开启
            await _controller.StartServerAsync();
            UpdateServerStatus();
        }
        catch (CloudException ex)
        {
            LoginStatusText.Text = ex.Message;
            SetAuthBusy(false);
        }
        catch (Exception ex)
        {
            LoginStatusText.Text = $"操作失败：{ex.Message}";
            SetAuthBusy(false);
        }
    }

    private void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        _controller.StopServer();
        _controller.Cloud.SignOut();
        _devices.Clear();
        UpdateAccountUi();
        UpdateServerStatus();
        UpdateDeviceHint();
        LoginPasswordBox.Clear();
        ShowLogin("已退出登录");
    }

    private void OnAuthExpired()
    {
        PostUi(() =>
        {
            _controller.StopServer();
            UpdateAccountUi();
            UpdateServerStatus();
            ShowLogin("登录状态已失效，请重新登录");
        });
    }

    // ---------- 设备与连接 ----------

    private void OnDevicesChanged(IReadOnlyList<RemoteDevice> devices)
    {
        PostUi(() =>
        {
            _devices.Clear();
            foreach (var device in devices) _devices.Add(device);
            UpdateDeviceHint();
        });
    }

    private void UpdateDeviceHint()
    {
        var online = _devices.Count(d => d.Online && !d.Self);
        DeviceListHintText.Text = _devices.Count == 0
            ? "登录后自动加载同账号设备"
            : online == 0 ? "同账号设备均离线" : $"{online} 台设备在线，双击即可远控";
    }

    private void OnIncomingRequested(IncomingRequest request)
        => PostUi(() => AddLog($"{request.FromName} 正在接入本机"));

    private async void RefreshDeviceButton_Click(object sender, RoutedEventArgs e)
        => await _controller.Cloud.RefreshDevicesAsync();

    private async void DeviceConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RippleButton { Tag: string deviceCode }) await ConnectDeviceAsync(deviceCode);
    }

    private async void DeviceList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DeviceList.SelectedItem is RemoteDevice device) await ConnectDeviceAsync(device.DeviceCode);
    }

    private async Task ConnectDeviceAsync(string deviceCode)
    {
        var target = _devices.FirstOrDefault(d => d.DeviceCode == deviceCode);
        if (target is { Self: true })
        {
            AddLog("无需远控本机");
            return;
        }
        if (target is { Online: false })
        {
            AddLog($"{target.Name} 当前离线");
            return;
        }
        if (!_controller.IsServerRunning)
        {
            AddLog("请先启动被控端服务或等待信令就绪");
            return;
        }
        // 同账号设备免链接密码，由服务端在会话内直接放行
        await _controller.ConnectToDeviceAsync(deviceCode, null);
        UpdateClientStatus();
    }

    private async void SaveLinkPasswordButton_Click(object sender, RoutedEventArgs e)
        => await _controller.Cloud.SetLinkPasswordAsync(LinkPasswordBox.Text.Trim());

    private async void StartHostButton_Click(object sender, RoutedEventArgs e)
    {
        await _controller.StartServerAsync();
        UpdateServerStatus();
    }

    private void StopHostButton_Click(object sender, RoutedEventArgs e)
    {
        _controller.StopServer();
        UpdateServerStatus();
    }

    private void UpdateServerStatus()
    {
        var running = _controller.IsServerRunning;
        var count = _controller.HostLinkCount;
        StartHostButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopHostButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        HostStateText.Text = running
            ? count > 0
                ? $"被控端已就绪，{count} 台设备正在远控本机"
                : "被控端已就绪，本机可被同账号设备直接远控"
            : "被控端未启动，启动后本机可被同账号设备远控";
        ConnectionDot.Fill = running
            ? (SolidColorBrush)FindResource("MintBrush")
            : (SolidColorBrush)FindResource("MutedBrush");
        ConnectionStateText.Text = !_controller.Account.IsSignedIn
            ? "待登录"
            : running ? count > 0 ? $"{count} 台远控中" : "被控中" : "未启动";
    }

    private void UpdateClientStatus()
    {
        var connected = _controller.IsClientConnected;
        ClientStateText.Text = connected && _controller.Client is { } link
            ? $"正在远控 {link.PeerLabel}（{(link.IsDirect ? "P2P 直连" : "服务端中继")}）"
            : "连接状态：空闲";
        if (!connected && _remoteWindow is not null)
        {
            _remoteWindow.Close();
            _remoteWindow = null;
        }
    }

    private void CreateRemoteWindow(RemoteWindowInfo info)
    {
        if (_remoteWindow is not null)
        {
            _remoteWindow.Close();
        }
        _remoteWindow = new RemoteWindow(_controller, info);
        _remoteWindow.Closed += (_, _) => _remoteWindow = null;
        _remoteWindow.Show();
    }

    private void OnTransferChanged(TransferItem item)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnTransferChanged(item));
            return;
        }
        if (_transferById.TryGetValue(item.Id, out var existing))
        {
            existing.Progress = item.Progress;
            existing.State = item.State;
        }
        else
        {
            _transferById[item.Id] = item;
            _transfers.Add(item);
        }
    }

    // ---------- 外观设置 ----------

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            SyncBackgroundUi();
        }
    }

    private void BackgroundMode_OnChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingBackgroundUi || !_initialized) return;
        _appSettings.BackgroundMode = BgStaticRadio.IsChecked == true
            ? BackgroundMode.Static
            : BgDynamicRadio.IsChecked == true ? BackgroundMode.Dynamic : BackgroundMode.Default;
        UpdateBackgroundSections();
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void DynamicKind_OnChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingBackgroundUi || !_initialized) return;
        _appSettings.DynamicKind = VideoRadio.IsChecked == true
            ? DynamicBackgroundKind.Video
            : StreamRadio.IsChecked == true
                ? DynamicBackgroundKind.LightStream
                : DynamicBackgroundKind.Aurora;
        UpdateDynamicSections();
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void Swatch_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is RippleButton { Tag: string hex })
        {
            _appSettings.StaticColorHex = hex;
            UpdateSwatchHighlight();
            ApplyBackgroundSettings();
            SaveSettings();
        }
    }

    private void PickImageButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择背景图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif"
        };
        if (dialog.ShowDialog(this) != true) return;
        _appSettings.StaticImagePath = dialog.FileName;
        ImagePathBox.Text = dialog.FileName;
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void ClearImageButton_Click(object sender, RoutedEventArgs e)
    {
        _appSettings.StaticImagePath = "";
        ImagePathBox.Text = "未选择图片";
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void PickVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择动态背景视频",
            Filter = "视频文件|*.mp4;*.wmv;*.avi;*.mkv;*.mov"
        };
        if (dialog.ShowDialog(this) != true) return;
        _appSettings.DynamicVideoPath = dialog.FileName;
        VideoPathBox.Text = dialog.FileName;
        VideoStatusText.Text = "循环播放";
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void ClearVideoButton_Click(object sender, RoutedEventArgs e)
    {
        _appSettings.DynamicVideoPath = "";
        VideoPathBox.Text = "未选择视频";
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void SpeedSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingBackgroundUi || !_initialized) return;
        _appSettings.AnimationSpeed = Math.Round(e.NewValue, 1);
        SpeedValueText.Text = $"{_appSettings.AnimationSpeed:0.0}x";
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void ResetBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        _appSettings = new AppSettings();
        SyncBackgroundUi();
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void SyncBackgroundUi()
    {
        _syncingBackgroundUi = true;
        BgDefaultRadio.IsChecked = _appSettings.BackgroundMode == BackgroundMode.Default;
        BgStaticRadio.IsChecked = _appSettings.BackgroundMode == BackgroundMode.Static;
        BgDynamicRadio.IsChecked = _appSettings.BackgroundMode == BackgroundMode.Dynamic;
        AuroraRadio.IsChecked = _appSettings.DynamicKind == DynamicBackgroundKind.Aurora;
        StreamRadio.IsChecked = _appSettings.DynamicKind == DynamicBackgroundKind.LightStream;
        VideoRadio.IsChecked = _appSettings.DynamicKind == DynamicBackgroundKind.Video;
        SpeedSlider.Value = _appSettings.AnimationSpeed;
        SpeedValueText.Text = $"{_appSettings.AnimationSpeed:0.0}x";
        ImagePathBox.Text = string.IsNullOrEmpty(_appSettings.StaticImagePath)
            ? "未选择图片"
            : _appSettings.StaticImagePath;
        VideoPathBox.Text = string.IsNullOrEmpty(_appSettings.DynamicVideoPath)
            ? "未选择视频"
            : _appSettings.DynamicVideoPath;
        _syncingBackgroundUi = false;
        UpdateBackgroundSections();
        UpdateDynamicSections();
        UpdateSwatchHighlight();
    }

    private void UpdateDynamicSections()
    {
        var videoSelected = VideoRadio.IsChecked == true;
        VideoPanel.Visibility = videoSelected ? Visibility.Visible : Visibility.Collapsed;
        SpeedSection.Visibility = videoSelected ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateBackgroundSections()
    {
        StaticPanel.Visibility = BgStaticRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DynamicPanel.Visibility = BgDynamicRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TitleBar.Background = _appSettings.BackgroundMode == BackgroundMode.Default
            ? new SolidColorBrush(Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF));
    }

    private void ApplyBackgroundSettings()
    {
        StopDynamicBackground();
        switch (_appSettings.BackgroundMode)
        {
            case BackgroundMode.Static:
                ApplyStaticBackground();
                break;
            case BackgroundMode.Dynamic:
                StartDynamicBackground();
                break;
            default:
                MainFrame.Background = new SolidColorBrush(Color.FromArgb(0xD9, 0xF7, 0xF4, 0xEF));
                break;
        }
    }

    private void ApplyStaticBackground()
    {
        if (!string.IsNullOrEmpty(_appSettings.StaticImagePath) && File.Exists(_appSettings.StaticImagePath))
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(_appSettings.StaticImagePath, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze();
                MainFrame.Background = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
                return;
            }
            catch
            {
            }
        }
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(_appSettings.StaticColorHex);
            MainFrame.Background = new SolidColorBrush(color);
        }
        catch
        {
            MainFrame.Background = new SolidColorBrush(Color.FromRgb(0xF7, 0xF4, 0xEF));
        }
    }

    private void StartDynamicBackground()
    {
        StopDynamicBackground();
        if (_appSettings.DynamicKind == DynamicBackgroundKind.Video)
        {
            if (!string.IsNullOrEmpty(_appSettings.DynamicVideoPath) && File.Exists(_appSettings.DynamicVideoPath))
            {
                StartVideoBackground();
                return;
            }
            VideoStatusText.Text = "未找到视频文件，已切换为极光渐变";
        }
        _lightStreamMode = _appSettings.DynamicKind == DynamicBackgroundKind.LightStream;
        _dynamicSpeed = Math.Clamp(_appSettings.AnimationSpeed, 0.3, 2.5);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop(DynamicPalette[0], 0.0));
        brush.GradientStops.Add(new GradientStop(DynamicPalette[1], 0.5));
        brush.GradientStops.Add(new GradientStop(DynamicPalette[2], 1.0));
        MainFrame.Background = brush;
        _dynamicBrush = brush;
        _dynamicClock.Restart();
        CompositionTarget.Rendering += DynamicTick;
    }

    private void StopDynamicBackground()
    {
        if (_dynamicBrush is not null)
        {
            CompositionTarget.Rendering -= DynamicTick;
            _dynamicBrush = null;
        }
        StopVideoBackground();
    }

    private void StartVideoBackground()
    {
        StopVideoBackground();
        MainFrame.Background = new SolidColorBrush(Color.FromRgb(0x2E, 0x2A, 0x26));
        BackgroundVideo.Source = new Uri(_appSettings.DynamicVideoPath, UriKind.Absolute);
        BackgroundVideo.Visibility = Visibility.Visible;
        BackgroundVideo.Play();
    }

    private void StopVideoBackground()
    {
        if (BackgroundVideo.Source is null && BackgroundVideo.Visibility == Visibility.Collapsed) return;
        BackgroundVideo.Close();
        BackgroundVideo.Source = null;
        BackgroundVideo.Visibility = Visibility.Collapsed;
    }

    private void BackgroundVideo_OnMediaEnded(object sender, RoutedEventArgs e)
    {
        BackgroundVideo.Position = TimeSpan.Zero;
        BackgroundVideo.Play();
    }

    private void BackgroundVideo_OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        VideoStatusText.Text = "视频播放失败，请检查文件格式与解码器";
        if (_appSettings.DynamicKind != DynamicBackgroundKind.Video) return;
        _appSettings.DynamicKind = DynamicBackgroundKind.Aurora;
        SyncBackgroundUi();
        ApplyBackgroundSettings();
        SaveSettings();
    }

    private void DynamicTick(object? sender, EventArgs e)
    {
        if (_dynamicBrush is null) return;
        var t = _dynamicClock.Elapsed.TotalSeconds * _dynamicSpeed;
        if (_lightStreamMode)
        {
            var cycle = (t % 16.0) / 16.0;
            _dynamicBrush.StartPoint = new Point(-0.25 + cycle * 1.5, 0.15 - cycle * 0.3);
            _dynamicBrush.EndPoint = new Point(1.25 - cycle * 1.5, 0.85 + cycle * 0.3);
        }
        else
        {
            var stops = _dynamicBrush.GradientStops;
            for (var i = 0; i < stops.Count; i++)
            {
                var phase = (t + i * 6.0) % 12.0;
                var segment = (int)(phase / 4.0);
                var progress = (phase - segment * 4.0) / 4.0;
                stops[i].Color = LerpColor(
                    DynamicPalette[segment % DynamicPalette.Length],
                    DynamicPalette[(segment + 1) % DynamicPalette.Length],
                    progress);
            }
        }
    }

    private static Color LerpColor(Color a, Color b, double progress)
    {
        progress = Math.Clamp(progress, 0, 1);
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * progress),
            (byte)(a.G + (b.G - a.G) * progress),
            (byte)(a.B + (b.B - a.B) * progress));
    }

    private void UpdateSwatchHighlight()
    {
        foreach (var child in ColorSwatchPanel.Children)
        {
            if (child is RippleButton button && button.Tag is string hex)
            {
                var selected = hex.Equals(_appSettings.StaticColorHex, StringComparison.OrdinalIgnoreCase);
                button.BorderBrush = new SolidColorBrush(selected
                    ? Color.FromRgb(0xB9, 0x8A, 0x5E)
                    : Color.FromArgb(0x9C, 0xD8, 0xCC, 0xBC));
                button.BorderThickness = new Thickness(selected ? 3 : 1);
            }
        }
    }

    private void SaveSettings()
        => _settingsService.Save(_appSettings);

    private void MainFrame_OnSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateMainFrameClip();

    private void UpdateMainFrameClip()
    {
        if (MainFrame.ActualWidth <= 0 || MainFrame.ActualHeight <= 0) return;
        MainFrame.Clip = new RectangleGeometry(
            new Rect(0, 0, MainFrame.ActualWidth, MainFrame.ActualHeight),
            22,
            22);
    }

    private void RefreshAudioStatus()
    {
        try
        {
            var devices = _controller.AudioControl.ListDevices();
            var virtualDevice = devices.FirstOrDefault(d => d.IsVirtual);
            AudioStatusText.Text = virtualDevice is null
                ? "未检测到虚拟输出设备。建议安装 VB-CABLE 虚拟声卡，安装后远控连接会自动切换默认输出并回传被控端声音。"
                : $"已检测到虚拟输出设备：{virtualDevice.Name}，远控连接时自动切换并回传声音。";
        }
        catch
        {
            AudioStatusText.Text = "音频设备检测失败，请检查系统音频服务。";
        }
    }

    private void AddLog(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AddLog(text));
            return;
        }
        _logs.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
        while (_logs.Count > 300) _logs.RemoveAt(0);
        if (LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[^1]);
        }
    }

    private void PostUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    // ---------- 其它交互 ----------

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void Mode_OnChecked(object sender, RoutedEventArgs e)
        => _controller.SetControlMode(ControlModeRadio.IsChecked == true);

    private void Quality_OnChecked(object sender, RoutedEventArgs e)
    {
        var index = 0;
        if (QualityMediumRadio.IsChecked == true) index = 1;
        else if (QualityHighRadio.IsChecked == true) index = 2;
        else if (QualityUltraRadio.IsChecked == true) index = 3;
        _controller.SetQuality(index);
    }

    private void FpsSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized) return;
        FpsValueText.Text = $"{e.NewValue:F0} FPS";
        _controller.SetFps((int)e.NewValue);
    }

    private async void SendFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要发送的文件",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        await _controller.SendFileAsync(dialog.FileName);
    }

    private void OpenVirtualButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AddLog($"打开下载页失败: {ex.Message}");
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        StopDynamicBackground();
        _settingsService.Save(_appSettings);
        _controller.Log -= AddLog;
        _controller.ServerStateChanged -= UpdateServerStatus;
        _controller.ClientStateChanged -= UpdateClientStatus;
        _controller.RemoteWindowRequested -= CreateRemoteWindow;
        _controller.TransferChanged -= OnTransferChanged;
        _controller.Cloud.DevicesChanged -= OnDevicesChanged;
        _controller.Cloud.IncomingRequested -= OnIncomingRequested;
        _controller.Cloud.AuthExpired -= OnAuthExpired;
        _controller.Dispose();
    }
}
