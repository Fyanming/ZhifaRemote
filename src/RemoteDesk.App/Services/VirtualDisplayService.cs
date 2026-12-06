using System.Runtime.InteropServices;
using System.Text;

namespace RemoteDesk.App.Services;

/// <summary>
/// 虚拟屏（虚拟显示器）服务。
///
/// 解决的问题：被控端物理显示器关闭 / 断开后，GDI 采集整个虚拟桌面会黑屏——
/// 因为桌面里只剩「没有输出」的显示器。而 Windows 的 IDD（Indirect Display Driver）
/// 虚拟显示器是纯软件渲染的：即使所有物理显示器都断电，DWM 仍然合成它，
/// GDI BitBlt 仍然能采到画面。这正是 RustDesk / Sunshine / Parsec「无显示器远控」的原理。
///
/// 本服务不绑定某一家驱动：任何实现了 IDD 的虚拟显示器（IddSampleDriver、
/// Virtual-Display-Driver、Parsec VDD、usbmmidd、RustDeskIddDriver…）都会出现在
/// EnumDisplayDevices 里，且设备实例路径带 ROOT\DISPLAY / SWD 前缀。
/// 识别出来后，采集管线只锁定这块「虚拟显示器矩形」，物理显示器黑屏也不影响远程画面。
///
/// 与 RustDesk 的差异：RustDesk 自带 IddController（C++ 动态库）用 SwDeviceCreate
/// **创建**虚拟显示器；本项目选择「检测 + 复用已安装的驱动」而不是内置驱动——
/// 内核驱动的签名、安装、卸载责任重大，交给成熟的开源驱动项目更稳妥。
/// 未安装时在设置页给出明确的安装引导（见 VirtualDisplaySetup）。
/// </summary>
public static class VirtualDisplayService
{
    /// <summary>一块显示器在虚拟桌面中的信息。</summary>
    public sealed record MonitorInfo(
        string DeviceName,
        string DeviceString,
        string DeviceId,
        int X, int Y, int Width, int Height,
        bool IsPrimary,
        bool IsVirtual);

    /// <summary>
    /// 枚举当前所有「活动」的显示器，并标注哪块是虚拟显示器。
    /// 两步走：EnumDisplayMonitors 拿矩形与主屏标记，EnumDisplayDevices 拿驱动名与设备路径。
    /// </summary>
    public static List<MonitorInfo> Enumerate()
    {
        var list = new List<MonitorInfo>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                (IntPtr hMon, IntPtr hdcMon, ref RECT rect, IntPtr dwData) =>
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf<MONITORINFOEX>();
                if (GetMonitorInfo(hMon, ref mi))
                {
                    list.Add(new MonitorInfo(
                        mi.szDevice, string.Empty, string.Empty,
                        rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top,
                        (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        false));
                }
                return true;
            }, IntPtr.Zero);

            // 补上驱动名 / 设备实例路径，并判定是否虚拟显示器
            for (uint i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) == 0) continue;

                var idx = list.FindIndex(m =>
                    string.Equals(m.DeviceName, dd.DeviceName, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) continue;

                var m0 = list[idx];
                list[idx] = m0 with
                {
                    DeviceString = dd.DeviceString,
                    DeviceId = dd.DeviceID,
                    IsVirtual = LooksVirtual(dd.DeviceString, dd.DeviceID),
                };
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("枚举显示器失败", ex);
        }
        return list;
    }

    /// <summary>
    /// 判定一块显示器是否为软件虚拟显示器。
    ///
    /// 只认「设备实例路径前缀」与「驱动名关键字」两类硬证据，不靠分辨率/刷新率猜：
    ///   · IDD 驱动创建的设备挂在 ROOT\DISPLAY 或 SWD\... 下（软件枚举的设备节点）
    ///   · 各家驱动的 FriendlyName 是稳定的（IddSampleDriver / Parsec VDD / usbmmidd…）
    /// 宁可漏判（回退物理屏）也不能误判：把物理显示器当成虚拟屏锁死采集，
    /// 会直接导致「远程黑屏」，比没有虚拟屏更糟。
    /// </summary>
    internal static bool LooksVirtual(string deviceString, string deviceId)
    {
        var hay = (deviceString + " " + deviceId).ToLowerInvariant();
        foreach (var kw in VirtualKeywords)
        {
            if (hay.Contains(kw)) return true;
        }
        return false;
    }

    private static readonly string[] VirtualKeywords =
    {
        "iddsample",          // 微软示例驱动 / ge9 分支
        "virtual display",    // Virtual-Display-Driver (MttVDD)
        "mttvdd",
        "parsec",             // Parsec VDD
        "usbmmidd",           // Amyuni
        "amyuni",
        "rustdeskidd",        // RustDesk 自带驱动
        "root\\display",      // 软件枚举的显示适配器
        "swd\\idd",
        "swd\\display",
    };

    /// <summary>找到第一块可用的虚拟显示器；没有则返回 null。</summary>
    public static MonitorInfo? FindVirtual()
    {
        var all = Enumerate();
        // 优先选主虚拟屏（避免多块虚拟屏时选到副屏导致坐标错乱）
        return all.FirstOrDefault(m => m.IsVirtual && m.IsPrimary)
            ?? all.FirstOrDefault(m => m.IsVirtual);
    }

    // ---------- v1.2.59 虚拟屏分辨率 / DPI 缩放 ----------

    /// <summary>
    /// 把虚拟显示器切到指定分辨率。要求驱动支持该模式：先 EnumDisplaySettings
    /// 枚举全部模式确认存在（任意刷新率），不存在就不动（IddSampleDriver 只认
    /// INF 预定义模式）并返回 false 让调用方保留旧值。
    /// </summary>
    public static bool ApplyResolution(string deviceName, int width, int height)
    {
        try
        {
            if (width <= 0 || height <= 0) return false;

            var supported = false;
            var probe = new DEVMODE();
            probe.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            for (var i = 0; EnumDisplaySettings(deviceName, i, ref probe); i++)
            {
                if (probe.dmPelsWidth == width && probe.dmPelsHeight == height) { supported = true; break; }
            }
            if (!supported)
            {
                AppLog.Warn($"虚拟屏不支持 {width}×{height}（驱动未提供该模式），保持当前分辨率");
                return false;
            }

            var target = new DEVMODE();
            target.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref target)) return false;
            if (target.dmPelsWidth == width && target.dmPelsHeight == height) return true; // 已是目标，幂等短路

            target.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;
            target.dmPelsWidth = width;
            target.dmPelsHeight = height;

            var r = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (r == 0)
            {
                AppLog.Info($"虚拟屏分辨率已切换：{width}×{height}");
                return true;
            }
            AppLog.Warn($"虚拟屏分辨率切换失败：{width}×{height} 返回 {r}");
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Warn("虚拟屏分辨率设置异常", ex);
            return false;
        }
    }

    /// <summary>
    /// 设置指定显示器的 DPI 缩放百分比（100/125/150/200）。
    /// 微软没有 per-monitor DPI 的公开 API；通行做法是写
    /// HKCU\Control Panel\Desktop\PerMonitorSettings\&lt;MonitorID&gt;\DpiValue
    /// （相对 Preferred DPI 的步进：0=100%，1=125%，2=150%，3=175%，4=200%…）
    /// 再广播 WM_SETTINGCHANGE 让 DWM 重新应用。部分驱动/系统版本可能不生效。
    /// </summary>
    public static void ApplyDpiScale(string deviceName, int percent)
    {
        try
        {
            if (percent is not (100 or 125 or 150 or 200)) return;

            // MonitorID：设备实例路径 + 显示器逻辑序号的组合串，注册表键名是
            // 「#设备实例路径#n」形态。枚举 PerMonitorSettings 找前缀匹配的键。
            var devices = Enumerate();
            var mi = devices.FirstOrDefault(m => string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (mi is null) return;

            var deviceInstance = mi.DeviceId;
            // 注册表键名会把设备实例路径里的「\」换成「#」（如 ROOT\DISPLAY\0000 →
            // …#ROOT#DISPLAY#0000#…）。v1.2.61 修正：之前拿原始路径直接 Contains，
            // 永远匹配不到任何键，DPI 缩放静默失效。两种形态都试，兼容不同 Windows 版本。
            var normalized = deviceInstance.Replace('\\', '#');
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Control Panel\Desktop\PerMonitorSettings", writable: true);
            if (root is null)
            {
                AppLog.Warn("PerMonitorSettings 键不存在，跳过 DPI 缩放设置（可在 Windows 显示设置手动调整）");
                return;
            }

            // 匹配键名：归一化后的设备实例路径（大小写不敏感），命中第一个即可
            var matched = false;
            foreach (var name in root.GetSubKeyNames())
            {
                if (!name.Contains(normalized, StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains(deviceInstance, StringComparison.OrdinalIgnoreCase)) continue;
                matched = true;

                // DpiValue 是相对 PreferredDPI 的步进；120 DPI 步进：1 步 = 25%
                // 100%→0, 125%→1, 150%→2, 200%→4（96*percent/100 向上取整到步进）
                var steps = percent switch
                {
                    100 => 0,
                    125 => 1,
                    150 => 2,
                    200 => 4,
                    _ => 0,
                };
                using var sub = root.OpenSubKey(name, writable: true);
                sub?.SetValue("DpiValue", steps, Microsoft.Win32.RegistryValueKind.DWord);
                AppLog.Info($"虚拟屏 DPI 缩放已写入：{percent}%（{name}）");
                break;
            }

            if (!matched)
            {
                // 该显示器从未在系统设置里调过 DPI 时，PerMonitorSettings 下可能还没有它的键；
                // 键名格式由系统定义，猜错名字写进去是无效键，所以只提示不硬造
                AppLog.Warn($"PerMonitorSettings 中未找到 {deviceInstance} 的键，DPI 缩放未写入" +
                            "（先在 Windows 显示设置里对该显示器调一次缩放即可生成）");
            }

            // 广播让系统应用（不广播可能要重启显示设置页才生效）
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, (IntPtr)0, Marshal.StringToHGlobalUni("WindowsDpiScaling"),
                SMTO_ABORTIFHUNG, 1000, out _);
        }
        catch (Exception ex)
        {
            AppLog.Warn("虚拟屏 DPI 缩放设置异常", ex);
        }
    }

    private const int DM_PELSWIDTH = 0x00800000;
    private const int DM_PELSHEIGHT = 0x00100000;
    private const uint WM_SETTINGCHANGE = 0x001A;

    /// <summary>系统里是否存在虚拟显示器驱动（装了驱动但显示器可能未激活）。</summary>
    public static bool HasVirtualDriver()
    {
        try
        {
            for (uint i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if (LooksVirtual(dd.DeviceString, dd.DeviceID)) return true;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("检测虚拟显示器驱动失败", ex);
        }
        return false;
    }

    // ---------- 物理显示器电源 ----------

    private static bool _displaysOff;

    /// <summary>物理显示器是否已被本应用置于关闭状态。</summary>
    public static bool DisplaysOff => _displaysOff;

    /// <summary>
    /// 关闭所有显示输出（隐私屏：物理屏黑掉，远程虚拟屏仍可见）。
    ///
    /// 原理：SC_MONITORPOWER 只是关闭显示输出的背光/信号，GPU 仍在渲染桌面、
    /// DWM 仍在合成虚拟显示器，所以 GDI 采集不受影响。
    /// 必须用 SendMessageTimeout 而不是 SendMessage：HWND_BROADCAST 会遍历所有顶层窗口，
    /// 遇到挂起窗口会无限阻塞采集线程。
    /// </summary>
    public static void TurnOffDisplays()
    {
        try
        {
            // lParam: -1=开, 1=低功耗, 2=关
            SendMessageTimeout(HWND_BROADCAST, WM_SYSCOMMAND, (IntPtr)SC_MONITORPOWER, (IntPtr)2,
                SMTO_ABORTIFHUNG, 1000, out _);
            _displaysOff = true;
            AppLog.Info("已关闭物理显示器（虚拟屏继续输出）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("关闭物理显示器失败", ex);
        }
    }

    /// <summary>重新打开显示输出（会话结束时恢复，避免用户回到电脑前面对黑屏）。</summary>
    public static void TurnOnDisplays()
    {
        try
        {
            SendMessageTimeout(HWND_BROADCAST, WM_SYSCOMMAND, (IntPtr)SC_MONITORPOWER, (IntPtr)(-1),
                SMTO_ABORTIFHUNG, 1000, out _);
            _displaysOff = false;
            AppLog.Info("已恢复物理显示器");
        }
        catch (Exception ex)
        {
            AppLog.Warn("恢复物理显示器失败", ex);
        }
    }

    /// <summary>
    /// 把指定显示器设为主显示器。虚拟屏模式下把虚拟屏设为主屏，
    /// 新窗口/任务栏会落在虚拟屏上，远程操作不会「点不到」。
    /// </summary>
    public static bool SetPrimary(string deviceName)
    {
        try
        {
            var dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref dm)) return false;
            // CDS_SET_PRIMARY 必须配合 CDS_UPDATEREGISTRY | CDS_NORESETBOH 才生效
            var r = ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero,
                CDS_SET_PRIMARY | CDS_UPDATEREGISTRY | CDS_NORESETBOH, IntPtr.Zero);
            if (r == 0)
            {
                AppLog.Info($"已将 {deviceName} 设为主显示器");
                return true;
            }
            AppLog.Warn($"设置主显示器失败：{deviceName} 返回 {r}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("设置主显示器异常", ex);
        }
        return false;
    }

    // ---------- Win32 ----------

    private const int MONITORINFOF_PRIMARY = 0x0001;
    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MONITORPOWER = 0xF170;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int CDS_SET_PRIMARY = 0x0010;
    private const int CDS_UPDATEREGISTRY = 0x0001;
    private const int CDS_NORESETBOH = 0x00000100;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref DEVMODE devMode, IntPtr hwnd, int flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
}
