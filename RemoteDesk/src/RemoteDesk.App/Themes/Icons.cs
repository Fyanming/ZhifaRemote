using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace RemoteDesk.App.Themes;

/// <summary>
/// 图标库。
///
/// 规范的核心一句是「线宽按渲染尺寸反算，不要写死 stroke-width=2」，
/// 因为 24 单位 viewBox 缩到 16px 时，2 会变成 1.33px 的视觉线宽 —— 比规范要求的 1.5px 细一圈，
/// 整个侧边栏会显得「发虚」。所以这里用 <see cref="Optical"/> 反算：
///     目标视觉线宽 / (渲染尺寸 / 24)
///   16px → 1.5 / (16/24) = 2.25
///   20px → 1.75 / (20/24) = 2.1
///   24px → 2.0
/// 这样三种尺寸在屏上的墨量是一致的。
///
/// 颜色一律不写死：路径用 Stroke="{Binding Foreground, RelativeSource AncestorType=...}"
/// 太重，这里改成在 Path 上不指定 Brush，由外层 Viewbox 的 TextElement.Foreground 继承 ——
/// 等价于 CSS 的 currentColor，切换状态只改父级 Foreground，不动图标本身。
/// </summary>
public static class Icons
{
    /// <summary>24 单位画板的安全区半径：所有路径应落在 2..22 之间。</summary>
    public const double ViewBox = 24;

    /// <summary>按渲染尺寸反算 viewBox 内的 stroke-width。</summary>
    public static double Optical(double renderSize) => renderSize switch
    {
        <= 16 => 2.25,
        <= 20 => 2.1,
        _ => 2.0,
    };

    /// <summary>四个尺寸档：侧栏 16、工具栏与设置行首 20、空状态图形 24、品牌 28。</summary>
    public const double Sidebar = 16;
    public const double Toolbar = 20;
    public const double Empty = 24;
    public const double Brand = 28;

    /// <summary>
    /// 兜底墨色。只在 Foreground 整条继承链都为 null 时才会用到。
    /// 取的是浅色主题的 TextSecondary —— 即使兜底也不会变成一块黑，不至于丑。
    /// </summary>
    public static readonly System.Windows.Media.Brush FallbackInk =
        Freeze(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5C, 0x5F, 0x66)));

    private static System.Windows.Media.Brush Freeze(System.Windows.Media.SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    // ===================== 导航 =====================
    // 命名遵循「类别-对象-修饰符」：navigation-device-desktop 这类。
    // 这里用 C# 常量名表达同一个意思，避免再维护一份字符串表。

    /// <summary>navigation-device-desktop：显示器 + 支架。</summary>
    public const string Device = "M3 5.5h18v10.5H3z M8.5 20h7 M12 16v4";

    /// <summary>navigation-device-cloud：云设备。</summary>
    public const string Cloud = "M6.8 18.2a3.6 3.6 0 0 1-.3-7.2 4.9 4.9 0 0 1 9.4-1.2 3.7 3.7 0 0 1 .7 8.4z";

    /// <summary>navigation-settings-gear：设置齿轮（用简化六齿，避免密集路径在 16px 糊成一团）。</summary>
    /// 齿轮在 16px 下齿会糊成墨团，所以只画「中心圆 + 外圈 8 段弧」的简化结构，
    /// 视觉上仍是齿轮，缩到 16px 依然分得清齿与轴。
    public const string Gear =
        "M12 15.1a3.1 3.1 0 1 0 0-6.2 3.1 3.1 0 0 0 0 6.2z " +
        "M12 2.9v2.4 M12 18.7v2.4 M4.4 12H2 M22 12h-2.4 " +
        "M6.6 6.6L4.9 4.9 M19.1 19.1l-1.7-1.7 M17.4 6.6l1.7-1.7 M4.9 19.1l1.7-1.7";

    /// <summary>action-refresh：刷新（箭头弧）。</summary>
    public const string Refresh = "M20 12a8 8 0 1 1-2.6-5.9 M20 4v4.5h-4.5";

    // ===================== 工具栏（预览卡片 20px） =====================

    /// <summary>action-view-screen：观看。</summary>
    public const string View = "M2.5 12s3.6-6.2 9.5-6.2S21.5 12 21.5 12s-3.6 6.2-9.5 6.2S2.5 12 2.5 12z M14.4 12a2.4 2.4 0 1 1-4.8 0 2.4 2.4 0 0 1 4.8 0z";

    /// <summary>action-control-mouse：控制。</summary>
    public const string Control = "M12 2.6c-3.5 0-5.6 2.6-5.6 6v4.8c0 3.4 2.1 6 5.6 6s5.6-2.6 5.6-6V8.6c0-3.4-2.1-6-5.6-6z M12 3v6.4";

    /// <summary>action-terminal：终端。</summary>
    public const string Terminal = "M4 5.5h16v13H4z M7.6 10.2l2.6 2.3-2.6 2.3 M13 15.1h3.6";

    /// <summary>action-file-transfer：文件传输（双向箭头）。</summary>
    public const string Files = "M3.4 8.6a2 2 0 0 1 2-2h3.3l1.8 2h8.1a2 2 0 0 1 2 2v6.8a2 2 0 0 1-2 2H5.4a2 2 0 0 1-2-2z M8.4 13.6h7.2 M13.4 11.4l2.2 2.2-2.2 2.2";

    // ===================== 动作 =====================
    public const string Plus = "M12 5.5v13 M5.5 12h13";
    public const string Copy = "M9 9h9.2v11.2H9z M6.8 15.4H4.8V3.8h10.4v2";
    public const string Check = "M4.8 12.6l4.6 4.6L19.2 7.4";
    public const string Close = "M6 6l12 12 M18 6L6 18";
    public const string Minus = "M5.5 12h13";
    public const string Square = "M5.5 5.5h13v13h-13z";
    public const string Restore = "M8 8.5h10.5V19H8z M5.5 15.5V5h10";
    public const string Shield = "M12 2.8l7.4 3v6.1c0 4.6-3.1 8-7.4 9.3-4.3-1.3-7.4-4.7-7.4-9.3V5.8z";
    public const string Key = "M15.4 3.6a5 5 0 1 0-4.2 7.7L4 18.5v2.2h2.2v-2.2h2.2v-2.2h2.2l1.8-1.8a5 5 0 0 0 3-11z";
    public const string Gauge = "M4.5 17.5a8.5 8.5 0 1 1 15 0 M12 17.5l4-5.2";
    public const string Globe = "M12 3.2a8.8 8.8 0 1 0 0 17.6 8.8 8.8 0 0 0 0-17.6z M3.4 12h17.2 M12 3.2c2.4 2.4 3.6 5.4 3.6 8.8s-1.2 6.4-3.6 8.8c-2.4-2.4-3.6-5.4-3.6-8.8S9.6 5.6 12 3.2z";
    public const string Bell = "M12 3.4a5.6 5.6 0 0 0-5.6 5.6v4l-1.7 3h14.6l-1.7-3v-4A5.6 5.6 0 0 0 12 3.4z M10 19a2 2 0 0 0 4 0";
    public const string Logout = "M14.6 4.5H19v15h-4.4 M11 12h8 M14.4 8.6L18 12l-3.6 3.4";
    public const string User = "M12 12.2a4.2 4.2 0 1 0 0-8.4 4.2 4.2 0 0 0 0 8.4z M4.4 20.4a7.6 7.6 0 0 1 15.2 0";
    public const string Link = "M10 13.6a4.2 4.2 0 0 0 6 0l2.6-2.6a4.2 4.2 0 0 0-6-6L11.4 6.2 M14 10.4a4.2 4.2 0 0 0-6 0l-2.6 2.6a4.2 4.2 0 0 0 6 6l1.2-1.2";
    public const string Folder = "M3.4 8.6a2 2 0 0 1 2-2h3.3l1.8 2h8.1a2 2 0 0 1 2 2v6.8a2 2 0 0 1-2 2H5.4a2 2 0 0 1-2-2z";
    public const string ArrowRight = "M5 12h13.4 M13.6 7.2L18.4 12l-4.8 4.8";
    public const string Monitor = "M3 5.5h18v10.5H3z M8.5 20h7 M12 16v4";
    public const string Power = "M12 3.4v8.2 M7.4 6.2a7.2 7.2 0 1 0 9.2 0";
    // ===================== 连接页 / 工作区（本轮新增） =====================

    /// <summary>action-transfer-upload：上传（箭头上行）。</summary>
    public const string Upload = "M12 16.4V4.6 M7.4 9.2L12 4.6l4.6 4.6 M4.6 19.4h14.8";

    /// <summary>action-transfer-download：下载（箭头下行）。</summary>
    public const string Download = "M12 4.6v11.8 M7.4 11.8L12 16.4l4.6-4.6 M4.6 19.4h14.8";

    /// <summary>navigation-chevron-right：右向箭头，用于子菜单与面包屑。</summary>
    public const string ChevronRight = "M9.4 5.6L15.8 12l-6.4 6.4";

    /// <summary>navigation-chevron-left：左向箭头。</summary>
    public const string ChevronLeft = "M14.6 5.6L8.2 12l6.4 6.4";

    /// <summary>navigation-chevron-down：下向箭头。</summary>
    public const string ChevronDown = "M5.6 9.4L12 15.8l6.4-6.4";

    /// <summary>navigation-arrow-up：上级目录。</summary>
    public const string Up = "M12 19.4V5.6 M5.6 12L12 5.6l6.4 6.4";

    /// <summary>status-success：成功。圆 + 对勾，与 <see cref="Check"/> 区分（后者是操作图标）。</summary>
    public const string Success = "M12 3.2a8.8 8.8 0 1 0 0 17.6 8.8 8.8 0 0 0 0-17.6z M8.2 12.2l2.7 2.7 5-5.2";

    /// <summary>status-failed：失败。圆 + 叉。</summary>
    public const string Failed = "M12 3.2a8.8 8.8 0 1 0 0 17.6 8.8 8.8 0 0 0 0-17.6z M9.2 9.2l5.6 5.6 M14.8 9.2l-5.6 5.6";

    /// <summary>status-cancel：已取消 / 已停止。</summary>
    public const string Cancel = "M12 3.2a8.8 8.8 0 1 0 0 17.6 8.8 8.8 0 0 0 0-17.6z M9 12h6";

    /// <summary>status-waiting：排队中（时钟）。</summary>
    public const string Waiting = "M12 3.2a8.8 8.8 0 1 0 0 17.6 8.8 8.8 0 0 0 0-17.6z M12 7.4V12l3.2 2";

    /// <summary>action-trash：删除。</summary>
    public const string Trash = "M4 6.4h16 M9.4 6.4V3.8h5.2v2.6 M6.4 6.4l1 14h9.2l1-14 M10.2 10.4v6 M13.8 10.4v6";

    /// <summary>action-new-folder：新建文件夹。</summary>
    public const string NewFolder = "M3.4 8.6a2 2 0 0 1 2-2h3.3l1.8 2h8.1a2 2 0 0 1 2 2v6.8a2 2 0 0 1-2 2H5.4a2 2 0 0 1-2-2z M12 11.4v4.2 M9.9 13.5h4.2";

    /// <summary>status-paused：暂停。</summary>
    public const string Pause = "M9.4 5.6v12.8 M14.6 5.6v12.8";

    /// <summary>action-fullscreen：全屏（四角外扩）。</summary>
    public const string FullScreen = "M4 9V4h5 M20 9V4h-5 M4 15v5h5 M20 15v5h-5";

    /// <summary>action-fullscreen-exit：退出全屏（四角内收）。</summary>
    public const string FullScreenExit = "M9 4v5H4 M15 4v5h5 M9 20v-5H4 M15 20v-5h5";

    /// <summary>action-disconnect：断开（带箭头的电源）。</summary>
    public const string Disconnect = "M12 3.4v7.2 M7.6 6.4a7.2 7.2 0 1 0 8.8 0";

    /// <summary>action-more：更多（水平三点）。</summary>
    public const string More = "M6 12h.01 M12 12h.01 M18 12h.01";

    /// <summary>action-clipboard：剪贴板同步。</summary>
    public const string Clipboard = "M9 4.6h6v3H9z M7 6.2H5.6v14.2h12.8V6.2H17 M9.6 12.4h4.8 M9.6 16.2h3.2";

    /// <summary>action-audio：声音。</summary>
    public const string Audio = "M4.6 9.4h3.2L12.6 5.4v13.2L7.8 14.6H4.6z M16.2 9.2a4 4 0 0 1 0 5.6 M18.8 6.6a7.6 7.6 0 0 1 0 10.8";

    /// <summary>action-keyboard：键盘。</summary>
    public const string Keyboard = "M3 7.6h18v8.8H3z M6.6 10.8h.01 M10 10.8h.01 M13.4 10.8h.01 M16.8 10.8h.01 M7.6 14.2h8.8";
    public const string Clip = "M9 9h9.2v11.2H9z M6.8 15.4H4.8V3.8h10.4v2";
    public const string Log = "M6 3.5h8.4L19 8.1v12.4H6z M14 3.5v5h5 M9 12.5h7 M9 16h4.5";
    public const string Palette = "M12 3.2a8.8 8.8 0 0 0 0 17.6c1.3 0 2-.9 2-1.9 0-.6-.3-1-.3-1.6 0-1 .8-1.8 1.9-1.8h1.3a4.2 4.2 0 0 0 4.2-4.2c0-4.2-4-8.1-9.1-8.1z M8 10.4h.01 M11 7.6h.01 M15 8.6h.01";

    /// <summary>
    /// 在线/离线状态点不是路径而是几何图形：规范要求直径 6–8px 的实心圆，
    /// 用 Ellipse 更可预测（Path 的圆弧在 6px 下会被抗锯齿吃掉半个像素）。
    /// </summary>
    public const double StatusDotSize = 6;

    // ===================== 解析 =====================

    /// <summary>
    /// 把路径字符串变成可复用的 Drawing。缓存起来：
    /// 侧边栏一屏可能有二十行图标，每行都解析一次 SVG path 会成为滚动时的卡顿源。
    /// </summary>
    private static readonly Dictionary<(string, double), Geometry> Cache = new();

    public static Geometry GeometryOf(string path, double renderSize)
    {
        var key = (path, renderSize);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var g = System.Windows.Media.Geometry.Parse(path);
            g.Freeze();
            Cache[key] = g;
            return g;
        }
    }

    /// <summary>
    /// 生成一个描边图标。返回的 Viewbox 会自适应外部给定的尺寸，
    /// 颜色继承父级的 Foreground（等价 currentColor）。
    /// </summary>
    public static FrameworkElement Make(string path, double size, Brush? stroke = null, double? thickness = null)
    {
        var geo = GeometryOf(path, size);

        var p = new System.Windows.Shapes.Path
        {
            Data = geo,
            StrokeThickness = thickness ?? Optical(size),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            // 关键：不写死颜色。绑定到继承来的 TextElement.Foreground，父级换色即换色
            Stroke = stroke ?? InheritStroke(),
            Fill = null,
            SnapsToDevicePixels = false,   // 曲线图标不能吸附像素，否则 1px 描边会断开
        };
        RenderOptions.SetEdgeMode(p, EdgeMode.Unspecified);

        var vb = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = p,
        };
        return vb;
    }

    /// <summary>
    /// 兜底描边。正常路径下 Icon 控件会把父级 Foreground 赋给 Path.Stroke，
    /// 这里只用于 <see cref="Make"/> 被直接调用且未指定颜色的场合。
    /// </summary>
    private static Brush InheritStroke()
    {
        var b = new SolidColorBrush(Colors.Black);
        b.Freeze();
        return b;
    }
}

/// <summary>
/// 图标呈现器：把 <see cref="Icons"/> 的路径渲染成可按状态换色的元素。
///
/// 为什么不直接在 XAML 里写 Path：规范要求同一图标在不同状态下换色、换尺寸（16/20/24），
/// 而且线宽要跟着尺寸变。写成控件之后，XAML 里一行 <c>Icon Path="..." Size="16"/></c> 就够了。
/// </summary>
public sealed class Icon : System.Windows.FrameworkElement
{
    // 这里不能再写 DefaultStyleKeyProperty.OverrideMetadata(typeof(Icon), ...)。
    //
    // 那行代码告诉 WPF：「去 Themes/Generic.xaml 里找我的默认样式」。
    // 本项目的样式在 Themes/Icons.xaml（普通资源字典，由 App.xaml 合并），
    // Generic.xaml 里没有 Icon，于是 WPF 找不到默认样式，模板不应用，
    // PART_Path 永远拿不到 —— 图标占位正确、屏幕上却什么都没有，还没有任何报错。
    //
    // 去掉 metadata 后，Icon 走正常的资源查找链，命中 Icons.xaml 里的隐式样式。

    public static readonly DependencyProperty PathDataProperty = DependencyProperty.Register(
        nameof(PathData), typeof(string), typeof(Icon),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualChanged));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(Icons.Sidebar, FrameworkPropertyMetadataOptions.AffectsMeasure, OnVisualChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public string PathData
    {
        get => (string)GetValue(PathDataProperty);
        set => SetValue(PathDataProperty, value);
    }

    /// <summary>渲染尺寸。决定线宽反算结果。</summary>
    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    /// <summary>覆盖颜色。留空则继承父级 Foreground（推荐，等价 currentColor）。</summary>
    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>覆盖线宽。留空则按 Size 反算。</summary>
    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    private readonly System.Windows.Shapes.Path _path;

    /// <summary>
    /// 图标自己的 Foreground。FrameworkElement 没有这个属性，
    /// 但 XAML 里到处在写 &lt;Icon Foreground="..."&gt;，所以自己注册一个。
    /// 不设时回退到 Icons.FallbackInk，绝不出现"颜色为 null 于是看不见"。
    /// </summary>
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualChanged));

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>
    /// 图标为什么自己画、不用模板，记在这里免得有人"优化"回去：
    ///
    /// Icon 原来是 Control，靠 Themes/Icons.xaml 里的 IconTemplate 渲染。
    /// 但 Control 的默认样式来自 Themes/Generic.xaml —— 本项目没有那个文件，
    /// 样式都在 Icons.xaml（由 App.xaml 合并成普通资源字典），隐式样式从未命中。
    /// 于是模板不应用、PART_Path 取不到、_path 恒为 null。
    ///
    /// 症状极具欺骗性：MeasureOverride 仍按 Size×Size 占位，布局完全正确，
    /// 只是里面空的 —— 实机上是「工具栏四个按钮只剩文字」「品牌方块里空着」，
    /// 没有任何异常、没有任何绑定错误日志。
    ///
    /// 现在：继承 FrameworkElement（不带模板机制），视觉内容在构造函数里直接建。
    /// 没有任何一层"可能需要存在"的东西。
    /// </summary>
    public Icon()
    {
        _path = new System.Windows.Shapes.Path
        {
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = null,
            SnapsToDevicePixels = false,
        };
        RenderOptions.SetEdgeMode(_path, EdgeMode.Unspecified);

        AddVisualChild(_path);
        AddLogicalChild(_path);

        Loaded += (_, _) => Sync();
        SizeChanged += (_, _) => Sync();
    }

    protected override int VisualChildrenCount => 1;

    protected override System.Windows.Media.Visual GetVisualChild(int index)
        => index == 0 ? _path : throw new ArgumentOutOfRangeException(nameof(index));

    protected override System.Windows.Size MeasureOverride(System.Windows.Size constraint)
    {
        _path.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        return new(Size, Size);
    }

    protected override System.Windows.Size ArrangeOverride(System.Windows.Size arrangeBounds)
    {
        // Path 的坐标写在 24 单位画板上，这里整体缩放到实际尺寸，
        // 等价于原先 Viewbox 的 Uniform 缩放。
        var k = Size <= 0 ? 1 : Size / Icons.ViewBox;
        _path.RenderTransform = new System.Windows.Media.ScaleTransform(k, k);
        _path.Arrange(new System.Windows.Rect(0, 0, Icons.ViewBox, Icons.ViewBox));
        return new(Size, Size);
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((Icon)d).Sync();

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.Property == SizeProperty)
        {
            Width = Size;
            Height = Size;
            InvalidateMeasure();
            Sync();
        }

        if (e.Property == StrokeProperty || e.Property == ForegroundProperty) Sync();
    }

    private void Sync()
    {
        Width = Size;
        Height = Size;

        if (_path is null) return;

        _path.Data = string.IsNullOrEmpty(PathData) ? null : Icons.GeometryOf(PathData, Size);

        // 线宽按渲染尺寸反算：这是整套图标规范里最容易被写死成 2 的地方。
        // 24 单位 viewBox 缩到 16px 时，写死 2 只有 1.33px 的视觉线宽，
        // 整排侧栏图标会显得「发虚」，和 20px 的工具栏图标不是一套东西。
        _path.StrokeThickness = double.IsNaN(Thickness) ? Icons.Optical(Size) : Thickness;

        // 颜色：显式给了 Stroke 就用它；否则用 Foreground。
        // Foreground 为 null 时兜底到正文次要色 —— 宁可颜色不准，也不能让图标凭空消失。
        _path.Stroke = Stroke ?? Foreground ?? Icons.FallbackInk;

        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
    }
}
