using System.Windows;
using System.Windows.Media;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Api;

namespace RemoteDesk.App.Views;

/// <summary>
/// 主窗口：一个标题栏 + 一个 PageHost。所有页面切换都走 <see cref="PageHost.NavigateTo"/>。
///
/// 窗口本身只做四件事：
///   1. 决定启动后落哪一页（已登录 → 主界面，否则 → 登录）
///   2. 管托盘（关闭到托盘 / 双击唤回）
///   3. 被控端常驻：登录后立刻开始「等待连接」循环
///   4. 把窗口级错误统一收口，不让异常弹到用户脸上
/// </summary>
public partial class MainWindow : Window
{
    private ShellView? _shell;
    private SettingsView? _settings;
    private CodeConnectView? _codeConnect;
    private LoginView? _login;

    private PresenceService? _presence;
    private SessionCoordinator? _hostCoordinator;
    private SessionWindow? _activeSession;
    private Task _lastSessionCleanup = Task.CompletedTask;
    private CancellationTokenSource? _hostCts;
    private TrayService? _tray;
    private bool _reallyExit;

    private readonly bool _startMinimized;

    public MainWindow(bool startMinimized = false)
    {
        InitializeComponent();
        _startMinimized = startMinimized;

        AppLog.Info($"主窗口启动{(startMinimized ? "（最小化到托盘）" : "")}");

        SourceInitialized += (_, _) => InitTray();
        Loaded += OnLoad;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    // ===================== 启动路由 =====================

    private async void OnLoad(object sender, RoutedEventArgs e)
    {
        if (_startMinimized && Settings.Current.StartMinimized) HideToTray();

        if (AppServices.Api.Tokens.IsLoggedIn)
        {
            // 有令牌不等于令牌有效：先打一次心跳确认，失败就回登录页
            var ok = await TrySilentSignInAsync().ConfigureAwait(true);
            if (ok) { ShowShell(); return; }
            AppLog.Info("令牌已失效，回到登录页");
        }

        ShowLogin(firstTime: true);
    }

    private async Task<bool> TrySilentSignInAsync()
    {
        try
        {
            await AppServices.Presence.RegisterAsync().ConfigureAwait(true);
            return true;
        }
        catch (ApiException ex) when (ex.IsAuthFailure)
        {
            AppServices.Api.Tokens.Clear();
            AppServices.Api.Tokens.Save();
            return false;
        }
        catch (Exception ex)
        {
            // 网络不通不是「登录失效」：此时不该把用户踢回登录页，
            // 否则一阵断网就得重新输密码。先按已登录进主界面，列表拉不到会显示空态。
            AppLog.Warn("静默登录网络失败，按离线处理", ex);
            return true;
        }
    }

    // ===================== 页面 =====================

    private void ShowLogin(bool firstTime)
    {
        StopHostLoop();

        _login ??= CreateLogin();
        if (firstTime)
        {
            // 冷启动直接放上去，不播放转场：用户刚打开应用，没有「上一页」的概念
            Host.Content = _login;
            _login.Opacity = 1;
        }
        else
        {
            Host.NavigateTo(_login, forward: false);
        }
    }

    private LoginView CreateLogin()
    {
        var v = new LoginView();
        v.LoggedIn += async () =>
        {
            // 登录成功后给主界面一点时间准备，避免「按钮脉冲还没演完就换页」
            await Task.Delay(120).ConfigureAwait(true);
            ShowShell();
        };
        v.CodeConnectRequested += ShowCodeConnect;
        v.SettingsRequested += ShowSettings;
        return v;
    }

    private void ShowShell()
    {
        if (_shell is null)
        {
            _shell = new ShellView();
            _shell.SettingsRequested += ShowSettings;
            _shell.ConnectByCodeRequested += ShowCodeConnect;
            _shell.LogoutRequested += OnLogout;
            _shell.ConnectRequested += async (row, viewOnly) => await ConnectToDeviceAsync(row, viewOnly);
            _shell.ToolRequested += (row, tool) => OpenToolWindow(row, tool);
        }
        else
        {
            _ = _shell.ReloadAsync();
        }

        Host.NavigateTo(_shell, forward: true);
        Title = "纸伐远程";
        StartHostLoop();
        UpdateTrayTip();
    }

    private void ShowCodeConnect()
    {
        _codeConnect ??= CreateCodeConnect();
        Host.NavigateTo(_codeConnect, forward: true);
    }

    private CodeConnectView CreateCodeConnect()
    {
        var v = new CodeConnectView();
        v.BackRequested += () =>
        {
            if (AppServices.Api.Tokens.IsLoggedIn) ShowShell();
            else ShowLogin(firstTime: false);
        };
        v.Authorized += async target =>
        {
            // 跨账号连接：拿到 grantToken 后直接进会话，不经过设备列表
            await StartGuestSessionAsync(target, viewOnly: false).ConfigureAwait(true);
        };
        return v;
    }

    private void ShowSettings()
    {
        if (_settings is null)
        {
            _settings = new SettingsView();
            _settings.CloseRequested += () =>
            {
                if (AppServices.Api.Tokens.IsLoggedIn) ShowShell();
                else ShowLogin(firstTime: false);
            };
        }
        _settings.SetCode(AppServices.LastSelfCode);
        Host.NavigateTo(_settings, forward: true);
    }

    /// <summary>
    /// 服务器变更 / 令牌失效后统一回到登录页。
    /// <paramref name="reason"/> 只用于日志，不弹提示——登录页本身就说明了状态。
    /// </summary>
    public void RouteToLogin(string reason)
    {
        AppLog.Info("回到登录页：" + reason);
        _shell = null;
        _settings = null;
        _codeConnect = null;
        _login = null;
        _presence?.Stop();
        _presence = null;
        // 先取消被控端循环并等它退出，再 Dispose coordinator。
        // 反过来的话：DisposeAsync 里的 CleanupAsync 会把 _relay/_session 置 null，
        // 而循环仍在使用它们，就会在退出登录的瞬间抛 NullReferenceException。
        StopHostLoop();
        _hostCoordinator?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _hostCoordinator = null;
        ShowLogin(firstTime: false);
    }

    private void OnLogout()
    {
        AppServices.Api.Tokens.Clear();
        AppServices.Api.Tokens.Save();
        RouteToLogin("user_logout");
    }

    // ===================== 被控端常驻 =====================

    private void StartHostLoop()
    {
        StopHostLoop();
        if (!Settings.Current.AllowView)
        {
            AppLog.Info("本机已关闭「允许被观看」，不进入等待连接状态");
            return;
        }

        _hostCts = new CancellationTokenSource();
        var ct = _hostCts.Token;
        var coordinator = new SessionCoordinator(AppServices.Trust);
        _hostCoordinator = coordinator;

        _ = coordinator.HostLoopAsync(
            (relay, opts) => new RemoteDesk.Core.Session.RemoteSession(relay, opts),
            session =>
            {
                // 有人连进来：这是唯一值得打断用户的时刻
                Dispatcher.Invoke(() =>
                {
                    _tray?.Notify("纸伐远程", "有设备正在连接本机");
                    UpdateTrayTip();
                });
            },
            ct);

        // 心跳由 PresenceService 自己管：RegisterAsync 成功后就常驻，
        // 这里不要再 Start（没有这个方法，也不该由窗口去启动它）
        _presence = AppServices.Presence;
    }

    private void StopHostLoop()
    {
        try { _hostCts?.Cancel(); } catch (ObjectDisposedException) { }
        _hostCts?.Dispose();
        _hostCts = null;
        _presence?.Stop();
    }

    // ===================== 会话 =====================

    private async Task ConnectToDeviceAsync(RemoteDesk.App.ViewModels.DeviceRowViewModel row, bool viewOnly)
    {
        try
        {
            // 设备列表里的一次点击不带 grantToken：同账号直连，票据由服务端按账号关系签发
            var target = await AppServices.Linker.FromDeviceListAsync(new DeviceDto
            {
                DeviceId = row.DeviceId,
                Name = row.Name,
                SignPub = row.SignPub,
                Online = row.Online,
                AllowView = row.AllowView,
                AllowTerminal = row.AllowTerminal,
                AllowFile = row.AllowFile,
            }).ConfigureAwait(true);
            await StartGuestSessionAsync(target, viewOnly).ConfigureAwait(true);
        }
        catch (ApiException ex)
        {
            ShowError(ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            AppLog.Error("连接设备失败", ex);
            ShowError("连接失败：" + ex.Message);
        }
    }

    private async Task StartGuestSessionAsync(ConnectTarget target, bool viewOnly,
        SessionWindow.PanelKind? initialPanel = null)
    {
        if (Host.Content != _shell) ShowShell();
        _shell?.ShowStatus("正在连接 " + target.HostName + "…");

        // 上一个会话窗口可能刚关闭：等它的中继、UDP 打洞和采集管线彻底释放，
        // 否则新连接可能被服务端以“房间仍被占用/旧 guest 未离开”拒绝。
        var previousCleanup = _activeSession?.CleanupTask ?? _lastSessionCleanup;
        if (!previousCleanup.IsCompleted)
        {
            try { await previousCleanup.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(true); }
            catch (Exception ex) { AppLog.Warn("等待旧会话清理超时，继续新连接", ex); }
        }
        _activeSession = null;
        _lastSessionCleanup = Task.CompletedTask;

        var coordinator = new SessionCoordinator(AppServices.Trust);

        try
        {
            await coordinator.ConnectAsync(target).ConfigureAwait(true);

            var win = new SessionWindow(coordinator, target, viewOnly) { Owner = this };
            win.Closed += (_, _) =>
            {
                // 不能在这里立刻清空 _activeSession：Closed 后的异步资源释放可能还没结束。
                // 先记住窗口，StartGuestSessionAsync 会等待 CleanupTask。
                _lastSessionCleanup = win.CleanupTask;
                if (ReferenceEquals(_activeSession, win)) _activeSession = win;
            };

            _activeSession = win;
            _shell?.ShowStatus("已连接 " + target.HostName);

            // 先 Show 再切面板：面板的 Loaded 逻辑依赖可视树已经建好
            win.Show();
            if (initialPanel is { } kind) win.ShowPanel(kind);
        }
        catch (ApiException ex)
        {
            ShowError(ex.FriendlyMessage);
            await coordinator.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("建立会话失败", ex);
            ShowError("连接失败：" + ex.Message);
            await coordinator.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// 错误统一落在当前页：主界面显示在预览卡下方，其他页回到主界面再显示。
    /// 不用 MessageBox —— 连接失败属于「可重试的常规状态」，不该打断操作。
    /// </summary>
    private void ShowError(string message)
    {
        if (_shell is not null && Host.Content == _shell) { _shell.ShowError(message); return; }
        ShowShell();
        _shell?.ShowError(message);
    }

    /// <summary>
    /// 设备卡片上的「终端 / 文件」快捷入口。
    ///
    /// 同一会话上的面板，不重开会话：一次连接一份票据，重开既会撞房间，
    /// 也会让对方多确认一次。所以这里是「连上 → 直接切到那个面板」。
    /// 已经有到同一台设备的活动会话时，复用并把窗口带到前台。
    /// </summary>
    private async void OpenToolWindow(RemoteDesk.App.ViewModels.DeviceRowViewModel row, ShellView.ShellTool tool)
    {
        var kind = tool == ShellView.ShellTool.Terminal ? SessionWindow.PanelKind.Terminal
                                                       : SessionWindow.PanelKind.Files;

        if (_activeSession is not null && _activeSession.IsSameTarget(row.DeviceId))
        {
            _activeSession.Activate();
            _activeSession.ShowPanel(kind);
            return;
        }

        try
        {
            var target = await AppServices.Linker.FromDeviceListAsync(new DeviceDto
            {
                DeviceId = row.DeviceId,
                Name = row.Name,
                SignPub = row.SignPub,
                Online = row.Online,
                AllowView = row.AllowView,
                AllowTerminal = row.AllowTerminal,
                AllowFile = row.AllowFile,
            }).ConfigureAwait(true);

            await StartGuestSessionAsync(target, viewOnly: false, initialPanel: kind).ConfigureAwait(true);
        }
        catch (ApiException ex)
        {
            ShowError(ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            AppLog.Error("从快捷入口建立会话失败", ex);
            ShowError("连接失败：" + ex.Message);
        }
    }

    // ===================== 托盘 =====================

    private void InitTray()
    {
        try
        {
            _tray = new TrayService("纸伐远程 — 正在启动");
            _tray.OpenRequested += () => Dispatcher.Invoke(RestoreFromTray);
            _tray.SettingsRequested += () => Dispatcher.Invoke(() =>
            {
                RestoreFromTray();
                ShowSettings();
            });
            _tray.QuitRequested += () => Dispatcher.Invoke(() =>
            {
                _reallyExit = true;
                Close();
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn("托盘初始化失败，退化为普通窗口", ex);
        }
    }

    private void HideToTray()
    {
        Hide();
        WindowState = WindowState.Minimized;
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void UpdateTrayTip()
    {
        var name = Settings.Current.DeviceName;
        _tray?.UpdateTip($"纸伐远程 — {name}");
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_reallyExit) return;

        if (Settings.Current.CloseToTray)
        {
            // 被控端常驻才有意义：关窗只是收进托盘，不是退出
            e.Cancel = true;
            HideToTray();
            _tray?.Notify("纸伐远程仍在运行", "关闭窗口后仍可被其他设备连接。右键托盘图标可退出。");
            return;
        }

        _reallyExit = true;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        StopHostLoop();
        _tray?.Dispose();
        Application.Current.Shutdown();
    }

    // ===================== 窗口装饰 =====================

    // 拖动标题栏 / 双击最大化由 WindowChrome 的 CaptionHeight 处理，
    // 这里不再手写 DragMove —— 两套拖动叠加时双击会先跳一下。

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        // 最大化时把字形按钮换成「还原」的两个小方块，避免用户找不到恢复入口
        MaxIcon.Opacity = 1;
        MaxIcon.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
    }
}
