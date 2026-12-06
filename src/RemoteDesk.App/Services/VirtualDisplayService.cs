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
    ///
    /// v1.2.62：主路径改为 DisplayConfig API——QueryDisplayConfig 找到目标路径，
    /// 再 DisplayConfigSetDeviceInfo(SET_DPI_VALUE)。这正是 Windows 设置 UI 内部
    /// 使用的机制（私有但长期稳定的类型号），虚拟显示器同样适用。
    /// 之前的唯一路径是写 HKCU\...\PerMonitorSettings 注册表：键名格式是系统私有
    /// 约定，且显示器从未在设置里调过缩放时该键根本不存在——GameViewerIddDriver
    /// 实测就是这种情况，「放大」静默失效。注册表方式保留为 DisplayConfig 失败时的兜底。
    /// </summary>
    public static void ApplyDpiScale(string deviceName, int percent)
    {
        try
        {
            if (percent is not (100 or 125 or 150 or 200)) return;

            // DpiValue 是相对 PreferredDPI 的步进：0=100%，1=125%，2=150%，4=200%
            var steps = percent switch
            {
                100 => 0,
                125 => 1,
                150 => 2,
                200 => 4,
                _ => 0,
            };

            if (TrySetDpiViaDisplayConfig(deviceName, steps, percent)) return;
            SetDpiViaRegistry(deviceName, steps, percent);
        }
        catch (Exception ex)
        {
            AppLog.Warn("虚拟屏 DPI 缩放设置异常", ex);
        }
    }

    /// <summary>DisplayConfig 路径：直接对目标显示器下发 DPI 步进值。成功返回 true。</summary>
    private static bool TrySetDpiViaDisplayConfig(string deviceName, int steps, int percent)
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var pathCount, out var modeCount) != 0)
                return false;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            var mc = modeCount;
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref mc, modes, out _) != 0)
                return false;

            for (var i = 0; i < pathCount; i++)
            {
                // 源名的 GDI 设备名与目标显示器对上号，才能拿到同一条路径的 target id
                var src = new DISPLAYCONFIG_SOURCE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        Type = DCFG_GET_SOURCE_NAME,
                        AdapterId = paths[i].SourceInfo.AdapterId,
                        Id = paths[i].SourceInfo.Id,
                        Size = Marshal.SizeOf<DISPLAYCONFIG_SOURCE_NAME>(),
                    },
                };
                if (DisplayConfigGetDeviceInfo(ref src) != 0) continue;
                if (!string.Equals(src.ViewGdiDeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) continue;

                var dpi = new DISPLAYCONFIG_DPI_VALUE
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        Type = DCFG_SET_DPI_VALUE,
                        AdapterId = paths[i].TargetInfo.AdapterId,
                        Id = paths[i].TargetInfo.Id,
                        Size = Marshal.SizeOf<DISPLAYCONFIG_DPI_VALUE>(),
                    },
                    DpiValue = steps,
                };
                var r = DisplayConfigSetDeviceInfo(ref dpi);
                if (r == 0)
                {
                    AppLog.Info($"虚拟屏 DPI 缩放已应用：{percent}%（DisplayConfig，步进 {steps}）");
                    return true;
                }
                AppLog.Warn($"DisplayConfig SET_DPI_VALUE 返回 {r}，回退注册表方式");
                return false;
            }

            AppLog.Warn("DisplayConfig 未找到该显示器的活动路径，回退注册表方式");
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Warn("DisplayConfig DPI 设置异常，回退注册表方式", ex);
            return false;
        }
    }

    /// <summary>注册表兜底：写 PerMonitorSettings 的 DpiValue。键不存在时明确告警。</summary>
    private static void SetDpiViaRegistry(string deviceName, int steps, int percent)
    {
        try
        {
            var devices = Enumerate();
            var mi = devices.FirstOrDefault(m =>
                string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (mi is null) return;

            var deviceInstance = mi.DeviceId;
            // 注册表键名会把设备实例路径里的「\」换成「#」。两种形态都试，兼容不同版本。
            var normalized = deviceInstance.Replace('\\', '#');
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Control Panel\Desktop\PerMonitorSettings", writable: true);
            if (root is null)
            {
                AppLog.Warn("PerMonitorSettings 键不存在，DPI 缩放未写入（可在 Windows 显示设置手动调整）");
                return;
            }

            foreach (var name in root.GetSubKeyNames())
            {
                if (!name.Contains(normalized, StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains(deviceInstance, StringComparison.OrdinalIgnoreCase)) continue;

                using var sub = root.OpenSubKey(name, writable: true);
                sub?.SetValue("DpiValue", steps, Microsoft.Win32.RegistryValueKind.DWord);
                AppLog.Info($"虚拟屏 DPI 缩放已写入：{percent}%（{name}）");
                return;
            }

            AppLog.Warn($"PerMonitorSettings 中未找到 {deviceInstance} 的键，DPI 缩放未写入" +
                        "（该显示器从未在系统设置里调过缩放；DisplayConfig 亦失败）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("DPI 缩放注册表兜底失败", ex);
        }
    }

    // ---------- DisplayConfig（per-monitor DPI，v1.2.62）----------

    private const uint QDC_ONLY_ACTIVE_PATHS = 1;
    private const int DCFG_GET_SOURCE_NAME = 1;   // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
    private const int DCFG_SET_DPI_VALUE = -5;    // 私有类型号：Windows 设置 UI 调缩放用的就是它

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public int Type;
        public LUID AdapterId;
        public uint Id;
        public int Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID AdapterId;
        public uint Id;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DISPLAYCONFIG_RATIONAL RefreshRate;
        public uint ScanlineOrdering;
        public int TargetAvailable;
        public uint ModeInfoIdx;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO SourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO TargetInfo;
        public uint Flags;
    }

    /// <summary>只当「步进缓冲」用：字段含义不影响正确性，但总大小必须与原生一致（40 字节）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint InfoType;
        public uint Id;
        public LUID AdapterId;
        public uint ModeInfoIdx;
        public uint SourceWidth;
        public uint SourceHeight;
        public uint SourcePixelFormat;
        public int SourcePosX;
        public int SourcePosY;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DPI_VALUE
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public int DpiValue;   // 相对 Preferred DPI 的步进：0=100%，1=125%，2=150%…
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
        [In, Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements,
        [In, Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, out uint currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_DPI_VALUE requestPacket);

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
            // v1.2.62：去掉 0x100 的野标志（DISP_CHANGE_BADFLAGS，实测返回 -4）。
            // CDS_SET_PRIMARY 按文档与 CDS_UPDATEREGISTRY 搭配即可。
            var r = ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero,
                CDS_SET_PRIMARY | CDS_UPDATEREGISTRY, IntPtr.Zero);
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
