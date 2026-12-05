using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDesk.App.Services;

/// <summary>
/// 本地设置。落盘在 %LOCALAPPDATA%\RemoteDesk\settings.json。
///
/// 只存「用户偏好」，不存任何凭据：token 走 TokenStore + DPAPI，
/// 设备私钥走 SecureFile + DPAPI，各管各的。
/// </summary>
public sealed class Settings
{
    private static Settings? _instance;
    private static readonly object GateObj = new();

    public static Settings Current
    {
        get
        {
            lock (GateObj) return _instance ??= Load();
        }
    }

    [JsonPropertyName("theme")] public AppTheme Theme { get; set; } = AppTheme.FollowSystem;

    /// <summary>
    /// 用户手动指定的账号服务器。为空表示「跟随内置地址」。
    ///
    /// 刻意不用一个具体 URL 做默认值：如果这里存了地址，换服务器时就必须
    /// 处理「老用户磁盘里还留着旧地址」—— 表现是代码改了、用户装上新版还是连旧服务器。
    /// 留空 = 每次启动都读 <see cref="ServerEndpoints.Api"/>，升级即生效。
    /// </summary>
    [JsonPropertyName("serverOverride")] public string? ServerOverride { get; set; }

    /// <summary>生效的账号服务器地址（只读，由内置地址或覆盖决定）。</summary>
    [JsonIgnore]
    public string ServerUrl => string.IsNullOrWhiteSpace(ServerOverride)
        ? ServerEndpoints.Api
        : ServerOverride!.TrimEnd('/');

    /// <summary>生效的打洞信令地址（可能为空：表示不走 P2P）。</summary>
    [JsonIgnore]
    public string SignalUrl => ServerEndpoints.Signal;

    /// <summary>生效的 STUN 地址（可能为空：不做 NAT 探测）。</summary>
    [JsonIgnore]
    public string StunUrl => ServerEndpoints.Stun;

    /// <summary>
    /// 老版本留下的字段。只在反序列化时被读到，用来决定要不要迁移成
    /// <see cref="ServerOverride"/>；新代码不再写它。
    /// 保留它是因为直接删字段会让老用户的 settings.json 里那一行变成
    /// 「未知字段」——虽然不影响功能，但用户打开文件会看到自己不懂的东西。
    /// </summary>
    [JsonPropertyName("serverUrl")] public string? LegacyServerUrl { get; set; }

    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = Environment.MachineName;
    [JsonPropertyName("allowView")] public bool AllowView { get; set; } = true;
    [JsonPropertyName("allowTerminal")] public bool AllowTerminal { get; set; }
    [JsonPropertyName("allowFile")] public bool AllowFile { get; set; }

    [JsonPropertyName("startWithWindows")] public bool StartWithWindows { get; set; }
    [JsonPropertyName("startMinimized")] public bool StartMinimized { get; set; }
    [JsonPropertyName("closeToTray")] public bool CloseToTray { get; set; } = true;

    /// <summary>被连接时必须人工确认（默认关：用户给设备设密码就是为了免确认）。</summary>
    [JsonPropertyName("confirmOnConnect")] public bool ConfirmOnConnect { get; set; }

    /// <summary>
    /// 本机是否已设过设备码密码。只记「有没有」，密码本身在服务端只存哈希，
    /// 客户端拿不到也不需要拿到。
    /// </summary>
    [JsonPropertyName("hasDevicePassword")] public bool HasDevicePassword { get; set; }

    [JsonPropertyName("clipboardSync")] public bool ClipboardSync { get; set; } = true;

    /// <summary>画质：0=流畅 1=均衡 2=高清。对应 JPEG 质量与分块尺寸。</summary>
    [JsonPropertyName("quality")] public int Quality { get; set; } = 1;
    [JsonPropertyName("maxFps")] public int MaxFps { get; set; } = 30;

    /// <summary>强制走中继（不走 P2P）。NAT 打洞失败或公司网络限制 UDP 时用。</summary>
    [JsonPropertyName("forceRelay")] public bool ForceRelay { get; set; }

    /// <summary>
    /// 虚拟屏：被控端装有 IDD 虚拟显示器驱动时，远程画面改从虚拟屏采集。
    /// 物理显示器关闭、断电、甚至拔掉都不会黑屏——隐私屏和无显示器服务器都靠它。
    /// 未安装驱动时此开关不生效（会回退到物理屏采集，不会报错）。
    /// </summary>
    [JsonPropertyName("virtualDisplay")] public bool VirtualDisplay { get; set; }

    /// <summary>
    /// 虚拟屏分辨率预设（v1.2.59）：0,0 = 不动（用驱动/系统当前值）。
    /// 应用时机：会话建立锁定虚拟屏采集前（StartHostPipelineAsync）。改的是虚拟
    /// 显示器的显示模式（ChangeDisplaySettingsEx），要求驱动支持所选分辨率
    /// （Virtual-Display-Driver/MttVDD 支持运行时切换；IddSampleDriver 只认
    /// INF 里预定义的模式，不支持时保持原值并打 WARN）。
    /// </summary>
    [JsonPropertyName("virtualDisplayWidth")] public int VirtualDisplayWidth { get; set; }
    [JsonPropertyName("virtualDisplayHeight")] public int VirtualDisplayHeight { get; set; }

    /// <summary>
    /// 虚拟屏 DPI 缩放百分比（v1.2.59）：100/125/150/200；0 = 不改。
    /// 实现走 PerMonitorSettings 注册表 + WM_SETTINGCHANGE 广播——微软没有
    /// per-monitor DPI 的公开 API，这是工具链通行做法；部分驱动/系统版本可能
    /// 不生效，此时用户仍可在 Windows 显示设置里手动调（界面文案有说明）。
    /// </summary>
    [JsonPropertyName("virtualDisplayScale")] public int VirtualDisplayScale { get; set; }

    /// <summary>
    /// 隐私屏：连接建立后自动关闭物理显示器，远程虚拟屏继续输出；断开时自动点亮。
    /// 前提是「虚拟屏」已开启且系统有虚拟显示器，否则不执行（避免把用户锁在黑屏前）。
    /// </summary>
    [JsonPropertyName("privacyScreen")] public bool PrivacyScreen { get; set; }

    /// <summary>
    /// HUD 与下拉菜单是否使用毛玻璃材质。
    /// 关掉时一律走纯色半透明：真材质在某些显卡驱动上会拖累远程画面的合成帧率，
    /// 用户需要一个「画面的流畅优先于浮层好看」的开关。
    /// </summary>
    [JsonPropertyName("hudGlass")] public bool HudGlass { get; set; } = true;

    [JsonPropertyName("debugLogging")] public bool DebugLogging { get; set; }

    // ===================== 端口映射（v1.2.46） =====================
    //
    // 语义：控制端在本机监听 LocalPort，连接经加密会话转到被控端，
    // 由被控端连接它本机的 RemotePort。被控端只允许「白名单里的端口」，
    // 且永远只连 127.0.0.1——不提供任意主机的转发，避免被当成内网跳板。

    /// <summary>被控端：是否允许访客使用端口映射（默认关，必须显式开启 + 配白名单）。</summary>
    [JsonPropertyName("allowPortForward")] public bool AllowPortForward { get; set; }

    /// <summary>被控端：允许被映射的本机目标端口白名单。</summary>
    [JsonPropertyName("allowedForwardPorts")] public List<int> AllowedForwardPorts { get; set; } = new();

    /// <summary>控制端：保存的映射规则（本机监听端口 → 被控端目标端口）。</summary>
    [JsonPropertyName("portForwardRules")] public List<PortForwardRule> PortForwardRules { get; set; } = new();

    /// <summary>控制端：连接建立后自动启动已启用的映射规则。</summary>
    [JsonPropertyName("autoStartPortForward")] public bool AutoStartPortForward { get; set; } = true;

    /// <summary>最近连接过的设备码（只存码，不存密码）。</summary>
    [JsonPropertyName("recentCodes")] public List<string> RecentCodes { get; set; } = new();

    public const string DefaultServer = ServerEndpoints.DefaultApi;

    /// <summary>
    /// 曾经作为默认值出现在旧版本里的地址。升级时如果发现用户的
    /// serverUrl 正好是这些值，说明他从来没改过，直接丢弃、让他跟随新内置地址；
    /// 只有「非旧默认」的值才当成用户的真实意图保留下来。
    ///
    /// 漏掉这一步的后果很典型：服务器换了、新版也发下去了，
    /// 但老用户仍然连旧地址，然后以为是「新版有 bug」。
    /// </summary>
    private static readonly string[] LegacyDefaults =
    {
        "https://114.55.178.114:19778",
        "http://114.55.178.114:9000",
        "http://127.0.0.1:9000",
        // v1.2.5 之前的默认值。服务端在 2026-11-20 切到 https，
        // 这两个 http 地址已经连不上了，必须当作「旧默认」丢弃而不是迁移成覆盖值
        "http://114.55.178.114:32312",
        // v1.2.50 及之前的默认值。中继迁到家用机 + frp，公网入口换新 VPS（2026-12-05）
        "https://114.55.178.114:32312",
    };

    private static string FilePath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static Settings Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return new Settings();
            var json = File.ReadAllText(path);
            var s = JsonSerializer.Deserialize<Settings>(json) ?? new Settings();
            s.Migrate();
            return s;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Warn("设置文件读取失败，使用默认值", ex);
            return new Settings();
        }
    }

    /// <summary>
    /// 把旧版本的 serverUrl 折算成 serverOverride。
    /// 旧默认值一律丢弃（让用户跟随新版内置地址），非默认值当作真实意图保留。
    /// </summary>
    private void Migrate()
    {
        var legacy = LegacyServerUrl?.Trim().TrimEnd('/');
        LegacyServerUrl = null;

        if (string.IsNullOrWhiteSpace(legacy)) return;
        if (string.Equals(legacy, ServerEndpoints.DefaultApi.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return;

        foreach (var d in LegacyDefaults)
        {
            if (string.Equals(legacy, d.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return;
        }

        ServerOverride ??= legacy;
    }

    /// <summary>
    /// 改服务器。传空表示回到内置默认。
    /// 走这里而不是直接赋值，是为了让「改了要落盘」这件事只有一个入口。
    /// </summary>
    public void SetServer(string? url)
    {
        var v = url?.Trim().TrimEnd('/');
        ServerOverride = string.IsNullOrWhiteSpace(v) ? null : v;
        Save();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            // 先写临时文件再替换：进程被强杀时不会留下半截 JSON，下次启动不会退回默认值
            var path = FilePath;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("设置保存失败", ex);
        }
    }

    public void AddRecentCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        RecentCodes.RemoveAll(c => c == code);
        RecentCodes.Insert(0, code);
        if (RecentCodes.Count > 6) RecentCodes.RemoveRange(6, RecentCodes.Count - 6);
    }

    /// <summary>
    /// 已设密码时返回非空占位（调用方只判断是否为空）。
    /// 刻意不返回密码本身：密码只以哈希形式存在于服务端，客户端不留副本——
    /// 一旦本机被拿下，多留一份明文等于多一个泄露面。
    /// </summary>
    public string? DevicePasswordIfKnown() => HasDevicePassword ? "********" : null;
}

/// <summary>
/// 一条端口映射规则（控制端保存）。LocalPort 在本机监听，RemotePort 是被控端的本机端口。
/// </summary>
public sealed class PortForwardRule
{
    [JsonPropertyName("localPort")] public int LocalPort { get; set; }
    [JsonPropertyName("remotePort")] public int RemotePort { get; set; }

    /// <summary>监听在 0.0.0.0（允许局域网其它设备访问）而不是仅 127.0.0.1。</summary>
    [JsonPropertyName("lanAccess")] public bool LanAccess { get; set; }

    /// <summary>连接建立后自动启动。</summary>
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
}
