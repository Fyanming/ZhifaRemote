using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace RemoteDesk.App.Themes;

/// <summary>
/// 材质层：毛玻璃与亚克力。
///
/// WPF 没有 backdrop-filter，能做到「后面真的在动」的整窗口模糊只有一条路：
/// 给窗口挂 <c>SetWindowCompositionAttribute</c> 的 <c>ACCENT_ENABLE_ACRYLICBLURBEHIND</c>。
/// 但这有代价，而且是能否交付的代价：
///   · 必须 <c>AllowsTransparency=True</c> → 关掉硬件加速的 DWM 合成路径，大窗口掉帧
///   · 必须 <c>WindowStyle=None</c> → 自己画阴影、自己处理最大化
///   · Win10 早期版本上开启后，同进程的其他窗口在远程画面刷新时会闪
///
/// 所以这里的策略是：**主窗口保持普通窗口**（远程画面要 60fps），
/// 只有 HUD、下拉菜单这类小面积的浮层才尝试真材质；一旦系统说不行，
/// 就退回到 <see cref="FakeAcrylic"/>：静态半透明底 + 极轻的噪声纹理。
/// 在 32px 高的工具条上，两者的观感差异远小于「掉帧」带来的差异。
/// </summary>
public static class Materials
{
    /// <summary>用户是否在系统里关掉了「透明效果」（辅助功能 → 视觉效果）。</summary>
    public static bool TransparencyDisabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                // 0 = 关闭透明效果。缺失时按「开启」处理（Win10 1803 之前没有这个键）
                return key?.GetValue("EnableTransparency") is int v && v == 0;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>是否在省电模式。省电时用户要的是续航，不是毛玻璃。</summary>
    public static bool OnBatterySaver
    {
        get
        {
            try
            {
                var status = new SystemPowerStatus();
                if (!GetSystemPowerStatus(ref status)) return false;
                // ACLineStatus: 0 = 电池供电；SystemStatusFlag: 1 = 省电模式
                return status.ACLineStatus == 0 || status.SystemStatusFlag == 1;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 是否允许使用真材质。三个否决条件：系统关了透明、用户在省电、动效被要求减弱。
    /// 后两项分别对应规范的「电池模式」与「prefers-reduced-transparency」。
    /// </summary>
    public static bool CanUseRealMaterial =>
        Services.Settings.Current.HudGlass &&
        !TransparencyDisabled && !OnBatterySaver && !Motion.Reduced;

    /// <summary>
    /// 尝试给窗口开启亚克力。返回 false 表示调用方应该改用 <see cref="FakeAcrylic"/>。
    ///
    /// 注意：这个调用成功也不代表视觉上一定有模糊 —— Win11 22H2 之后
    /// 系统会把第三方进程的亚克力降级成半透明纯色。所以**不要依赖它的返回值做布局决策**，
    /// 只用来决定「要不要额外画一层噪声」。
    /// </summary>
    public static bool TryEnableAcrylic(Window window, uint tint = 0x99101010, double opacity = 0.85)
    {
        if (!CanUseRealMaterial) return false;

        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return false;

            var accent = new AccentPolicy
            {
                AccentState = AccentState.EnableAcrylicBlurBehind,
                // 颜色是 ABGR。tint 里的 A 同时表示不透明度，
                // 太高会把后面的内容完全盖住，等于没开；太低又看不清文字。
                GradientColor = tint,
                AccentFlags = 0x20 | 0x40 | 0x80,   // 四边都画
                AnimationId = 0,
            };

            var size = Marshal.SizeOf<AccentPolicy>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WindowCompositionAttribute.AccentPolicy,
                    Data = ptr,
                    SizeOfData = size,
                };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch (Exception ex)
        {
            Services.AppLog.Debug("开启亚克力失败，退回静态半透明：" + ex.Message);
            return false;
        }
    }

    /// <summary>关闭材质（窗口销毁前调用，避免残影）。</summary>
    public static void DisableAcrylic(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var accent = new AccentPolicy { AccentState = AccentState.Disabled };
            var size = Marshal.SizeOf<AccentPolicy>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WindowCompositionAttribute.AccentPolicy,
                    Data = ptr,
                    SizeOfData = size,
                };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            // 关不掉不影响正确性：窗口已经要销毁了
        }
    }

    /// <summary>
    /// 静态半透明底的等效色。真材质不可用时用它，并把不透明度调高一点：
    /// 没有模糊时，低透明度会让后面的画面「透」到文字上，可读性反而比纯色更差。
    /// </summary>
    public static Color SolidFallback(Color tint, double opacity) =>
        Color.FromArgb((byte)Math.Clamp(opacity * 255 + 40, 0, 255), tint.R, tint.G, tint.B);

    // ===================== P/Invoke =====================

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public AccentState AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    private enum AccentState
    {
        Disabled = 0,
        EnableBlurBehind = 3,
        EnableAcrylicBlurBehind = 4,
        EnableHostBackdrop = 5,
    }

    private enum WindowCompositionAttribute
    {
        AccentPolicy = 19,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public WindowCompositionAttribute Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(ref SystemPowerStatus status);
}

/// <summary>
/// 噪声纹理：给静态半透明底加一点点颗粒，避免大面积纯色渐变出现色带（banding）。
///
/// 只在 fake 材质上用。真亚克力不需要 —— 系统自带的模糊本身就带噪声。
/// </summary>
public static class NoiseTexture
{
    private static Brush? _brush;

    public static Brush? Get(double opacity = 0.035)
    {
        if (_brush is not null) return _brush;
        try
        {
            const int size = 64;
            var pixels = new byte[size * size * 4];
            var rnd = new Random(20261120);   // 固定种子：每次启动的纹理一样，避免看起来「在闪」

            for (var i = 0; i < size * size; i++)
            {
                var v = (byte)rnd.Next(0, 256);
                pixels[i * 4 + 0] = v;
                pixels[i * 4 + 1] = v;
                pixels[i * 4 + 2] = v;
                pixels[i * 4 + 3] = (byte)(opacity * 255);
            }

            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
                size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
            bmp.Freeze();

            var brush = new ImageBrush(bmp)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, size, size),
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.None,
            };
            brush.Freeze();

            _brush = brush;
            return brush;
        }
        catch
        {
            return null;
        }
    }
}
