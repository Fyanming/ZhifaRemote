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
    /// 把虚拟显示器切到指定分辨率。
    /// v1.2.65 重写切换阶梯：IddCx 虚拟屏驱动对「分辨率+刷新率组合」校验严格——
    /// 旧实现拿当前刷新率（如 144Hz）配新分辨率去切，驱动模式表里没有这个组合，
    /// 即使 1600×900 枚举存在也返回 DISP_CHANGE_BADMODE(-2)。
    /// 现在按顺序尝试：
    ///   1. 枚举条目的完整 DEVMODE（含它自己的刷新率）；
    ///   2. 当前设置 + 仅改宽高（旧行为兜底）；
    ///   3. 就近回退：面积差最小、宽高比一致优先的已枚举模式。
    /// 幂等：当前已是目标分辨率直接返回。
    /// </summary>
    public static bool ApplyResolution(string deviceName, int width, int height)
    {
        try
        {
            if (width <= 0 || height <= 0) return false;

            var cur = new DEVMODE();
            cur.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref cur)) return false;
            if (cur.dmPelsWidth == width && cur.dmPelsHeight == height) return true; // 已是目标，幂等短路

            // 枚举驱动提供的全部模式
            var modes = new List<DEVMODE>();
            var probe = new DEVMODE();
            probe.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            for (var i = 0; EnumDisplaySettings(deviceName, i, ref probe); i++)
            {
                modes.Add(probe);
                probe = new DEVMODE { dmSize = probe.dmSize };
            }

            DEVMODE? best = null;
            if (modes.Count > 0)
                best = modes
                    .OrderByDescending(m => m.dmPelsWidth == width && m.dmPelsHeight == height ? 2 : 0)
                    .ThenBy(m => AspectDelta(m.dmPelsWidth, m.dmPelsHeight, width, height))
                    .ThenBy(m => Math.Abs((long)m.dmPelsWidth * m.dmPelsHeight - (long)width * height))
                    .First();

            var attempts = new List<(DEVMODE Dm, string Note)>();
            if (best is { } b && b.dmPelsWidth == width && b.dmPelsHeight == height)
                attempts.Add((b, $"枚举模式 @{b.dmDisplayFrequency}Hz"));
            attempts.Add((cur, "当前设置仅改宽高"));
            if (best is { } b2 && (b2.dmPelsWidth != width || b2.dmPelsHeight != height))
                attempts.Add((b2, $"就近回退 {b2.dmPelsWidth}×{b2.dmPelsHeight}@{b2.dmDisplayFrequency}Hz"));

            foreach (var (dm, note) in attempts)
            {
                var target = dm;
                target.dmSize = (short)Marshal.SizeOf<DEVMODE>();
                target.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;

                var r = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                if (r == 0)
                {
                    AppLog.Info($"虚拟屏分辨率已切换：{target.dmPelsWidth}×{target.dmPelsHeight}@{target.dmDisplayFrequency}Hz（{note}）");
                    return true;
                }
                AppLog.Warn($"虚拟屏分辨率切换尝试失败（{note}）：返回 {r}");
            }
            AppLog.Warn($"虚拟屏分辨率切换全部尝试失败：目标 {width}×{height}，驱动提供 {modes.Count} 个模式");
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Warn("虚拟屏分辨率设置异常", ex);
            return false;
        }
    }

    /// <summary>宽高比差（乘 100 后整数比较，避免浮点）。</summary>
    private static long AspectDelta(int w, int h, int tw, int th)
    {
        if (w == 0 || h == 0 || tw == 0 || th == 0) return long.MaxValue;
        var a = (long)w * th;
        var b = (long)tw * h;
        return Math.Abs(a - b);
    }

    /// <summary>
    /// 设置指定显示器的 DPI 缩放百分比（100/125/150/200）。v1.2.63 重写。
    ///
    /// 主路径：DisplayConfig API（DISPLAYCONFIG_DEVICE_INFO_SET_DPI_VALUE，Windows
    /// 设置 UI 调缩放滑块用的就是这套内部机制）。v1.2.61/62 的注册表方案实测失败：
    /// 用户已换用 GameViewer 虚拟显示器驱动，它从未在系统设置里调过缩放，
    /// PerMonitorSettings 下根本没有它的键——注册表这条路对这种显示器永远无效。
    /// DisplayConfig 不依赖任何注册表键，对虚拟显示器直接生效。
    /// 注册表降级为兜底（显示器在系统设置里调过缩放、有键的场景）。
    /// 幂等：先用 GET_DPI_VALUE 读当前步进，已是目标值就跳过——避免重复下发
    /// 触发无谓的桌面重排（DPI 变更会让系统重绘桌面，被控端会短暂卡顿）。
    /// </summary>
    public static void ApplyDpiScale(string deviceName, int percent)
    {
        try
        {
            if (percent is not (100 or 125 or 150 or 200)) return;

            var steps = percent switch
            {
                100 => 0,
                125 => 1,
                150 => 2,
                200 => 4,
                _ => 0,
            };

            if (TrySetDpiViaDisplayConfig(deviceName, steps, out var dcResult))
            {
                if (dcResult == DpiSetResult.AlreadyAtTarget)
                    AppLog.Info($"虚拟屏 DPI 缩放已是 {percent}%，跳过（幂等）");
                else
                    AppLog.Info($"虚拟屏 DPI 缩放已应用：{percent}%（DisplayConfig SET_DPI_VALUE）");
                return;
            }
            AppLog.Info($"DisplayConfig 设 DPI 未成功（{dcResult}），转注册表兜底");

            // ---------- 注册表兜底（v1.2.61：键名 \ → # 归一化匹配） ----------
            var devices = Enumerate();
            var mi = devices.FirstOrDefault(m => string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (mi is null) return;

            var deviceInstance = mi.DeviceId;
            var normalized = deviceInstance.Replace('\\', '#');
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Control Panel\Desktop\PerMonitorSettings", writable: true);
            if (root is null)
            {
                AppLog.Warn("PerMonitorSettings 键不存在，DPI 缩放未设置");
                return;
            }

            var matched = false;
            foreach (var name in root.GetSubKeyNames())
            {
                if (!name.Contains(normalized, StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains(deviceInstance, StringComparison.OrdinalIgnoreCase)) continue;
                matched = true;
                using var sub = root.OpenSubKey(name, writable: true);
                sub?.SetValue("DpiValue", steps, Microsoft.Win32.RegistryValueKind.DWord);
                AppLog.Info($"虚拟屏 DPI 缩放已写入注册表：{percent}%（{name}）");
                break;
            }
            if (!matched)
                AppLog.Warn($"PerMonitorSettings 中未找到 {normalized} 的键，注册表兜底未生效" +
                            "（先在 Windows 显示设置里对该显示器调一次缩放即可生成）");

            // 广播让系统应用（不广播可能要重启显示设置页才生效）
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, (IntPtr)0, Marshal.StringToHGlobalUni("WindowsDpiScaling"),
                SMTO_ABORTIFHUNG, 1000, out _);
        }
        catch (Exception ex)
        {
            AppLog.Warn("虚拟屏 DPI 缩放设置异常", ex);
        }
    }

    // ---------- DisplayConfig per-monitor DPI（v1.2.63） ----------

    private enum DpiSetResult { Applied, AlreadyAtTarget, PathNotFound, ApiFailed }

    private const uint QDC_ONLY_ACTIVE_PATHS = 1;
    private const int DCFG_GET_SOURCE_NAME = 1;   // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
    private const int DCFG_GET_DPI_VALUE = -4;    // 私有类型号（社区长期验证，Win10 1709+）
    private const int DCFG_SET_DPI_VALUE = -5;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_DC
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCI_HEADER
    {
        public int Type;
        public LUID_DC AdapterId;
        public uint Id;
        public int Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCI_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCI_PATH_SOURCE_INFO
    {
        public LUID_DC AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    // v1.2.65：DCI_PATH_TARGET_INFO 已删除——它曾是 DCI_PATH_INFO 尺寸错位（68 vs 原生 64）
    // 的元凶，现在 DCI_PATH_INFO 用 Explicit 64 字节布局，TargetInfo 部分作纯缓冲。

    [StructLayout(LayoutKind.Explicit, Size = 64, Pack = 4)]
    private struct DCI_PATH_INFO
    {
        // v1.2.65 修复：原生 DISPLAYCONFIG_PATH_INFO 总大小是 64 字节。
        // 旧写法把 TargetInfo 全部展开成托管字段，得到 68 字节——stride 与原生
        // 错位，QueryDisplayConfig 之后每条路径的字段全是错读的脏值。
        // 现在用 Explicit 布局精确 64 字节：只声明我们要读的 SourceInfo（偏移 0，
        // 20 字节），TargetInfo/Flags 部分作为纯缓冲不解释。
        [FieldOffset(0)] public DCI_PATH_SOURCE_INFO SourceInfo;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DCI_SOURCE_NAME
    {
        // v1.2.65 修复：viewGdiDeviceName 是 32 个 WCHAR（64 字节）。旧结构没声明
        // CharSet.Unicode，ByValTStr 按 ANSI 算只有 32 字节、结构总大小 52——
        // 原生 API 要写 84 字节，栈越界，GET_SOURCE_NAME 必败。DPI 因此一直
        // 走不到设置分支。
        public DCI_HEADER Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCI_DPI_VALUE
    {
        public DCI_HEADER Header;
        public int DpiValue;   // 相对 Preferred DPI 的步进：0=100%，1=125%，2=150%…
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
        [In, Out] DCI_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements,
        [In, Out] DCI_MODE_INFO[] modeInfoArray);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DCI_SOURCE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DCI_DPI_VALUE requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DCI_DPI_VALUE requestPacket);

    /// <summary>
    /// 纯缓冲：QueryDisplayConfig 只往里写、我们不读。原生 DISPLAYCONFIG_MODE_INFO
    /// 是 64 字节，缓冲必须不小于它——用 Explicit Size=64 精确对齐，绝不能小。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DCI_MODE_INFO
    {
    }

    /// <summary>
    /// 用 DisplayConfig 找到 GDI 设备名对应的活跃路径并设置 DPI 步进。
    /// 返回 false 表示该路径上 API 失败（错误码记日志），调用方走注册表兜底。
    /// </summary>
    private static bool TrySetDpiViaDisplayConfig(string deviceName, int steps, out DpiSetResult result)
    {
        result = DpiSetResult.ApiFailed;
        try
        {
            var bufErr = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var pathCount, out var modeCount);
            if (bufErr != 0)
            {
                AppLog.Warn($"DisplayConfig GetDisplayConfigBufferSizes 失败：{bufErr}");
                return false;
            }
            if (pathCount == 0) { result = DpiSetResult.PathNotFound; return true; }

            var paths = new DCI_PATH_INFO[pathCount];
            var modes = new DCI_MODE_INFO[modeCount];
            var qdcErr = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes);
            if (qdcErr != 0)
            {
                AppLog.Warn($"DisplayConfig QueryDisplayConfig 失败：{qdcErr}");
                return false;
            }

            for (var i = 0; i < pathCount; i++)
            {
                // 用 SOURCE_NAME 把每条路径映射回 GDI 设备名（\\.\DISPLAYn）
                var src = new DCI_SOURCE_NAME();
                src.Header.Type = DCFG_GET_SOURCE_NAME;
                src.Header.AdapterId = paths[i].SourceInfo.AdapterId;
                src.Header.Id = paths[i].SourceInfo.Id;
                src.Header.Size = Marshal.SizeOf<DCI_SOURCE_NAME>();
                if (DisplayConfigGetDeviceInfo(ref src) != 0) continue;
                if (!string.Equals(src.ViewGdiDeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) continue;

                // 幂等检查：当前步进已等于目标就不再下发
                var cur = new DCI_DPI_VALUE();
                cur.Header.Type = DCFG_GET_DPI_VALUE;
                cur.Header.AdapterId = paths[i].SourceInfo.AdapterId;
                cur.Header.Id = paths[i].SourceInfo.Id;
                cur.Header.Size = Marshal.SizeOf<DCI_DPI_VALUE>();
                if (DisplayConfigGetDeviceInfo(ref cur) == 0 && cur.DpiValue == steps)
                {
                    result = DpiSetResult.AlreadyAtTarget;
                    return true;
                }

                var set = new DCI_DPI_VALUE();
                set.Header.Type = DCFG_SET_DPI_VALUE;
                set.Header.AdapterId = paths[i].SourceInfo.AdapterId;
                set.Header.Id = paths[i].SourceInfo.Id;
                set.Header.Size = Marshal.SizeOf<DCI_DPI_VALUE>();
                set.DpiValue = steps;
                var r = DisplayConfigSetDeviceInfo(ref set);
                result = r == 0 ? DpiSetResult.Applied : DpiSetResult.ApiFailed;
                if (r != 0)
                    AppLog.Warn($"DisplayConfig SET_DPI_VALUE 返回 {r}（0=成功）");
                return true;
            }

            result = DpiSetResult.PathNotFound;
            AppLog.Warn($"DisplayConfig 活跃路径中未找到 {deviceName}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("DisplayConfig DPI 异常：" + ex.Message);
            return false;
        }
    }

    private const int DM_PELSWIDTH = 0x00800000;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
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
            // v1.2.63：去掉 0x100 野标志（DISP_CHANGE_BADFLAGS，实测每次返回 -4）。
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
