using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RemoteDesk.App.Media;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Api;

namespace RemoteDesk.App.Views;

public partial class SettingsView : UserControl
{
    private readonly Settings _s = Settings.Current;
    private int _tabIndex;
    private bool _loading = true;

    public SettingsView()
    {
        InitializeComponent();
        VersionText.Text = $"纸伐远程 版本 {AppInfo.Version}";
        Loaded += (_, _) =>
        {
            LoadValues();
            Tabs.Selected = TabGeneral;
            _loading = false;
            Motion.EnterIn(this, fromY: 6);
        };
    }

    public event Action? CloseRequested;

    private void LoadValues()
    {
        SelfIdText.Text = "设备 ID " + AppServices.Identity.DeviceId;
        DeviceNameBox.Text = _s.DeviceName;
        StartupSwitch.IsChecked = _s.StartWithWindows;
        TraySwitch.IsChecked = _s.CloseToTray;
        ClipboardSwitch.IsChecked = _s.ClipboardSync;
        GlassSwitch.IsChecked = _s.HudGlass;
        AllowViewSwitch.IsChecked = _s.AllowView;
        AllowTerminalSwitch.IsChecked = _s.AllowTerminal;
        AllowFileSwitch.IsChecked = _s.AllowFile;
        AllowPortForwardSwitch.IsChecked = _s.AllowPortForward;
        AutoStartPortForwardSwitch.IsChecked = _s.AutoStartPortForward;
        AllowedPortsBox.Text = string.Join(", ", _s.AllowedForwardPorts);
        AllowedPortsBox.IsEnabled = _s.AllowPortForward;
        RelaySwitch.IsChecked = _s.ForceRelay;
        DebugSwitch.IsChecked = _s.DebugLogging;
        VirtualDisplaySwitch.IsChecked = _s.VirtualDisplay;
        PrivacyScreenSwitch.IsChecked = _s.PrivacyScreen;
        LoadVdResolutionAndScale();
        UpdateVddStatus();
        UpdateElevationStatus();
        ServerBox.Text = AppServices.Api.BaseUrl;

        FpsSlider.Value = _s.MaxFps;
        FpsValue.Text = $"{_s.MaxFps} 帧/秒";

        (int.Parse(ThemeTag()) switch
        {
            1 => ThemeLight,
            2 => ThemeDark,
            _ => ThemeSystem,
        }).IsChecked = true;

        (Math.Clamp(_s.Quality, 0, 3) switch
        {
            0 => Q0,
            2 => Q2,
            3 => Q3,
            _ => Q1,
        }).IsChecked = true;

        CertText.Text = AppServices.Trust.PinnedFingerprint is { } fp
            ? "证书指纹 " + CertificateTrust.Format(fp)
            : "尚未记录证书指纹（首次连接时记录）";

        // 空字符串代表「不走 P2P，直接中继」，要说明白，
        // 否则用户看到一块空白会以为是没加载出来
        SignalText.Text = string.IsNullOrWhiteSpace(_s.SignalUrl)
            ? "未配置（不使用 P2P，全部走中继）"
            : _s.SignalUrl;
        StunText.Text = string.IsNullOrWhiteSpace(_s.StunUrl)
            ? "未配置"
            : _s.StunUrl;

        UpdatePasswordStatus();
    }

    private string ThemeTag() => _s.Theme switch
    {
        AppTheme.Light => "1",
        AppTheme.Dark => "2",
        _ => "0",
    };

    // ===================== Tab 切换 =====================

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;

        var newIndex = rb.Name switch
        {
            nameof(TabGeneral) => 0,
            nameof(TabSecurity) => 1,
            nameof(TabQuality) => 2,
            _ => 3,
        };

        var forward = newIndex >= _tabIndex;
        var outgoing = CurrentPanel();
        _tabIndex = newIndex;
        Tabs.Selected = rb;
        var incoming = CurrentPanel();

        if (ReferenceEquals(outgoing, incoming) || _loading) return;

        // 先让新面板可见并从正确方向入场，再由 CrossFade 统一驱动
        incoming.Visibility = Visibility.Visible;
        Motion.CrossFade(outgoing, incoming, offsetPx: 8, forward: forward);
    }

    private FrameworkElement CurrentPanel() => _tabIndex switch
    {
        1 => PanelSecurity,
        2 => PanelQuality,
        3 => PanelNetwork,
        _ => PanelGeneral,
    };

    // ===================== 常规 =====================

    private void OnDeviceNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        var name = DeviceNameBox.Text.Trim();
        if (name.Length == 0) return;
        _s.DeviceName = name;
        _s.Save();
        // 名称同步到服务端；失败不打断用户，下次心跳后重新注册时会带上
        _ = SyncProfileAsync(name);
    }

    private async Task SyncProfileAsync(string name)
    {
        try { await AppServices.Devices.UpdateAsync(AppServices.Identity.DeviceId, name: name).ConfigureAwait(false); }
        catch (ApiException ex) { AppLog.Warn("设备名同步失败：" + ex.FriendlyMessage); }
    }

    private void OnStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.StartWithWindows = StartupSwitch.IsChecked == true;
        _s.Save();
        AutoStart.Apply(_s.StartWithWindows);
    }

    private void OnTrayChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.CloseToTray = TraySwitch.IsChecked == true;
        _s.Save();
    }

    private void OnThemeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb) return;
        _s.Theme = (rb.Tag as string) switch
        {
            "light" => AppTheme.Light,
            "dark" => AppTheme.Dark,
            _ => AppTheme.FollowSystem,
        };
        _s.Save();
        ThemeManager.Apply(_s.Theme);
    }

    // ===================== 安全 =====================

    private string? _code;

    /// <summary>由 MainWindow 在进入设置页前注入当前设备码。</summary>
    public void SetCode(string? code)
    {
        _code = code;
        CodeDisplay.Text = string.IsNullOrEmpty(code) ? "尚未生成" : DeviceLinker.FormatCode(code);
    }

    private void UpdatePasswordStatus()
    {
        PasswordStatus.Text = string.IsNullOrEmpty(_s.DevicePasswordIfKnown())
            ? "尚未设置密码。没有密码时，其他人无法通过设备码连接本机。"
            : "已设置密码。修改后旧密码立即失效。";
    }

    private async void OnSavePasswordClick(object sender, RoutedEventArgs e)
    {
        var pass = NewPasswordBox.Password;
        if (pass.Length < 6)
        {
            PasswordHint.Text = "密码至少 6 位";
            PasswordHint.Foreground = (Brush)FindResource("Danger");
            PasswordHint.Visibility = Visibility.Visible;
            Motion.Shake(NewPasswordBox);
            return;
        }
        try
        {
            await AppServices.Devices.UpdateAsync(AppServices.Identity.DeviceId, password: pass).ConfigureAwait(true);
            NewPasswordBox.Clear();
            PasswordHint.Text = "密码已更新";
            PasswordHint.Foreground = (Brush)FindResource("Success");
            PasswordHint.Visibility = Visibility.Visible;
            Settings.Current.HasDevicePassword = true;
            Settings.Current.Save();
            UpdatePasswordStatus();
            Motion.Pulse(NewPasswordBox);
        }
        catch (ApiException ex)
        {
            PasswordHint.Text = ex.FriendlyMessage;
            PasswordHint.Foreground = (Brush)FindResource("Danger");
            PasswordHint.Visibility = Visibility.Visible;
        }
    }

    private async void OnResetCodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // 重新注册会分配新码：旧码立即失效，避免「码泄露后无法收回」
            var r = await RegisterSelfAsync().ConfigureAwait(true);
            SetCode(r.Code);
            Motion.Pulse(CodeDisplay);
        }
        catch (ApiException ex)
        {
            PasswordHint.Text = "更换设备码失败：" + ex.FriendlyMessage;
            PasswordHint.Foreground = (Brush)FindResource("Danger");
            PasswordHint.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// 用本机身份重新注册。若服务端说"设备 id 已绑定到其他账号"（本地身份与归属记录
    /// 不一致，常见于服务端换库或换账号），为当前账号重建身份后重试一次。
    /// </summary>
    private async Task<Core.Api.DeviceRegisterResponse> RegisterSelfAsync()
    {
        var accountId = AppServices.Api.Tokens.User?.Id;
        try
        {
            return await RegisterSelfOnceAsync().ConfigureAwait(true);
        }
        catch (ApiException ex) when (ex.IsDeviceOwnershipConflict && !string.IsNullOrWhiteSpace(accountId))
        {
            AppServices.RegenerateIdentityForAccount(accountId);
            return await RegisterSelfOnceAsync().ConfigureAwait(true);
        }
    }

    private Task<Core.Api.DeviceRegisterResponse> RegisterSelfOnceAsync()
    {
        var id = AppServices.Identity;
        return AppServices.Devices.RegisterAsync(
            id.DeviceId, _s.DeviceName, "windows", id.SignPublicB64, id.EcdhPublicB64);
    }

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_code)) return;
        try { Clipboard.SetText(_code); Motion.Pulse(CodeDisplay); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private void OnAllowViewChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = AllowViewSwitch.IsChecked == true;
        _s.AllowView = on;
        _s.Save();

        // 关观看 = 关掉一切入口。没画面却还能敲命令是最危险的组合，服务端也这样强制。
        if (!on)
        {
            AllowTerminalSwitch.IsChecked = false;
            AllowFileSwitch.IsChecked = false;
        }
        AllowTerminalSwitch.IsEnabled = on;
        AllowFileSwitch.IsEnabled = on;

        _ = SyncSettingsAsync();
    }

    private void OnAllowTerminalChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.AllowTerminal = AllowTerminalSwitch.IsChecked == true;
        _s.Save();
        _ = SyncSettingsAsync();
    }

    private void OnAllowFileChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.AllowFile = AllowFileSwitch.IsChecked == true;
        _s.Save();
        _ = SyncSettingsAsync();
    }

    /// <summary>
    /// 端口映射总开关（被控端）。关掉时立刻停止接受新的映射请求；
    /// 文本白名单在关掉时变灰，避免用户以为「填了就会生效」。
    /// </summary>
    private void OnAllowPortForwardChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.AllowPortForward = AllowPortForwardSwitch.IsChecked == true;
        _s.Save();
        AllowedPortsBox.IsEnabled = _s.AllowPortForward;
        if (_s.AllowPortForward && _s.AllowedForwardPorts.Count == 0)
            AllowedPortsBox.Focus();
    }

    /// <summary>
    /// 白名单输入：接受逗号、空格、分号分隔。非法项直接跳过并回写规范化结果，
    /// 用户能立刻看到自己填的东西最后变成了什么。
    /// </summary>
    private void OnAllowedPortsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var ports = new List<int>();
        foreach (var token in (AllowedPortsBox.Text ?? "").Split(
                     new[] { ',', '，', ' ', ';', '、' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(token, out var p) || p is < 1 or > 65535) continue;
            if (!ports.Contains(p)) ports.Add(p);
        }
        _s.AllowedForwardPorts = ports;
        _s.Save();
        AllowedPortsBox.Text = string.Join(", ", ports);
    }

    private void OnAutoStartPortForwardChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.AutoStartPortForward = AutoStartPortForwardSwitch.IsChecked == true;
        _s.Save();
    }

    private async Task SyncSettingsAsync()
    {
        try
        {
            await AppServices.Devices.UpdateAsync(AppServices.Identity.DeviceId,
                allowView: _s.AllowView, allowTerminal: _s.AllowTerminal, allowFile: _s.AllowFile)
                .ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            AppLog.Warn("权限同步失败：" + ex.FriendlyMessage);
        }
    }

    // ---------- 管理员权限 ----------

    /// <summary>
    /// 权限状态一句话讲清：提权了就是「可以控制管理员窗口」，没提权就说清后果。
    /// </summary>
    private void UpdateElevationStatus()
    {
        if (InputSink.IsElevated)
        {
            ElevationRow.Description = "当前已是管理员权限：可控制任务管理器、UAC 之外的管理员窗口。";
            RestartElevatedButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ElevationRow.Description = "当前为普通权限：对方无法操作本机上的管理员权限窗口（会显示「无法操控」）。";
            RestartElevatedButton.Visibility = Visibility.Visible;
        }

        UpdateFirewallStatus();
    }

    /// <summary>
    /// 防火墙状态只按「是否管理员权限」区分：管理员下启动时已静默放行；
    /// 普通权限下不探测规则存在与否（netsh show 只给管理员），直接给出修复按钮。
    /// </summary>
    private void UpdateFirewallStatus()
    {
        if (Services.FirewallHelper.IsElevated)
        {
            FirewallRow.Description = "已由程序自动放行本机的入站连接（UDP 广播发现 + P2P 直连可用）。";
            FirewallFixButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            FirewallRow.Description = "Windows 防火墙可能拦截入站，导致局域网发现失败、远程走中继。点右侧按钮放行。";
            FirewallFixButton.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// 一键放行防火墙：管理员权限直接写规则；普通权限走一次 UAC 弹窗（本机点「是」），
    /// 由提权的 netsh 补上 UDP/TCP 入站规则。规则按当前 exe 全路径匹配。
    /// </summary>
    private void OnFixFirewall(object sender, RoutedEventArgs e)
    {
        bool ok;
        if (Services.FirewallHelper.IsElevated)
        {
            ok = Services.FirewallHelper.TryAddSelfRules();
        }
        else
        {
            var result = MessageBox.Show(
                "将调用系统 netsh 为 RemoteDesk 添加防火墙放行规则，Windows 会弹出一次确认框，请在本机点「是」。\n\n" +
                "放行后局域网广播发现和 P2P 直连才能建立。是否继续？",
                "防火墙放行", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (result != MessageBoxResult.OK) return;
            ok = Services.FirewallHelper.AddRulesElevated();
        }

        FirewallRow.Description = ok
            ? "放行命令已执行。下次远程时若两端在同一局域网，应显示「通道：P2P 直连」。"
            : "放行未完成（你可能点了取消）。可右键本程序 → 以管理员身份运行后再试。";
    }


    /// <summary>
    /// 以管理员身份重启自己。会弹一次 UAC 确认，需要本机坐在电脑前的人点「是」——
    /// 远程的人点不了（这正是要提权的原因）。新进程起来后本进程退出，
    /// 被控端的重连循环随进程重启自动恢复。
    /// </summary>
    private void OnRestartElevated(object sender, RoutedEventArgs e)
    {
        if (InputSink.IsElevated) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(exe))
        {
            ElevationRow.Description = "找不到程序路径，请右键程序 → 以管理员身份运行。";
            return;
        }

        var result = MessageBox.Show(
            "将以管理员身份重新启动 RemoteDesk，Windows 会弹出一次确认框，请在本机点「是」。\n\n" +
            "提权后才能控制本机上的管理员权限窗口。是否继续？",
            "以管理员身份重启", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (result != MessageBoxResult.OK) return;

        try
        {
            // 本程序有单实例保护：新进程若在旧进程退出前启动，会以为自己「重复打开」而直接退出。
            // 所以提权启动的是一个只做「等 2 秒再拉起本程序」的 cmd：它继承管理员权限，
            // 旧进程在这 2 秒内退完、释放互斥量，新进程才能正常起来。
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                // 命令行不以引号开头：cmd /c 对「以引号开头且含多个引号」的命令会剥掉首尾引号，
                // 路径里的空格就会把命令切碎。这里用 start 的「空标题 + 带引号路径」写法，最稳。
                Arguments = $"/c timeout /t 2 /nobreak >nul & start \"\" \"{exe}\"",
            });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // 用户在 UAC 上点了「否」（1223）：不是错误，如实说明即可
            ElevationRow.Description = ex.NativeErrorCode == 1223
                ? "已取消。需要在本机的确认框上点「是」才会提权。"
                : "提权启动失败：" + ex.Message;
            return;
        }
        catch (Exception ex)
        {
            ElevationRow.Description = "提权启动失败：" + ex.Message;
            return;
        }

        AppLog.Info("已请求以管理员身份重启");
        Application.Current.Shutdown();
    }

    // ===================== 画质 =====================

    private void OnQualityChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb) return;
        _s.Quality = int.TryParse(rb.Tag as string, out var q) ? q : 1;
        _s.Save();
    }

    // ===================== 虚拟屏分辨率 / 缩放（v1.2.59） =====================

    private void LoadVdResolutionAndScale()
    {
        _loading = true;
        try
        {
            var resTag = $"{_s.VirtualDisplayWidth}x{_s.VirtualDisplayHeight}";
            foreach (var rb in new[] { VdRes0, VdRes1, VdRes2, VdRes3, VdRes4, VdRes5 })
                rb.IsChecked = string.Equals(rb.Tag as string, resTag, StringComparison.OrdinalIgnoreCase);

            var scaleTag = _s.VirtualDisplayScale.ToString();
            foreach (var rb in new[] { VdScale0, VdScale1, VdScale2, VdScale3, VdScale4 })
                rb.IsChecked = rb.Tag as string == scaleTag;
        }
        finally { _loading = false; }
    }

    private void OnVdResChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb) return;
        var tag = rb.Tag as string ?? "0x0";
        var parts = tag.Split('x');
        _s.VirtualDisplayWidth = int.TryParse(parts.ElementAtOrDefault(0), out var w) ? w : 0;
        _s.VirtualDisplayHeight = int.TryParse(parts.ElementAtOrDefault(1), out var h) ? h : 0;
        _s.Save();
        AppLog.Info($"虚拟屏分辨率设置：{(tag == "0x0" ? "跟随当前" : tag)}（会话建立时应用）");
        RestartHostPipelineIfActive();
    }

    private void OnVdScaleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb) return;
        _s.VirtualDisplayScale = int.TryParse(rb.Tag as string, out var s) ? s : 0;
        _s.Save();
        AppLog.Info($"虚拟屏缩放设置：{(s == 0 ? "跟随当前" : s + "%")}（会话建立时应用）");
        RestartHostPipelineIfActive();
    }

    /// <summary>本机正在被控（有活跃会话）时，分辨率/缩放改动立即重建管线生效；否则等下次建连。</summary>
    private void RestartHostPipelineIfActive()
    {
        try
        {
            var c = SessionCoordinator.CurrentHostInstance;
            if (c?.HasActiveHostSession == true)
            {
                c.RestartPipeline(_s.Quality, _s.MaxFps);
                AppLog.Info("虚拟屏设置已即时应用（重建画面管线）");
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug("虚拟屏设置即时应用跳过：" + ex.Message);
        }
    }

    private void OnFpsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FpsValue is null) return;
        FpsValue.Text = $"{(int)e.NewValue} 帧/秒";
        if (_loading) return;
        _s.MaxFps = (int)e.NewValue;
        _s.Save();
    }

    private void OnClipboardChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ClipboardSync = ClipboardSwitch.IsChecked == true;
        _s.Save();
    }

    /// <summary>
    /// 毛玻璃开关。只落盘，不立刻改当前窗口：材质是在会话窗口打开时决定的，
    /// 中途换材质需要重建窗口级的 AccentPolicy，代价远大于「下次连接生效」。
    /// 所以要如实告诉用户「下次生效」，而不是假装当场变了。
    /// </summary>
    private void OnGlassChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.HudGlass = GlassSwitch.IsChecked == true;
        _s.Save();
    }

    // ===================== 网络 =====================

    private void OnSaveServerClick(object sender, RoutedEventArgs e)
    {
        var url = ServerBox.Text.Trim();
        if (url.Length == 0) return;
        if (url == AppServices.Api.BaseUrl) return;

        var result = MessageBox.Show(
            "更换服务器会退出当前账号，并重新校验证书。是否继续？",
            "更换服务器", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (result != MessageBoxResult.OK) return;

        AppServices.ChangeServer(url);
        AppLog.Info("已切换服务器");
        // 服务器变了，账号状态失效，回到登录页由上层接管
        CloseRequested?.Invoke();
        (Application.Current.MainWindow as MainWindow)?.RouteToLogin("server_changed");
    }

    /// <summary>
    /// 抹掉 servers.json，回到客户端内置地址。
    /// 只在用户手动改过、或者拿到了一个地址写错的客户端时才有意义 ——
    /// 这是「地址填错了怎么自救」的最后一根绳子，不是常用按钮。
    /// </summary>
    private void OnResetServersClick(object sender, RoutedEventArgs e)
    {
        ServerEndpoints.WriteOverride(null, null);

        var builtin = ServerEndpoints.DefaultApi;
        if (string.Equals(AppServices.Api.BaseUrl.TrimEnd('/'), builtin.TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase))
        {
            // 已经在用内置地址：只把输入框和提示刷新一下，不动账号状态
            ServerBox.Text = builtin;
            SignalText.Text = string.IsNullOrWhiteSpace(ServerEndpoints.DefaultSignal)
                ? "未配置（不使用 P2P，全部走中继）"
                : ServerEndpoints.DefaultSignal;
            StunText.Text = string.IsNullOrWhiteSpace(ServerEndpoints.DefaultStun)
                ? "未配置"
                : ServerEndpoints.DefaultStun;
            MessageBox.Show("当前已在使用内置地址，无需恢复。", "恢复默认",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var result = MessageBox.Show(
            $"将恢复为内置地址 {builtin}，并退出当前账号。是否继续？",
            "恢复默认", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (result != MessageBoxResult.OK) return;

        AppServices.ChangeServer(builtin);
        CloseRequested?.Invoke();
        (Application.Current.MainWindow as MainWindow)?.RouteToLogin("servers_reset");
    }

    private void OnRelayChanged(object sender, RoutedEventArgs e)    {
        if (_loading) return;
        _s.ForceRelay = RelaySwitch.IsChecked == true;
        _s.Save();
    }

    private void OnDebugChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.DebugLogging = DebugSwitch.IsChecked == true;
        _s.Save();
        AppLog.Info("详细日志 " + (_s.DebugLogging ? "已开启" : "已关闭"));
    }

    // ---------- 虚拟屏 ----------

    /// <summary>刷新驱动状态：装没装、虚拟显示器激活没，用一句话讲清楚。</summary>
    private void UpdateVddStatus()
    {
        try
        {
            var hasDriver = VirtualDisplayService.HasVirtualDriver();
            var vd = VirtualDisplayService.FindVirtual();

            if (vd is not null)
            {
                VddStatusRow.Description = $"已就绪：{vd.DeviceString}（{vd.Width}×{vd.Height}）";
                InstallVddButton.Visibility = Visibility.Collapsed;
            }
            else if (hasDriver)
            {
                VddStatusRow.Description = "驱动已安装，但虚拟显示器未激活。请在「显示设置」里启用它。";
                InstallVddButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                VddStatusRow.Description = "未安装。虚拟屏需要 IDD 虚拟显示器驱动（免费开源）。";
                InstallVddButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            VddStatusRow.Description = "检测失败：" + ex.Message;
            InstallVddButton.Visibility = Visibility.Visible;
        }
    }

    private void OnVirtualDisplayChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.VirtualDisplay = VirtualDisplaySwitch.IsChecked == true;
        _s.Save();
        AppLog.Info(_s.VirtualDisplay ? "虚拟屏已开启" : "虚拟屏已关闭");
    }

    private void OnPrivacyScreenChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.PrivacyScreen = PrivacyScreenSwitch.IsChecked == true;
        _s.Save();

        // 隐私屏依赖虚拟屏：没有虚拟屏就关物理屏，远端会直接黑屏。自动把虚拟屏带上。
        if (_s.PrivacyScreen && !_s.VirtualDisplay)
        {
            VirtualDisplaySwitch.IsChecked = true;
            _s.VirtualDisplay = true;
            _s.Save();
            AppLog.Info("隐私屏需要虚拟屏，已自动开启虚拟屏");
        }
    }

    /// <summary>
    /// 打开驱动下载页并给出安装步骤。
    ///
    /// 刻意不做自动安装：IDD 是内核显示驱动，要装信任证书、装 inf、部分环境还要重启。
    /// 静默安装一旦中途失败会留下「装了一半」的设备节点（设备管理器里黄色感叹号），
    /// 之后每次开机都要报一次，比让用户照步骤装一次更麻烦。
    /// </summary>
    private void OnInstallVdd(object sender, RoutedEventArgs e)
    {
        const string url = "https://github.com/itsmikethetech/Virtual-Display-Driver/releases";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("打开驱动下载页失败", ex);
        }

        MessageBox.Show(
            "虚拟屏需要先安装虚拟显示器驱动（IDD，免费开源）。步骤：\n\n" +
            "1. 在打开的网页下载最新版 Virtual-Display-Driver 压缩包\n" +
            "2. 解压到 C:\\IddSampleDriver（必须是这个路径，否则驱动报 Code 31）\n" +
            "3. 右键「以管理员身份运行」目录里的 installCert.bat，安装驱动证书\n" +
            "4. 设备管理器 → 操作 → 添加过时硬件 → 从磁盘安装，选目录里的 .inf\n" +
            "5. 装好后回到本页，状态应变成「已就绪」\n\n" +
            "只要 1080P 的话，可把 option.txt 改成一行：1920, 1080, 60",
            "安装虚拟显示器驱动",
            MessageBoxButton.OK, MessageBoxImage.Information);

        UpdateVddStatus();
    }

    private void OnOpenLogDirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppLog.Directory_,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            DiagnosticHint.Text = "无法打开目录：" + ex.Message;
            DiagnosticHint.Visibility = Visibility.Visible;
        }
    }

    private void OnResetCertClick(object sender, RoutedEventArgs e)
    {
        AppServices.Trust.Reset();
        CertText.Text = "已重置。下次连接会重新记录服务器证书指纹。";
        DiagnosticHint.Text = "重置后请对照服务器上的证书指纹（openssl x509 -fingerprint -sha256）确认一致。";
        DiagnosticHint.Visibility = Visibility.Visible;
        Motion.Shake(DiagnosticHint);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
