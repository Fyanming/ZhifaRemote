using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteDesk.App.Controls;
using RemoteDesk.App.Media;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Views;

/// <summary>
/// 远控工作区窗口（控制端）。
///
/// 三层：画面 / 面板（终端·文件）/ HUD。
/// 终端与文件是同一会话上的两个面板，不重开会话 —— 一次连接一份票据，
/// 重开会话会撞房间，也会让对方「允许观看」的确认弹两次。
/// </summary>
public partial class SessionWindow : Window
{
    private readonly SessionCoordinator _coordinator;
    private readonly ConnectTarget _target;
    private readonly bool _viewOnly;

    /// <summary>端口映射客户端（v1.2.46）：监听本机端口，把连接经会话转到被控端。</summary>
    private PortForwardClient? _portForwards;

    /// <summary>会话级命令流。避开终端(1)与文件(2)，免得一次「切画质」被当成终端输入。</summary>
    private const ushort ControlStreamId = 0x0003;

    /// <summary>
    /// 面板（终端/文件）是否正占着整个客户区。
    /// 判据用「画面层是否还可见」而不是 PanelLayer.Visibility：
    /// 转场期间两者都是 Visible，这段时间既不该把键盘送给远端，也不该被面板吃掉。
    /// </summary>
    private bool IsPanelActive => PanelLayer.Visibility == Visibility.Visible || ScreenLayer.Visibility != Visibility.Visible;

    private RemoteSession? _session;
    private SystemKeyHook? _systemKeyHook;
    private TerminalPanel? _terminal;
    private FilePanel? _files;

    private WriteableBitmap? _frame;
    private int _remoteWidth;
    private int _remoteHeight;
    private bool _closed;
    /// <summary>主窗口在允许下一次连接前等待它，防止旧中继/打洞资源未释放就重连。</summary>
    public Task CleanupTask { get; private set; } = Task.CompletedTask;

    // ---- 视频解码（v1.2.48）----
    //
    // 被控端可能发两种画面：JPEG 脏块（Media）或 H.264 整帧（Video）。
    // 这里用第二个独立队列消费视频帧：解码是纯 CPU，绝不能在 UI 线程做；
    // 队列有界且「丢最旧」，解码跟不上时宁可跳帧也不让延迟累积。
    private readonly System.Threading.Channels.Channel<VideoFrame> _videoQueue =
        System.Threading.Channels.Channel.CreateBounded<VideoFrame>(
            new System.Threading.Channels.BoundedChannelOptions(8)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });

    private Task? _videoDecodeTask;
    private H264Sharp.H264Decoder? _videoDecoder;
    private H264Sharp.RgbImage? _videoRgb;
    private int _videoDecodeWidth;
    private int _videoDecodeHeight;
    private bool _videoActive;
    private long _lastVideoKeyframeRequestAt;
    private long _lastMediaRefreshRequestAt;
    private int _videoDecodeFailures;
    private long _lastVideoDecodeOkAt;
    private long _lastMediaAppliedAt;
    private long _lastMediaPacketAt;
    private long _lastVideoPacketAt;
    private long _lastPictureNudgeAt;
    private long _sessionConnectedAt = Environment.TickCount64;
    private long _firstVideoFailureAt;
    private int _videoFallbackRequested;
    private long _lastVideoFallbackRequestAt;
    private long _videoFramesSeen;
    private long _videoFramesDecoded;

    // ---- 状态药丸 ----
    private DispatcherTimer? _pillTimer;

    // ---- 性能面板 ----
    private readonly DispatcherTimer _stats;
    private int _framesSinceTick;
    private long _bytesSinceTick;
    private DateTime _lastStats = DateTime.UtcNow;
    private double _fps;
    private bool _statsVisible;

    // 延迟测量：每秒发一个 ping，pong 带回同一 token，差值就是画面链路的往返延迟。
    // 用 EMA 平滑（单次抖动不跳数字），3 秒没回包显示「超时」而不是沿用旧值。
    private ulong _pingSeq;
    private readonly Dictionary<ulong, long> _pingSentAt = new();
    private double _rttEma = double.NaN;
    private long _lastPongTimestamp;
    private static readonly long StopwatchFrequency = System.Diagnostics.Stopwatch.Frequency;

    // ---- 菜单 ----
    private DispatcherTimer? _submenuDelay;
    private bool _menuOpen;

    // ---- 鼠标按键状态上报（防拖拽卡死）----
    private DispatcherTimer? _mouseStateTimer;
    private byte _lastReportedMask = 0xFF; // 初值故意不等于任何真实状态，保证第一次一定发

    // ---- 输入诊断（控制中心开关）----
    private bool _probeOn;
    private int _peerMask = -1;                     // -1 = 还没收到过上报
    private DispatcherTimer? _probeTimer;           // 本地计数每 0.25s 刷一次
    private System.Windows.Controls.TextBlock _probeText = null!;

    public SessionWindow(SessionCoordinator coordinator, ConnectTarget target, bool viewOnly)
    {
        InitializeComponent();
        StartMediaDecodeLoop();
        _coordinator = coordinator;
        _target = target;
        _viewOnly = viewOnly;

        _stats = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _stats.Tick += (_, _) => TickStats();

        Title = target.HostName + " — 纸伐远程";

        Loaded += OnLoaded;
        Closed += OnClosed;

        // 鼠标一动就唤出 HUD：HUD 的显隐完全由活动驱动，没有「常驻」选项
        PreviewMouseMove += (_, _) => Hud.NotifyPointerActivity();
        PreviewMouseDown += (_, _) => Hud.NotifyPointerActivity();

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;

        // Win+D / Alt+Tab 等系统热键 WPF 收不到，只能靠低级键盘钩子吞掉并转发远端。
        _systemKeyHook = new SystemKeyHook
        {
            ShouldIntercept = () => IsActive && !IsPanelActive && !_viewOnly && _session is not null,
            KeyIntercepted = (vk, down) => Send(new InputEvent
            {
                Kind = down ? InputEventKind.KeyDown : InputEventKind.KeyUp,
                VirtualKey = (ushort)vk,
                Modifiers = (byte)Keyboard.Modifiers,
            }),
        };
        _systemKeyHook.Install();

        Deactivated += (_, _) => { ReleaseHeldInput(); ReleaseHeldMouseButtons("窗口失活"); };
        // 回到窗口、鼠标回到画面：把本地按键记账和系统真实状态对一次账。
        // 「按着左键移出窗口 → 在窗口外松手 → 回来」这条路最容易让账本里留一个并不存在的按下，
        // 被控端于是一直以为左键按着，整个桌面处于拖拽中，点什么都没反应。
        Activated += (_, _) => ResyncInputState();
        MouseArea.MouseEnter += (_, _) => ResyncInputState();

        MouseArea.MouseMove += OnMouseMove;
        MouseArea.MouseDown += OnMouseDown;
        MouseArea.MouseUp += OnMouseUp;
        MouseArea.MouseWheel += OnMouseWheel;

        ApplyViewerMode();
        InitQualityLabel();
        UpdateClipboardLabel();

        // 材质：默认走「静态半透明 + 无噪声」。
        //
        // 为什么不默认开真亚克力：WPF 里开启 AccentPolicy 必须配合
        // AllowsTransparency=True 与 WindowStyle=None，而这两项会关掉硬件合成路径 ——
        // 远程画面要 60fps，为了 32px 高的一条工具栏牺牲帧率是本末倒置。
        // 因此在会话窗口里稳定走「半透明纯色」（视觉上是同为 rgba(30,30,30,0.75) 的药丸底），
        // 真材质只在用户明确打开开关且系统允许时尝试（见 Materials.CanUseRealMaterial）。
        ApplyMaterial(attemptReal: Settings.Current.HudGlass);

        Root.SizeChanged += (_, _) => { if (_menuOpen) AnchorMenus(); };

        // 输入诊断读数：浮在画面中下方，只在开关打开时可见。
        // 放根 Grid 而不是 MouseArea 里，避免抢鼠标事件（IsHitTestVisible=false）。
        _probeText = new System.Windows.Controls.TextBlock
        {
            Text = "输入诊断：等待被控端上报…",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 24),
            Padding = new Thickness(10, 6, 10, 6),
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 760,
            Foreground = (System.Windows.Media.Brush)FindResource("HudTextTertiary"),
            Background = (System.Windows.Media.Brush)FindResource("HudFillSolid"),
        };
        Root.Children.Add(_probeText);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _session = _coordinator.Session;
        if (_session is null)
        {
            ShowPill("会话尚未建立，请重新连接。", isError: true);
            return;
        }

        _session.MediaReceived += OnMedia;
        _session.MediaGapDetected += OnMediaGap;

        // 视频通道（v1.2.48）：被控端探测到可用 H.264 编码器时会发整帧视频，
        // 与 JPEG 脏块共用同一个 WriteableBitmap 画布，用户无感知地切换。
        _session.VideoReceived += OnVideo;
        _session.VideoGapDetected += OnVideoGap;
        StartVideoDecodeLoop();

        // 远端光标走独立控制帧，直接喂给本机合成的光标层：
        // 不进画面块、不过 JPEG、不受画面帧率约束，这是"跟手"的第一层。
        // 第二层（v1.2.37）是本地预测：指针一动就先把精灵画在指针下，
        // 被控端回报只负责换图标与停手后校正——不再等一整圈往返才看见光标。
        // 只读模式不显示合成光标——那种情况下保留本机系统箭头，用户能正常操作本机 UI。
        _session.CursorReceived += cur =>
        {
            if (_viewOnly) return;
            Dispatcher.InvokeAsync(() => OnRemoteCursor(cur));
        };

        MouseArea.SizeChanged += (_, _) => RemoteCursor.Reposition();

        _session.LatencyProbeReceived += (pong, token) => Dispatcher.Invoke(() =>
        {
            if (!pong || !_pingSentAt.Remove(token, out var sentAt)) return;
            var rtt = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - sentAt) * 1000 / StopwatchFrequency;
            _lastPongTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _rttEma = double.IsNaN(_rttEma) ? rtt : _rttEma * 0.7 + rtt * 0.3;
        });

        // 交互模式全局隐藏本机系统光标：合成光标层是屏幕上唯一的箭头。
        // 元素级 Cursor=None 盖不住菜单项/窗口边框，那些地方会冒出第二个箭头——
        // 这就是"有时多个鼠标"的根因。OverrideCursor 是应用级的，能彻底压掉。
        if (!_viewOnly) Mouse.OverrideCursor = Cursors.None;

        // 画面通道状态：P2P 打洞成功后从「中继」切到「P2P」，失败/断开自动回落。
        // 只在性能面板里显示，不打扰主画面；用户可据此判断当前走的是哪条路。
        _session.MediaRouteChanged += route => Dispatcher.Invoke(() =>
        {
            RouteText.Text = route == "P2P" ? "通道：P2P 直连" : "通道：中继";
            RouteText.Foreground = route == "P2P"
                ? (System.Windows.Media.Brush)FindResource("Accent")
                : (System.Windows.Media.Brush)FindResource("HudTextTertiary");
        });
        UpdateRouteText();
        _coordinator.PunchStatusChanged += OnPunchStatusChanged;

        // 对端可能发来的「工作区命令」：目前只有画质切换。
        // 复用 Terminal 通道的 0x03 流：被控端不会在那里开终端，语义不会撞。
        _session.TerminalReceived += OnControlStreamReceived;
        _session.MouseStateReceived += OnPeerMouseState;
        _session.HostNoticeReceived += OnHostNotice;
        _session.ClosedByPeer += reason => Dispatcher.Invoke(() =>
        {
            ShowPill("对方已断开：" + reason, isError: true, sticky: true);
        });
        _session.Failed += args => Dispatcher.Invoke(() => ShowPill("连接中断：" + args.Message, isError: true, sticky: true));

        if (_viewOnly) _ = _session.SetViewerModeAsync(true);

        // 端口映射（v1.2.46）：控制端本机监听端口，字节流经会话转发到被控端。
        // 只读模式不提供：它没有输入权限，也不该顺带开出网络入口。
        if (!_viewOnly)
        {
            _portForwards = new PortForwardClient(_session);
            _portForwards.StatusChanged += status =>
                Dispatcher.InvokeAsync(() => ShowPill(status, life: TimeSpan.FromSeconds(3)));
            if (Settings.Current.AutoStartPortForward)
            {
                foreach (var rule in Settings.Current.PortForwardRules.Where(r => r.Enabled).ToArray())
                {
                    if (!_portForwards.Start(rule, out var error) && !string.IsNullOrWhiteSpace(error))
                        AppLog.Warn("端口映射自动启动失败：" + error);
                }
            }
        }

        StartMouseStateReport();

        ShowPill("已连接 · " + _target.HostName, life: TimeSpan.FromSeconds(2.4));
        Motion.EnterIn(MouseArea, fromY: 0, fromScale: 1);
        _stats.Start();
        MouseArea.Focus();
    }

    /// <summary>按当前会话的媒体路由刷新通道文字。</summary>
    private void UpdateRouteText()
    {
        var p2p = _session?.MediaRoute == "P2P";
        var suffix = _videoActive ? " · H.264" : "";
        RouteText.Text = (p2p ? "通道：P2P 直连" : "通道：中继") + suffix;
        RouteText.Foreground = p2p
            ? (System.Windows.Media.Brush)FindResource("Accent")
            : (System.Windows.Media.Brush)FindResource("HudTextTertiary");
    }

    /// <summary>打洞编排状态（申请票据/探测/等待/成功/回落），并入通道文字做即时反馈。</summary>
    private void OnPunchStatusChanged(string status)
    {
        Dispatcher.Invoke(() =>
        {
            if (_session?.MediaRoute == "P2P") { UpdateRouteText(); return; }
            RouteText.Text = "通道：中继（" + status + ")";        });
    }

    /// <summary>
    /// 0x03 流上的轻量命令：首字节 0x10 = 设置画质，第二字节是档位。
    /// 只在被控端生效 —— 控制端不应该被远端改画质。
    /// </summary>
    private void OnControlStreamReceived(ushort streamId, byte[] payload)
    {
        if (streamId != ControlStreamId || payload.Length < 2) return;
        if (!_session?.IsHost ?? true) return;

        if (payload[0] != TerminalCodec.SetQuality) return;

        var quality = Math.Clamp((int)payload[1], 0, QualityProfile.MaxQuality);
        if (Settings.Current.Quality == quality) return;

        Settings.Current.Quality = quality;
        Settings.Current.Save();
        AppLog.Info("对端把画质切换为 " + quality);

        // 档位影响块大小与 JPEG 质量，改完必须重建差分器：旧差分器的块网格已经不匹配了
        _coordinator.RestartPipeline(quality, Settings.Current.MaxFps);
    }

    // ===================== 材质 =====================

    /// <summary>
    /// 尝试真亚克力；失败则整窗用 <see cref="Materials.SolidFallback"/> 的近似纯色。
    ///
    /// 关键取舍：会话窗口不做 AllowsTransparency —— 远程画面要 60fps，
    /// 关掉硬件合成路径的代价远大于「HUD 后面的模糊质量」。
    /// 所以这里的亚克力是「窗口内浮层的近似」：半透明暗底 + 系统级模糊只在能开时生效。
    /// </summary>
    private void ApplyMaterial(bool attemptReal)
    {
        var real = attemptReal && Materials.TryEnableAcrylic(this);

        if (!real)
        {
            // 降级：把 HUD / 菜单的填充换成不透明一点的纯色，并叠噪声防色带
            var solid = new SolidColorBrush(Materials.SolidFallback(Color.FromRgb(30, 30, 30), 0.75));
            solid.Freeze();
            Resources["HudFill"] = solid;

            var menuSolid = new SolidColorBrush(Materials.SolidFallback(Color.FromRgb(26, 26, 28), 0.90));
            menuSolid.Freeze();
            Resources["MenuFill"] = menuSolid;
        }

        AppLog.Info($"工作区材质：{(real ? "系统亚克力" : "半透明纯色降级")}，" +
                    $"系统透明={!Materials.TransparencyDisabled}，省电={Materials.OnBatterySaver}");
    }

    // ===================== 画面 =====================

    private void OnMedia(MediaPacket packet)
    {
        Interlocked.Exchange(ref _lastMediaPacketAt, Environment.TickCount64);
        if (packet.Blocks.Count == 0) return; // 仅存活心跳，不进入解码队列、不计画面帧
        Interlocked.Increment(ref _framesSinceTick);

        // v1.2.47：JPEG 解码从 UI 线程挪到后台串行队列。
        //
        // 现场 2560×1600 的桌面，一帧全量解码 + 每块 CopyPixels 在 UI 线程要几十毫秒；
        // 连续画面时 UI 线程被解码占满，鼠标的 MouseMove 事件与光标精灵更新都排在它后面
        // ——表现就是「P2P 延迟很低，但鼠标还是不跟手」。网络不是瓶颈，UI 线程才是。
        // 解码（CPU）放后台，UI 线程只做一次 WritePixels（内存拷贝）。
        _mediaQueue.Writer.TryWrite(packet);
    }

    private readonly System.Threading.Channels.Channel<MediaPacket> _mediaQueue =
        System.Threading.Channels.Channel.CreateUnbounded<MediaPacket>(
            new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });

    private Task? _mediaDecodeTask;

    private void StartMediaDecodeLoop()
    {
        _mediaDecodeTask ??= Task.Run(MediaDecodeLoopAsync);
    }

    private async Task MediaDecodeLoopAsync()
    {
        await foreach (var packet in _mediaQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_closed) continue;

            List<DecodedBlock> decoded;
            try
            {
                decoded = DecodePacket(packet);
            }
            catch (Exception ex)
            {
                AppLog.Debug("画面解码失败：" + ex.Message);
                continue;
            }

            if (decoded.Count == 0) continue;

            // 串行 + 等待 UI 应用完再解下一包：保证块顺序正确，也天然形成背压，
            // 不会因为解码比绘制快而把几十帧的像素缓冲堆在内存里。
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed) return;
                    try { ApplyDecoded(packet, decoded); }
                    catch (Exception ex) { AppLog.Warn("绘制画面失败", ex); }
                }, DispatcherPriority.Render).Task.ConfigureAwait(false);
            }
            catch (TaskCanceledException) { }
        }
    }

    private readonly record struct DecodedBlock(int X, int Y, int W, int H, byte[] Pixels);

    /// <summary>纯 CPU：解 JPEG/PNG 并拷成 BGRA 缓冲，不碰任何 WPF 可视对象（可在后台线程跑）。</summary>
    private static List<DecodedBlock> DecodePacket(MediaPacket packet)
    {
        var list = new List<DecodedBlock>(packet.Blocks.Count);
        foreach (var b in packet.Blocks)
        {
            if (b.Width <= 0 || b.Height <= 0) continue;
            var bmp = DecodeBlock(b.Jpeg);
            if (bmp is null) continue;

            var buf = new byte[b.Width * b.Height * 4];
            bmp.CopyPixels(buf, b.Width * 4, 0);
            list.Add(new DecodedBlock(b.X, b.Y, b.Width, b.Height, buf));
        }
        return list;
    }

    /// <summary>
    /// 把一个媒体包里的脏块逐块贴到 WriteableBitmap，再一次性提交。
    ///
    /// 不能每块都 Lock/Unlock：那会打上百次从 UI 线程到渲染线程的同步，
    /// 60fps 下 CPU 直接吃满。按帧合并脏区是这里唯一的性能关键点。
    /// </summary>
    private void ApplyDecoded(MediaPacket packet, List<DecodedBlock> decoded)
    {
        // 空包已在 OnMedia 入口过滤；这里只处理真正的 JPEG 图像块。
        Interlocked.Exchange(ref _lastMediaAppliedAt, Environment.TickCount64);

        // 收到 JPEG 说明被控端已响应回退/全量请求。切回 JPEG 统计，
        // 并清除 H.264 失败状态，下一次切换编码器时重新给 IDR 机会。
        if (_videoActive)
        {
            _videoActive = false;
            UpdateRouteText();
        }
        Interlocked.Exchange(ref _videoDecodeFailures, 0);
        Interlocked.Exchange(ref _firstVideoFailureAt, 0);
        Interlocked.Exchange(ref _videoFallbackRequested, 0);

        // 逻辑尺寸以包里携带的「完整画面尺寸」为准：首帧全量会被拆成多个包，
        // 早期版本用当前包脏块的 maxRight/maxBottom 推画布，后到的包撑大画布时
        // 重建空白位图，之前写入的块全丢——表现为内容挤在一条窄带、其余全黑。
        // 现在每个包都带同一份完整尺寸，第一包就建对，后续包只写块不重建。
        // 尺寸为 0 是老端发的包，回退到旧的按脏块扩张逻辑（向下兼容）。
        var frameW = packet.FrameWidth;
        var frameH = packet.FrameHeight;
        var needRebuild = _frame is null;

        if (frameW > 0 && frameH > 0)
        {
            // 新端：画布就是完整画面尺寸，尺寸不变就不重建（关键：绝不丢已写入的块）
            if (_remoteWidth != frameW || _remoteHeight != frameH)
            {
                _remoteWidth = frameW;
                _remoteHeight = frameH;
                needRebuild = true;
                RemoteCursor.SetRemoteSize(_remoteWidth, _remoteHeight);
            }
        }
        else
        {
            // 老端兼容：按脏块边界扩张
            var maxRight = 0;
            var maxBottom = 0;
            foreach (var b in packet.Blocks)
            {
                maxRight = Math.Max(maxRight, b.X + b.Width);
                maxBottom = Math.Max(maxBottom, b.Y + b.Height);
            }
            if (maxRight > _remoteWidth || maxBottom > _remoteHeight)
            {
                _remoteWidth = Math.Max(_remoteWidth, maxRight);
                _remoteHeight = Math.Max(_remoteHeight, maxBottom);
                needRebuild = true;
                RemoteCursor.SetRemoteSize(_remoteWidth, _remoteHeight);
            }
        }

        foreach (var b in packet.Blocks) Interlocked.Add(ref _bytesSinceTick, b.Jpeg.Length);

        if (needRebuild)
        {
            _frame = new WriteableBitmap(_remoteWidth, _remoteHeight, 96, 96, PixelFormats.Bgra32, null);
            ScreenImage.Source = _frame;
            Placeholder.Visibility = Visibility.Collapsed;

            // 首帧 180ms 淡入：硬切换会让人以为窗口闪了一下
            ScreenImage.Opacity = 0;
            ScreenImage.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = Motion.EaseOut });

            SizeText.Text = $"{_remoteWidth}×{_remoteHeight}";
        }

        // 用局部变量承接：编译器能确认非空，且 Lock 期间不被字段改动影响。
        // 解码已经在后台做完，这里只做 WritePixels（内存拷贝），UI 线程不再被 JPEG 占用。
        var frame = _frame!;
        frame.Lock();
        try
        {
            foreach (var d in decoded)
            {
                frame.WritePixels(new Int32Rect(d.X, d.Y, d.W, d.H), d.Pixels, d.W * 4, 0);
            }
        }
        finally
        {
            frame.Unlock();
        }
    }

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    // ===================== 视频通道（v1.2.48） =====================

    private void OnVideo(VideoFrame frame)
    {
        Interlocked.Exchange(ref _lastVideoPacketAt, Environment.TickCount64);
        Interlocked.Increment(ref _videoFramesSeen);
        Interlocked.Increment(ref _framesSinceTick);
        Interlocked.Add(ref _bytesSinceTick, frame.Data.Length);
        if (!_videoActive)
        {
            _videoActive = true;
            AppLog.Info($"视频通道已启用：{frame.Width}×{frame.Height}，{frame.Codec}");
            UpdateRouteText();
        }
        _videoQueue.Writer.TryWrite(frame);
    }

    private void OnVideoGap()
    {
        // UDP 丢片导致整帧不完整：H.264 的参考链已断，必须尽快给一个 IDR
        Interlocked.Increment(ref _videoDecodeFailures);
        RequestVideoRecovery("丢帧", forceKeyframe: true);
    }

    private void OnMediaGap()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastMediaRefreshRequestAt) < 800) return;
        Interlocked.Exchange(ref _lastMediaRefreshRequestAt, now);
        var session = _session;
        if (session is null || _closed) return;
        AppLog.Info("检测到 JPEG 媒体包缺失，请求全量画面刷新");
        _ = session.RequestMediaFullRefreshAsync();
    }

    /// <summary>
    /// H.264 参考链损坏后，IDR 请求仍无法恢复时回退 JPEG。
    /// 不能无限等关键帧：某些驱动会持续吐出“标记为关键帧但无法解码”的包。
    /// </summary>
    private void RequestVideoRecovery(string why, bool forceKeyframe = false)
    {
        var session = _session;
        if (session is null || _closed) return;
        var now = Environment.TickCount64;
        var first = Interlocked.Read(ref _firstVideoFailureAt);
        if (first == 0)
        {
            first = now;
            Interlocked.Exchange(ref _firstVideoFailureAt, now);
        }

        if (now - first >= 4000)
        {
            // 限频重复请求：控制帧也可能丢失，不能只发一次就永远等待。
            if (Interlocked.CompareExchange(ref _videoFallbackRequested, 1, 0) == 0 ||
                now - Interlocked.Read(ref _lastVideoFallbackRequestAt) >= 3000)
            {
                Interlocked.Exchange(ref _lastVideoFallbackRequestAt, now);
                AppLog.Warn("H.264 持续无法恢复，请求被控端回退 JPEG 全量：" + why);
                _ = session.RequestVideoFallbackAsync();
            }
            return;
        }

        if (forceKeyframe || Volatile.Read(ref _videoDecodeFailures) >= 3)
            RequestVideoKeyframe(why);
    }

    private void StartVideoDecodeLoop()
    {
        _videoDecodeTask ??= Task.Run(VideoDecodeLoopAsync);
    }

    private async Task VideoDecodeLoopAsync()
    {
        await foreach (var frame in _videoQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_closed) continue;
            try
            {
                var w = Nv12Converter.EvenDown(frame.Width);
                var h = Nv12Converter.EvenDown(frame.Height);

                // 分辨率变化必须重建解码器与输出图像
                if (_videoDecoder is null || _videoDecodeWidth != w || _videoDecodeHeight != h)
                {
                    try { _videoRgb?.Dispose(); } catch { }
                    try { _videoDecoder?.Dispose(); } catch { }
                    _videoRgb = null;
                    _videoDecoder = null;

                    _videoDecoder = new H264Sharp.H264Decoder();
                    _videoDecoder.Initialize();
                    // 坑：H264Sharp 的 ImageFormat 语义是反的——Rgba 才输出 [B,G,R,A]，
                    // 正好是 WPF Bgra32 要的字节序；写 Bgra 反而得到 RGBA，颜色会红蓝互换。
                    _videoRgb = new H264Sharp.RgbImage(H264Sharp.ImageFormat.Rgba, w, h);
                    _videoDecodeWidth = w;
                    _videoDecodeHeight = h;
                    AppLog.Info($"H.264 解码器已就绪（{w}×{h}）");
                }

                var rgb = _videoRgb!;
                bool ok;
                try
                {
                    ok = _videoDecoder!.Decode(frame.Data, 0, frame.Data.Length, true, out _, ref rgb);
                }
                finally
                {
                    _videoRgb = rgb;
                }

                if (!ok)
                {
                    // 首帧只有 SPS/PPS 时返回 false 是正常的（交接文档 #29）；
                    // 连续失败或关键帧失败才请求恢复，避免对每个参数集都发 IDR。
                    var failures = Interlocked.Increment(ref _videoDecodeFailures);
                    if (frame.Keyframe || failures >= 3)
                        RequestVideoRecovery("解码失败", forceKeyframe: frame.Keyframe);
                    continue;
                }

                Interlocked.Exchange(ref _videoDecodeFailures, 0);
                Interlocked.Exchange(ref _firstVideoFailureAt, 0);
                Interlocked.Exchange(ref _lastVideoDecodeOkAt, Environment.TickCount64);
                Interlocked.Increment(ref _videoFramesDecoded);

                // 绝不能用 rgb.GetBytes()：该路径会踩坏原生缓冲，实测 0xc0000005 崩溃。
                var stride = rgb.Stride;
                var size = stride * h;
                if (stride <= 0 || size <= 0 || rgb.NativeBytes == IntPtr.Zero) continue;
                var pixels = new byte[size];
                System.Runtime.InteropServices.Marshal.Copy(rgb.NativeBytes, pixels, 0, size);

                await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed) return;
                    try { ApplyVideoFrame(w, h, pixels, stride); }
                    catch (Exception ex) { AppLog.Warn("绘制视频帧失败", ex); }
                }, DispatcherPriority.Render).Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Debug("视频解码异常：" + ex.Message);
                Interlocked.Increment(ref _videoDecodeFailures);
                RequestVideoRecovery("解码异常", forceKeyframe: true);
            }
        }
    }

    /// <summary>把一帧解码后的 BGRA 整屏写到画布。</summary>
    private void ApplyVideoFrame(int w, int h, byte[] pixels, int stride)
    {
        if (w <= 0 || h <= 0) return;

        if (_frame is null || _remoteWidth != w || _remoteHeight != h)
        {
            _remoteWidth = w;
            _remoteHeight = h;
            _frame = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            ScreenImage.Source = _frame;
            Placeholder.Visibility = Visibility.Collapsed;
            RemoteCursor.SetRemoteSize(w, h);
            SizeText.Text = $"{w}×{h}";

            ScreenImage.Opacity = 0;
            ScreenImage.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = Motion.EaseOut });
        }

        var frame = _frame!;
        frame.Lock();
        try
        {
            frame.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        }
        finally
        {
            frame.Unlock();
        }
    }

    /// <summary>请求关键帧（限频 500ms，避免丢包风暴里把控制通道打满）。</summary>
    private void RequestVideoKeyframe(string why)
    {
        var session = _session;
        if (session is null) return;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastVideoKeyframeRequestAt) < 500) return;
        Interlocked.Exchange(ref _lastVideoKeyframeRequestAt, now);
        AppLog.Debug("请求视频关键帧：" + why);
        _ = session.RequestVideoKeyframeAsync();
    }

    /// <summary>
    /// 解一个块。
    ///
    /// 画面块是 JPEG，光标贴片是 PNG（无损，避免光标边缘出现 JPEG 振铃）。
    /// 按魔数判断而不是靠 Quality 字段：魔数是内容自带的，老/新端混跑也不会错解。
    /// </summary>
    private static BitmapSource? DecodeBlock(byte[] data)
    {
        try
        {
            var isPng = data.Length > 8 && data.AsSpan(0, 8).SequenceEqual(PngSignature);

            using var ms = new System.IO.MemoryStream(data, writable: false);
            BitmapDecoder decoder = isPng
                ? new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
                : new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

            var frame = decoder.Frames[0];
            // 统一成 BGRA32：WritePixels 不接受其他格式，转换一次比逐块判断便宜
            return frame.Format == PixelFormats.Bgra32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.IO.IOException)
        {
            return null;
        }
    }

    // ===================== 性能面板 =====================

    private void TickStats()
    {
        var now = DateTime.UtcNow;
        var dt = (now - _lastStats).TotalSeconds;
        if (dt <= 0.01) return;

        var frames = Interlocked.Exchange(ref _framesSinceTick, 0);
        var bytes = Interlocked.Exchange(ref _bytesSinceTick, 0);
        _fps = frames / dt;
        var kbps = bytes / 1024.0 / dt;
        _lastStats = now;

        // 显隐自愈：不再只在点菜单的那一刻设置一次。画面层/面板切换、动画时序都可能
        // 让面板停在 Collapsed——这里每次刷新都按「用户想看 + 当前在画面上」重新对齐。
        ApplyStatsVisibility();

        SendLatencyPing();
        CheckPictureRecovery();

        if (!_statsVisible) return;

        FpsText.Text = $"{_fps:0} fps";
        BandwidthText.Text = $"{kbps:0} KB/s";
        UpdateLatencyText();
    }

    /// <summary>
    /// 连接仍在但画面停滞时的兜底自愈。不依赖“刚好收到下一个包”，
    /// 因此最后一个分片丢失、编码器不再出帧时也能恢复。
    /// </summary>
    private void CheckPictureRecovery()
    {
        if (_closed || _session is not { State: RemoteDesk.Core.Session.SessionState.Active }) return;
        var now = Environment.TickCount64;
        var lastVideo = Interlocked.Read(ref _lastVideoDecodeOkAt);
        var lastAny = Math.Max(lastVideo, _lastMediaAppliedAt);
        if (lastAny == 0)
        {
            // 首帧尚未到达：前 2.5 秒属于正常编码/握手时间，不重复发请求。
            if (now - _sessionConnectedAt < 2500) return;
        }
        else if (now - lastAny < 2500)
        {
            return;
        }
        else if (now - Interlocked.Read(ref _lastVideoPacketAt) < 2500 ||
                 now - Interlocked.Read(ref _lastMediaPacketAt) < 2500)
        {
            // 静止画面没有新帧是正常的；发送端仍在发心跳/重复包时不能误判为丢失。
            return;
        }

        if (now - Interlocked.Read(ref _lastPictureNudgeAt) < 1500) return;
        Interlocked.Exchange(ref _lastPictureNudgeAt, now);
        if (_videoActive) RequestVideoRecovery("画面停滞", forceKeyframe: true);
        else OnMediaGap();
    }

    /// <summary>性能面板该不该显示，只由两个事实决定：用户开过开关、当前停在画面上。</summary>
    private void ApplyStatsVisibility()
    {
        var want = _statsVisible && !IsPanelActive;
        if (StatsPanel.Visibility == (want ? Visibility.Visible : Visibility.Collapsed)) return;

        // 清掉可能残留的透明度动画：HoldEnd 的旧动画会把 Opacity 钉在 0，面板「可见」但看不见。
        StatsPanel.BeginAnimation(OpacityProperty, null);
        StatsPanel.Opacity = 1;
        StatsPanel.Visibility = want ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 每秒一个 ping。复用光标的发送入口：P2P 通着就走 UDP，否则走中继——
    /// 量的就是画面实际走的那条路，而不是另一条链路。
    /// </summary>
    private void SendLatencyPing()
    {
        var session = _session;
        if (session is null) return;

        var now = System.Diagnostics.Stopwatch.GetTimestamp();

        // 3 秒没有回包：判定超时。不能一直显示旧值，那会让人误以为链路正常。
        if (!double.IsNaN(_rttEma) && _lastPongTimestamp != 0 &&
            (double)(now - _lastPongTimestamp) / StopwatchFrequency > 3)
        {
            _rttEma = double.NaN;
        }

        // 挂起超过 3 秒的 ping 直接丢弃，字典不会无限增长
        if (_pingSentAt.Count > 8) _pingSentAt.Clear();

        var token = ++_pingSeq;
        _pingSentAt[token] = now;
        _ = Task.Run(async () =>
        {
            try { await session.SendCursorAsync(ControlCodec.LatencyProbe(false, token)).ConfigureAwait(false); }
            catch
            {
                // 发不出去就等下一次。这里在线程池上，不去动只在 UI 线程读写的 _pingSentAt。
            }
        });
    }

    private void UpdateLatencyText()
    {
        if (double.IsNaN(_rttEma))
        {
            LatencyText.Text = "— ms";
            LatencyText.Foreground = (System.Windows.Media.Brush)FindResource("HudTextTertiary");
            return;
        }

        LatencyText.Text = $"{_rttEma:0} ms";
        // <50ms 基本无感；50~120 能察觉但不影响操作；>120 明显「慢半拍」
        var key = _rttEma < 50 ? "Success" : _rttEma < 120 ? "Warning" : "Danger";
        LatencyText.Foreground = (System.Windows.Media.Brush)FindResource(key);
    }

    // ===================== 输入 =====================

    /// <summary>
    /// 窗口坐标 → 0..65535 归一化坐标。
    /// 用显示区域算而不是窗口：画面是 Uniform 缩放，黑边不能算进去，
    /// 否则鼠标会整体偏移，越靠边偏得越多。
    /// </summary>
    private bool TryMapToRemote(Point p, out ushort nx, out ushort ny)
    {
        nx = ny = 0;
        return TryMapSegment(p, out nx, out ny, out _);
    }

    /// <summary>
    /// 映射 + 报告本次事件是否**越过了画面边界**。
    ///
    /// 为什么要这个 out 参数：遥控最典型的操作就是"把文件从窗口里拖到外面去"
    /// （拖到资源管理器、拖到聊天窗口）。鼠标一旦离开画面矩形，后续移动就不该再
    /// 送给被控端——否则被控端的鼠标会被强行钉在边缘。而按下/抬起必须在任何位置都发，
    /// 否则会出现"左键一直按着"的粘滞状态（见 OnMouseUp 的说明）。
    /// </summary>
    private bool TryMapSegment(Point p, out ushort nx, out ushort ny, out bool inside)
    {
        nx = ny = 0;
        inside = false;
        if (_remoteWidth == 0 || _remoteHeight == 0) return false;

        var area = MouseArea.ActualWidth;
        var areaH = MouseArea.ActualHeight;
        if (area <= 0 || areaH <= 0) return false;

        var scale = Math.Min(area / _remoteWidth, areaH / _remoteHeight);
        var dispW = _remoteWidth * scale;
        var dispH = _remoteHeight * scale;
        var offX = (area - dispW) / 2;
        var offY = (areaH - dispH) / 2;

        var x = (p.X - offX) / dispW;
        var y = (p.Y - offY) / dispH;
        if (x < 0 || x > 1 || y < 0 || y > 1) return false;

        inside = true;
        nx = (ushort)Math.Clamp((int)Math.Round(x * 65535), 0, 65535);
        ny = (ushort)Math.Clamp((int)Math.Round(y * 65535), 0, 65535);
        return true;
    }

    /// <summary>把窗口坐标钳到画面内再发送（用于抬起/滚轮发生在画面外的情况）。</summary>
    private bool TryMapClamped(Point p, out ushort nx, out ushort ny)
    {
        nx = ny = 0;
        if (_remoteWidth == 0 || _remoteHeight == 0) return false;

        var area = MouseArea.ActualWidth;
        var areaH = MouseArea.ActualHeight;
        if (area <= 0 || areaH <= 0) return false;

        var scale = Math.Min(area / _remoteWidth, areaH / _remoteHeight);
        var dispW = _remoteWidth * scale;
        var dispH = _remoteHeight * scale;
        var offX = (area - dispW) / 2;
        var offY = (areaH - dispH) / 2;

        var x = Math.Clamp((p.X - offX) / dispW, 0, 1);
        var y = Math.Clamp((p.Y - offY) / dispH, 0, 1);
        nx = (ushort)Math.Clamp((int)Math.Round(x * 65535), 0, 65535);
        ny = (ushort)Math.Clamp((int)Math.Round(y * 65535), 0, 65535);
        return true;
    }

    // ===================== 鼠标 =====================
    //
    // 这里有一个容易踩的 WPF 陷阱：带「鼠标捕获」的控件，在捕获生效期间，
    // 即使指针已经跑到窗口外，MouseMove 依然会持续送到这个控件上，
    // 且 GetPosition() 会返回**超出控件边界**的坐标（可能是负数或大于宽高）。
    // 早期的写法在这种时候直接 return（因为映射越界），于是：
    //   · 拖拽中移出窗口 → 移动事件全被丢弃
    //   · 移回来时，前面的"按下"状态在本地已经乱了，下一次按下看起来"没生效"
    // 现在的规则是：
    //   · 画面内 → 正常发送
    //   · 画面外 → 位置钳到边缘发送（拖拽语义仍然连续），并在本地记一个越界标记
    //   · 按下/抬起 → 任何位置都发，抬起用钳位坐标，绝不让按键粘住

    /// <summary>左键等按钮是否处于"已按下但还没抬起"的状态（本地记账，用于纠偏）。</summary>
    private readonly HashSet<MouseButton> _heldButtons = new();

    /// <summary>指针当前是否已移出画面矩形（越界后画面外的移动只做钳位，不再刷新 HUD 药丸）。</summary>
    private bool _pointerOutside;

    /// <summary>诊断：最近一次"指针在画面外、且正处于按下状态"的时刻，用于日志去抖。</summary>
    private long _lastOutsideDragLogAt;

    // ---- 诊断计数器（输入诊断打开时随读数一起显示）----
    private long _diagMoveEvents;        // 收到的移动事件总数
    private long _diagMoveOutside;       // 其中坐标落在画面外的
    private long _diagMoveOutsideHeld;    // 画面外、且正按着键的（拖拽越界）
    private long _diagDown;              // 发出的按下
    private long _diagUp;                // 发出的抬起
    private long _diagEnter;             // 指针从画面外回到画面内的次数

    /// <summary>
    /// 鼠标移动事件。
    ///
    /// 早期版本这里有一句 `if (e.LeftButton != MouseButtonState.Pressed) return;`，
    /// 本意是"只在拖动时发移动"以避免刷包，实际后果是：**不按键移动鼠标时什么都不发**，
    /// 被控端光标纹丝不动，只有点一下左键（MouseDown 自带坐标）才"瞬移"过去。
    ///
    /// 移动本来就该无条件发——省流量的正确做法是节流（见下），而不是不发。
    /// </summary>
    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_viewOnly || _session is null || IsPanelActive) return;

        var pos = e.GetPosition(MouseArea);

        // 诊断：按事件发生的**原始**坐标分类，而不是被钳位后的结果。
        // 拖拽类故障必须先分清「事件真的到了、只是坐标在画面外」和
        // 「事件根本没到」——这两种的修法完全不同，靠肉眼在远端看光标是分不出来的。
        _diagMoveEvents++;

        if (!TryMapSegment(pos, out var x, out var y, out var inside))
        {
            // 越界（含黑边与窗口外）。
            _pointerOutside = true;
            _diagMoveOutside++;
            if (_heldButtons.Count > 0) _diagMoveOutsideHeld++;

            // 没按键时把坐标钳到边缘继续发：远端光标应当跟着贴到画面边上，
            // 而不是停在原地——"鼠标移出去又移回来"时，光标必须和新位置对得上，
            // 否则用户看到的是"光标卡住了，一动就跳"。
            if (!TryMapClamped(pos, out x, out y)) return;

            if (_heldButtons.Count > 0)
            {
                var nowLog = Environment.TickCount64;
                if (nowLog - _lastOutsideDragLogAt > 3000)
                {
                    _lastOutsideDragLogAt = nowLog;
                    AppLog.Debug($"拖拽越过画面边界，坐标钳位到 {x},{y}（按钮 {string.Join(",", _heldButtons)}）");
                }
            }
        }
        else if (_pointerOutside)
        {
            _pointerOutside = false;
            _diagEnter++;
            AppLog.Debug("指针回到画面内");
        }

        // 本地预测：先把光标画在指针下，不等被控端回声（见 OnRemoteCursor）
        PredictCursor(pos);

        SendMoveThrottled(x, y);
    }

    // ---- 本地光标预测 ----
    //
    // 被控端的光标是控制端输入的回声：发移动帧 → 对端 SendInput → 光标帧回传 → 绘制。
    // P2P 直连一圈也要 30~60ms（控制端节流 + 对端采样 + 网络 + 渲染），
    // 用户看到的就是「箭头慢半拍、不跟手」。既然回声终归会追上指针，
    // 指针一动就先把精灵画在指针下，画面上光标零延迟；被控端回报只负责
    // ①换光标形状（箭头→工字梁）②停手后按真实位置校正。

    /// <summary>预测有效期：指针静止超过这个时长，就把位置交还给被控端回报。</summary>
    // v1.2.47：停手校正从 120ms 放宽到 250ms。120ms 太短——用户瞄准/微调时会在两次移动之间
    // 触发“查询真实位置”，回包到达时被控端指针还在追赶上一帧输入，精灵就往后跳一下。
    // 250ms 足以让 LAN 输入队列排空；中继（几十毫秒往返）也基本够用。
    private const double PredictHoldMs = 250;

    private DispatcherTimer? _predictSettle;
    private ControlCodec.CursorFrame? _hostCursorPending;

    /// <summary>
    /// 停手后是否正在等「精确位置」回包（v1.2.46）。
    /// 这段时间内画面上的光标保持最后一次预测位置不动，收到回包再一次性校正——
    /// 不再拿手里可能已经过期的回报去校正，所以不会出现「停手后跳一下」。
    /// </summary>
    private bool _awaitingCursorSync;
    private DispatcherTimer? _cursorSyncTimeout;

    /// <summary>发出 CursorQuery 时已应用的最大光标 seq；更旧的帧不能结束预测。</summary>
    private uint _cursorSyncAfterSeq;

    private void PredictCursor(Point pos)
    {
        // 指针在黑边里时钳到画面边缘：被控端收到的也是钳位坐标，两边光标才停在同一处
        if (_remoteWidth > 0 && _remoteHeight > 0)
        {
            var area = MouseArea.ActualWidth;
            var areaH = MouseArea.ActualHeight;
            var scale = Math.Min(area / _remoteWidth, areaH / _remoteHeight);
            var dispW = _remoteWidth * scale;
            var dispH = _remoteHeight * scale;
            var offX = (area - dispW) / 2;
            var offY = (areaH - dispH) / 2;
            pos = new Point(Math.Clamp(pos.X, offX, offX + dispW), Math.Clamp(pos.Y, offY, offY + dispH));
        }

        // 指针坐标换到光标层坐标系（层与画面区同尺寸，但 HUD 布局改动后不一定，换算一次更稳）
        var lp = MouseArea.TranslatePoint(pos, RemoteCursor);
        RemoteCursor.PredictAt(lp);

        // 定时"交还"：停手 120ms 后向被控端要一帧精确位置再校正。不能一直预测，
        // 否则被控端自己动鼠标（对方有人操作）时画面上的箭头永远不动。
        if (_predictSettle is null)
        {
            _predictSettle = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(PredictHoldMs),
            };
            _predictSettle.Tick += (_, _) => SettlePrediction();
        }
        _predictSettle.Stop();
        _predictSettle.Start();
    }

    /// <summary>
    /// 停手 250ms：向被控端请求「现在这一刻」的光标位置，收到之前保持预测位置。
    ///
    /// v1.2.45 及以前是直接用手里最后一帧回报校正。那一帧很可能是停手前的旧位置
    /// （UDP 丢包、被控端采样节拍、虚拟显示驱动 GetCursorInfo 滞后），
    /// 于是校正就是往旧位置瞬移一下 —— 用户反馈的「鼠标乱跳」主要就是它。
    /// 现在多花一个往返（LAN/中继通常几毫秒到几十毫秒）换一次精确校正。
    /// </summary>
    private void SettlePrediction()
    {
        _predictSettle?.Stop();
        if (!RemoteCursor.IsPredicting) return;

        // 已经等过一次还没回包（例如对端不认 0x1C 的老版本）：按最后一次回报收尾
        if (_awaitingCursorSync) { FinishCursorSync(fallback: true); return; }

        _awaitingCursorSync = true;
        try
        {
            if (_session is not null)
                _ = _session.SendCursorAsync(ControlCodec.CursorQuery());
                // 查询帧发出后，只有 seq 更大的光标帧才是对它（或之后）的回应；
                // 查询前就已在路上的图标/位置帧必须先被忽略，否则会提前按旧坐标校正。
                _cursorSyncAfterSeq = _session?.LastCursorSeq ?? 0;
        }
        catch (Exception ex)
        {
            AppLog.Debug("光标同步请求发送失败：" + ex.Message);
        }

        // 兜底：对端没有回包（老版本 / 链路丢包）时不能永远停在预测位置，
        // 300ms 后按手里最新的回报校正。正常情况这个定时器会被回包取消。
        if (_cursorSyncTimeout is null)
        {
            _cursorSyncTimeout = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(300),
            };
            _cursorSyncTimeout.Tick += (_, _) => FinishCursorSync(fallback: true);
        }
        _cursorSyncTimeout.Stop();
        _cursorSyncTimeout.Start();
    }

    /// <summary>结束一轮同步：优先用最新回报校正，没有就保持预测位置。</summary>
    private void FinishCursorSync(bool fallback)
    {
        _cursorSyncTimeout?.Stop();
        if (!_awaitingCursorSync) return;
        _awaitingCursorSync = false;

        // 超时（或者对端不认 0x1C）：不要拿旧回报校正，也不要把精灵挪回“上一次回报”的旧坐标
        // （那正是“停手后跳一下”）。就停在预测位置——下一帧真实光标回报（被控端每 700ms
        // 至少有一次图标兜底，且带当前位置）会以更大的 seq 到达并自然校正。
        _hostCursorPending = null;
        if (fallback) AppLog.Debug($"光标同步超时（{PredictHoldMs}ms），保持预测位置等待下一帧回报");
    }

    /// <summary>被控端回报的光标帧。预测中只取外观；停手后等到的第一帧即精确位置。</summary>
    private void OnRemoteCursor(ControlCodec.CursorFrame cur)
    {
        if (_closed) return;

        if (RemoteCursor.IsPredicting)
        {
            RemoteCursor.UpdateAppearance(cur.Width, cur.Height, cur.Visible, cur.IconPng, cur.HotX, cur.HotY);

            // 停手后请求的精确位置到了：立即校正（这是一帧比查询更新后的数据）。
            // 查询发出前就在路上的旧帧（seq ≤ 查询帧）不能结束预测，否则会按旧坐标跳一下。
            if (_awaitingCursorSync)
            {
                if (_session is null || _session.LastCursorSeq <= _cursorSyncAfterSeq) return;

                _awaitingCursorSync = false;
                _cursorSyncTimeout?.Stop();
                _hostCursorPending = null;
                RemoteCursor.Update(cur.X, cur.Y, cur.Width, cur.Height, cur.Visible, cur.IconPng, cur.HotX, cur.HotY);
                return;
            }

            _hostCursorPending = cur;
            return;
        }

        _hostCursorPending = null;
        RemoteCursor.Update(cur.X, cur.Y, cur.Width, cur.Height, cur.Visible, cur.IconPng, cur.HotX, cur.HotY);
    }

    private void SendMoveThrottled(ushort x, ushort y)
    {
        var now = NowMs();
        if (now - _lastMoveSentAt >= MoveThrottleMs)
        {
            _lastMoveSentAt = now;
            _movePending = false;
            Send(new InputEvent { Kind = InputEventKind.MouseMove, X = x, Y = y });
            return;
        }

        // 落在节流窗内：只记最新位置，由定时器在窗口末尾补发一次。
        // 合并是安全的——鼠标移动是"状态"而不是"事件"，中间点没有语义。
        _pendingMoveX = x;
        _pendingMoveY = y;
        _pendingAt = now;
        _movePending = true;
        ScheduleMoveFlush();
    }

    /// <summary>
    /// 鼠标移动的发送节流窗（毫秒）。
    ///
    /// 为什么要节流：WPF 的 MouseMove 跟着系统鼠标回报率走，1000Hz 鼠标就是每秒一千个事件，
    /// 每个都发一包纯属浪费。6ms ≈ 166Hz，高于任何人眼的分辨能力，
    /// 也高于被控端 250Hz 的光标采样上限，再快对端也看不出来。
    ///
    /// 计时用 Stopwatch 而不是 TickCount64：后者粒度约 15.6ms，
    /// 早期版本写 12ms 实际是"每 15.6ms 一发"，上限只有 64Hz。
    ///
    /// 为什么必须「尾随补发」：只在窗口内发送的话，用户快速移动后停手，
    /// 最后一个位置可能正好落在被丢掉的那些事件里——远端光标就停在半路，
    /// 要等下一次缩放/点击才纠正。这正是「光标不跟手」最难缠的一种表现。
    /// </summary>
    private const double MoveThrottleMs = 6;

    private static double NowMs() =>
        System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / StopwatchFrequency;

    private double _lastMoveSentAt;
    private double _pendingAt;
    private ushort _pendingMoveX;
    private ushort _pendingMoveY;
    private bool _movePending;
    private DispatcherTimer? _moveFlush;

    private void ScheduleMoveFlush()
    {
        if (_moveFlush is not null) return;

        _moveFlush = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(6),
        };
        _moveFlush.Tick += (_, _) =>
        {
            _moveFlush?.Stop();
            _moveFlush = null;

            if (!_movePending) return;
            _movePending = false;

            if (_viewOnly || _session is null || IsPanelActive) return;
            // 记下待发位置之后已经发过更新的移动 → 这个待发位置是旧的，扔掉。
            // 否则 1000Hz 鼠标下定时器会把指针"拉回"几毫秒前的位置闪一下。
            if (_lastMoveSentAt > _pendingAt) return;
            _lastMoveSentAt = NowMs();
            Send(new InputEvent { Kind = InputEventKind.MouseMove, X = _pendingMoveX, Y = _pendingMoveY });
        };
        _moveFlush.Start();
    }

    /// <summary>关窗时停掉待发的移动补发，避免定时器在窗口销毁后还回调。</summary>
    private void StopMoveFlush()
    {
        _moveFlush?.Stop();
        _moveFlush = null;
        _movePending = false;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewOnly || _session is null) return;

        // 捕获是"拖拽移出窗口依然能收到事件"的前提
        MouseArea.CaptureMouse();
        MouseArea.Focus();

        // 记账：本地记住哪些键被按着，用于抬起/失焦时纠偏
        _heldButtons.Add(e.ChangedButton);

        // 按下必须在任何位置都发，越界就钳到边缘——否则远端会缺一次 Down
        if (!TryMapSegment(e.GetPosition(MouseArea), out var x, out var y, out _)
            && !TryMapClamped(e.GetPosition(MouseArea), out x, out y))
            return;

        Send(new InputEvent
        {
            Kind = InputEventKind.MouseButtonDown, X = x, Y = y, Button = MapButton(e.ChangedButton),
        });
        _diagDown++;
        ReportMouseStateNow();
        e.Handled = true;
    }

    /// <summary>
    /// 抬起。<b>这条路径绝不能因为"坐标不在画面内"就提前 return。</b>
    ///
    /// 这正是"鼠标移出被控框再移回来就无法拖拽"的根因：
    /// 用户在窗口外松开左键，事件因为映射越界被丢弃，远端就一直停在"左键按下"的状态，
    /// 拖拽永不结束；回到窗口里再按下，远端收到的是"已经按着的左键又按下"，
    /// 资源管理器这类程序会直接忽略，表现就是"拖不动、点什么都没反应"。
    /// </summary>
    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_viewOnly || _session is null) return;

        _heldButtons.Remove(e.ChangedButton);
        if (_heldButtons.Count == 0)
        {
            MouseArea.ReleaseMouseCapture();
            _pointerOutside = false;
        }

        if (!TryMapSegment(e.GetPosition(MouseArea), out var x, out var y, out _)
            && !TryMapClamped(e.GetPosition(MouseArea), out x, out y))
            return;

        Send(new InputEvent
        {
            Kind = InputEventKind.MouseButtonUp, X = x, Y = y, Button = MapButton(e.ChangedButton),
        });

        // 抬起走的是"能丢就丢"的异步发送（Send 不 await）。UDP 抖一下就会让这一次 Up
        // 丢掉，结果是远端永久按住左键——拖拽就此卡死，只能断开重连。
        // 这里额外走一条**可靠**的中继控制通道重发同一事件：内容幂等（Up 重复无副作用），
        // 被控端按 seq 去重，丢包也不会变成"多抬一次"。
        SendReliable(new InputEvent
        {
            Kind = InputEventKind.MouseButtonUp, X = x, Y = y, Button = MapButton(e.ChangedButton),
        });
        _diagUp++;

        ReportMouseStateNow();
        e.Handled = true;
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewOnly || _session is null) return;
        if (!TryMapToRemote(e.GetPosition(MouseArea), out var x, out var y)) return;
        Send(new InputEvent
        {
            Kind = InputEventKind.MouseWheel, X = x, Y = y,
            WheelDelta = (short)Math.Clamp(e.Delta, short.MinValue, short.MaxValue),
        });
    }

    /// <summary>
    /// 本地按键位掩码（与控制端协议一致：1 左 / 2 右 / 4 中 / 8 X1 / 16 X2）。
    /// </summary>
    private byte CurrentButtonMask()
    {
        byte mask = 0;
        foreach (var b in _heldButtons) mask |= ControlCodec.ButtonBit(MapButton(b));
        return mask;
    }

    /// <summary>
    /// 每 500ms 向被控端报一次"我本地真实按着哪些键"——**不论有没有变化**。
    ///
    /// 为什么值得这条周期性小消息（2 字节，走中继控制通道）：
    /// 拖拽卡死是这类软件最影响信任感的故障——一旦远端以为左键还按着，
    /// 用户点什么都没反应，只能断开重连。
    ///
    /// 为什么必须「不变也发」：早期写法是掩码变了才发。但 P2P 下按下走 UDP、抬起还会从中继
    /// 补发一份，两条链路时序不同步——按下一旦晚于抬起到达，被控端就停在「左键按着」，
    /// 而本地的掩码一直是 0、从未变化，于是永远不会再次上报，被控端永远等不到纠偏。
    /// 定时心跳不依赖「变化」，任何时序错位都会在 0.5 秒内自愈。
    /// </summary>
    private void StartMouseStateReport()
    {
        _mouseStateTimer?.Stop();
        _mouseStateTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _mouseStateTimer.Tick += (_, _) => ReportMouseState();
        _mouseStateTimer.Start();
    }

    private void ReportMouseState()
    {
        if (_session is null || _viewOnly) return;

        var mask = CurrentButtonMask();
        _lastReportedMask = mask;

        _ = _session.SendControlAsync(ControlCodec.MouseState(mask)).ContinueWith(
            t => AppLog.Debug("鼠标状态上报失败：" + t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// 回到窗口 / 鼠标回到画面时的对账：账本里记着「按着」、但系统说这个键其实已经松开了，
    /// 说明抬起事件在窗口外丢了——立即补发抬起。顺带强制向被控端报一次当前掩码。
    /// </summary>
    private void ResyncInputState()
    {
        if (_viewOnly || _session is null || _closed) return;

        var stale = _heldButtons.Where(IsPhysicallyReleased).ToArray();
        if (stale.Length > 0)
        {
            foreach (var b in stale)
            {
                _heldButtons.Remove(b);
                // 不带坐标：被控端只在「原地」抬起，不会把远端光标拽走
                Send(new InputEvent { Kind = InputEventKind.MouseButtonUp, X = 0, Y = 0, Button = MapButton(b) });
                SendReliable(new InputEvent { Kind = InputEventKind.MouseButtonUp, X = 0, Y = 0, Button = MapButton(b) });
            }
            AppLog.Info($"回到画面：补发窗口外丢失的抬起 {string.Join(", ", stale)}");
        }

        if (_heldButtons.Count == 0 && MouseArea.IsMouseCaptured) MouseArea.ReleaseMouseCapture();
        _pointerOutside = false;
        _movePending = false;

        // 强制上报：绕过「掩码没变就不发」的记忆，让被控端按我的真实状态纠偏
        _lastReportedMask = unchecked((byte)~CurrentButtonMask());
        ReportMouseState();
    }

    private static bool IsPhysicallyReleased(MouseButton b) => b switch
    {
        MouseButton.Left => Mouse.LeftButton == MouseButtonState.Released,
        MouseButton.Right => Mouse.RightButton == MouseButtonState.Released,
        MouseButton.Middle => Mouse.MiddleButton == MouseButtonState.Released,
        MouseButton.XButton1 => Mouse.XButton1 == MouseButtonState.Released,
        _ => Mouse.XButton2 == MouseButtonState.Released,
    };

    private bool _hostBlockShown;

    /// <summary>
    /// 被控端说「现在为什么操控不了」。直接把原因显示在画面上，
    /// 而不是让用户对着一个有画面却没反应的窗口反复断开重连。
    /// </summary>
    private void OnHostNotice(byte reason, string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;

            if (reason == ControlCodec.HostNoticeReason.Ok)
            {
                if (_hostBlockShown)
                {
                    _hostBlockShown = false;
                    ShowPill("已恢复操控");
                }
                return;
            }

            _hostBlockShown = true;
            ShowPill(text, isError: true, sticky: true);
            AppLog.Warn("被控端输入被拦截：" + text);
        });
    }

    /// <summary>按键状态一变就立刻报一次（拖动结束的那一刻最关键，不能等 500ms 定时器）。</summary>
    private void ReportMouseStateNow()
    {
        _lastReportedMask = unchecked((byte)~CurrentButtonMask());
        ReportMouseState();
    }

    /// <summary>
    /// 兜底纠偏：任何"按下却没收到抬起"的情况（窗口失焦、Alt+Tab、被剪贴板弹窗抢走焦点、
    /// 甚至捕获被系统打断）都可能导致远端按键粘住。这里把所有记账中的按钮强制抬起。
    ///
    /// 不只在关闭会话时做，而是在窗口失活时就做——因为"移出窗口点别的程序"是日常操作，
    /// 一旦粘住，用户必须断开重连才能恢复。
    /// </summary>
    private void ReleaseHeldMouseButtons(string why)
    {
        if (_heldButtons.Count == 0) return;
        if (_session is null || _viewOnly) { _heldButtons.Clear(); return; }

        var buttons = _heldButtons.ToArray();
        _heldButtons.Clear();
        _pointerOutside = false;
        MouseArea.ReleaseMouseCapture();

        foreach (var b in buttons)
        {
            Send(new InputEvent { Kind = InputEventKind.MouseButtonUp, X = 0, Y = 0, Button = MapButton(b) });
        }

        ReportMouseStateNow();
        AppLog.Info($"已释放残留的鼠标按键（{why}）：{string.Join(", ", buttons)}");
    }

    private static MouseButtonKind MapButton(MouseButton b) => b switch
    {
        MouseButton.Left => MouseButtonKind.Left,
        MouseButton.Right => MouseButtonKind.Right,
        MouseButton.Middle => MouseButtonKind.Middle,
        MouseButton.XButton1 => MouseButtonKind.X1,
        _ => MouseButtonKind.X2,
    };

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 工作区快捷键：Ctrl+T 终端 / Ctrl+F 文件 / F11 全屏 / Esc 退出全屏
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.T) { ShowPanel(PanelKind.Terminal); e.Handled = true; return; }
            if (e.Key == Key.F) { ShowPanel(PanelKind.Files); e.Handled = true; return; }
        }

        if (e.Key == Key.F11) { ToggleFullScreen(); e.Handled = true; return; }
        if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) { ExitFullScreen(); e.Handled = true; return; }

        // Ctrl+Alt+End 是被控端的「Ctrl+Alt+Del」，本地不能吃掉
        if (e.Key == Key.End && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            e.Handled = false;
            return;
        }

        // 面板模式下键盘归面板自己处理，不往远端送
        if (IsPanelActive) return;
        if (_viewOnly || _session is null) return;
        if (e.IsRepeat) return;

        Send(new InputEvent
        {
            Kind = InputEventKind.KeyDown,
            VirtualKey = (ushort)KeyInterop.VirtualKeyFromKey(e.Key),
            Modifiers = (byte)Keyboard.Modifiers,
        });
        e.Handled = true;
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (IsPanelActive) return;
        if (_viewOnly || _session is null) return;

        Send(new InputEvent
        {
            Kind = InputEventKind.KeyUp,
            VirtualKey = (ushort)KeyInterop.VirtualKeyFromKey(e.Key),
            Modifiers = (byte)Keyboard.Modifiers,
        });
        e.Handled = true;
    }

    /// <summary>
    /// 窗口失焦时把按下的键全部抬起，避免对方「卡键」——
    /// 卡住的 Ctrl 会让人在远端完全没法正常操作，必须主动清。
    /// </summary>
    private void ReleaseHeldInput()
    {
        if (_session is null || _viewOnly) return;

        foreach (Key k in Enum.GetValues<Key>())
        {
            // Key.None（值 0）不是有效按键：Keyboard.IsKeyDown(Key.None) 会抛
            // InvalidEnumArgumentException。窗口每次激活/失焦都会走到这里，
            // 弹窗本身又让窗口失焦，于是同一个异常反复弹——必须先排除。
            // 个别平台还可能有其他未定义值，统一用 try 兜住，绝不让「抬键」
            // 这种清理动作把 UI 线程打挂。
            bool down;
            try { down = Keyboard.IsKeyDown(k); }
            catch (ArgumentException) { continue; }
            if (!down) continue;
            Send(new InputEvent
            {
                Kind = InputEventKind.KeyUp,
                VirtualKey = (ushort)KeyInterop.VirtualKeyFromKey(k),
            });
        }
    }

    /// <summary>
    /// 走中继（WebSocket）重发一条输入事件。
    ///
    /// 用途只有"必须送达"的那几类：鼠标抬起、按键抬起。移动/滚轮丢了无所谓，
    /// 但"抬起"丢了的后果是按键永久粘住——那比丢一帧画面严重得多。
    /// 幂等性由接收端的 seq 去重保证，重复到达不会触发两次抬起。
    /// </summary>
    private void SendReliable(InputEvent ev)
    {
        var session = _session;
        if (session is null) return;

        _ = session.SendInputViaRelayAsync(ev).ContinueWith(
            t => AppLog.Debug("可靠输入发送失败：" + t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private void Send(InputEvent ev)
    {
        // 输入是「能丢就丢」的：队列积压比丢一帧更糟（表现为鼠标越来越滞后）
        _ = _session?.SendInputAsync(ev).ContinueWith(
            t => AppLog.Debug("输入发送失败：" + t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    // ===================== 状态药丸 =====================

    /// <summary>
    /// 居中提示。成功类 2.4s 自动淡出；错误默认常显（sticky），
    /// 因为「连不上」这类信息用户必须看到，自动消失等于没说。
    /// </summary>
    private void ShowPill(string text, bool isError = false, bool sticky = false, TimeSpan? life = null)
    {
        if (!isError && !sticky && life is null) life = TimeSpan.FromSeconds(2.4);

        // 失败用 shake 就地抖一下，而不是弹窗：用户视线不用离开出错的位置
        StatusPill.Show(text, life);
        if (isError) Motion.Shake(StatusPill);

        _pillTimer?.Stop();
        if (sticky)
        {
            _pillTimer ??= new DispatcherTimer(DispatcherPriority.Background);
            _pillTimer.Interval = TimeSpan.FromSeconds(6);
            _pillTimer.Tick += (_, _) => { _pillTimer.Stop(); StatusPill.Dismiss(); };
            _pillTimer.Start();
        }
    }

    // ===================== HUD =====================

    private void InitQualityLabel()
    {
        QualityText.Text = QualityName(Settings.Current.Quality);
    }

    private static string QualityName(int quality) => quality switch
    {
        0 => "流畅",
        2 => "高清",
        3 => "超清",
        _ => "均衡",
    };

    private void OnQualityClick(object sender, RoutedEventArgs e)
    {
        // 四档循环：流畅 → 均衡 → 高清 → 超清(4K)。画质是「调到满意为止」的参数，循环比开菜单快
        var q = Settings.Current.Quality;
        Settings.Current.Quality = q is >= 0 and < QualityProfile.MaxQuality ? q + 1 : 0;
        Settings.Current.Save();
        InitQualityLabel();

        // 画质对控制端不是「本地设置」：真正编码的是被控端，所以要把档位发过去。
        // 本地只更新标签，不假装自己生效了。
        _ = SendQualityAsync(Settings.Current.Quality);
        ShowPill("画质：" + QualityText.Text);
    }

    /// <summary>
    /// 通知被控端切换画质档。走文件通道之外的独立 stream（0x03），
    /// 避免和终端/文件抢同一个 streamId 的语义。
    /// </summary>
    private async Task SendQualityAsync(int quality)
    {
        if (_session is null) return;
        try
        {
            await _session.SendTerminalAsync(ControlStreamId,
                new byte[] { TerminalCodec.SetQuality, (byte)quality }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("画质切换指令发送失败", ex);
        }
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (WindowStyle == WindowStyle.None) ExitFullScreen();
        else EnterFullScreen();
    }

    private void EnterFullScreen()
    {
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        FullScreenIcon.PathData = Icons.FullScreenExit;
        ShowPill("已进入全屏，按 Esc 退出");
    }

    private void ExitFullScreen()
    {
        WindowStyle = WindowStyle.SingleBorderWindow;
        WindowState = WindowState.Normal;
        FullScreenIcon.PathData = Icons.FullScreen;
    }

    // ===================== 控制中心菜单 =====================

    private void OnCenterClick(object sender, RoutedEventArgs e)
    {
        if (_menuOpen) CloseMenus();
        else OpenCenterMenu();
    }

    private void OpenCenterMenu()
    {
        _menuOpen = true;
        Hud.ForceShow = true;
        MenuScrim.Visibility = Visibility.Visible;

        CenterMenu.Visibility = Visibility.Visible;
        AnchorMenus();
        Motion.ExpandMenu(CenterMenu);
    }

    private void CloseMenus()
    {
        if (!_menuOpen) return;
        _menuOpen = false;
        MenuScrim.Visibility = Visibility.Collapsed;

        Motion.CollapseMenu(SendKeysMenu, () => SendKeysMenu.Visibility = Visibility.Collapsed);
        Motion.CollapseMenu(CenterMenu, () =>
        {
            CenterMenu.Visibility = Visibility.Collapsed;
            Hud.ForceShow = false;
        });
    }

    private void OnScrimMouseDown(object sender, MouseButtonEventArgs e)
    {
        CloseMenus();
        e.Handled = true;
    }

    private void AnchorMenus()
    {
        CenterMenu.Anchor(CenterButton);
        SendKeysMenu.AnchorRightOf(SendKeysItem);
    }

    /// <summary>
    /// 悬停 220ms 后展开子菜单。为什么要延迟：
    /// 鼠标从菜单上方划过去是很常见的行为，立刻展开会让一串子菜单「闪一遍」。
    /// </summary>
    private void OnSendKeysEnter(object sender, MouseEventArgs e)
    {
        if (!_menuOpen) return;

        _submenuDelay?.Stop();
        _submenuDelay = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(220) };
        _submenuDelay.Tick += (_, _) =>
        {
            _submenuDelay!.Stop();
            AnchorMenus();
            SendKeysMenu.Visibility = Visibility.Visible;
            Motion.ExpandMenu(SendKeysMenu);
        };
        _submenuDelay.Start();
    }

    private void OnMenuTerminalClick(object sender, MouseButtonEventArgs e)
    {
        CloseMenus();
        ShowPanel(PanelKind.Terminal);
    }

    private void OnMenuFilesClick(object sender, MouseButtonEventArgs e)
    {
        CloseMenus();
        ShowPanel(PanelKind.Files);
    }

    /// <summary>打开端口映射面板（控制端）。规则运行期间关掉窗口不影响转发。</summary>
    private void OnMenuPortForwardClick(object sender, MouseButtonEventArgs e)
    {
        CloseMenus();
        if (_viewOnly)
        {
            ShowPill("只读模式不支持端口映射", isError: true);
            return;
        }
        if (_portForwards is null)
        {
            ShowPill("会话尚未就绪，请稍后再试", isError: true);
            return;
        }
        new PortForwardWindow(_portForwards, _target.HostName) { Owner = this }.ShowDialog();
    }

    private void OnMenuStatsClick(object sender, MouseButtonEventArgs e)
    {
        _statsVisible = !_statsVisible;
        StatsToggleText.Text = _statsVisible ? "隐藏" : "显示";
        // 显隐统一走 ApplyStatsVisibility（每次统计刷新也会对齐一次），不再依赖淡入动画的时序
        ApplyStatsVisibility();
        CloseMenus();
    }

    private void UpdateClipboardLabel()
        => ClipboardStateText.Text = Settings.Current.ClipboardSync ? "开" : "关";

    /// <summary>
    /// 「输入诊断」开关：打开后，被控端会把它**实际按着**的鼠标键实时报回来。
    ///
    /// 为什么值得加这个：用户说"拖不动"时，远程端完全不知道远端到底是
    ///   (a) 从来没收到按下 → 控制端发得不完整
    ///   (b) 一直按着抬不起来 → 抬起丢了
    ///   (c) 状态正确但程序不响应 → 与应用有关
    /// 这三者的修法完全不同。有了这个开关，对着远端桌面上点一下，
    /// 远端真实状态就直接显示在画面中间——不用再靠猜。
    /// </summary>
    private void OnMenuInputProbeClick(object sender, MouseButtonEventArgs e)
    {
        CloseMenus();
        if (_session is null) return;

        _probeOn = !_probeOn;
        _ = _session.SendControlAsync(ControlCodec.InputProbe(_probeOn)).ContinueWith(
            t => AppLog.Debug("输入诊断开关发送失败：" + t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);

        if (_probeOn)
        {
            ShowPill("输入诊断：已开启，对着远端桌面点一下鼠标看下面这行字", life: TimeSpan.FromSeconds(5));
            _probeText.Visibility = Visibility.Visible;
            _peerMask = -1;

            // 本地计数没有"事件"可依，只能靠定时器刷。
            // 250ms 是为了让"我在动、但远端没反应"这种对照能当场读出来。
            _probeTimer ??= new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            _probeTimer.Tick -= OnProbeTick;
            _probeTimer.Tick += OnProbeTick;
            _probeTimer.Start();
            RefreshProbeText();
        }
        else
        {
            _probeTimer?.Stop();
            _probeText.Visibility = Visibility.Collapsed;
            ShowPill("输入诊断：已关闭");
        }
    }

    private void OnProbeTick(object? sender, EventArgs e) => RefreshProbeText();

    /// <summary>被控端回报的"它现在真实按着哪些鼠标键"。</summary>
    private void OnPeerMouseState(byte mask)
    {
        if (!_probeOn) return;

        Dispatcher.InvokeAsync(() =>
        {
            _peerMask = mask;
            RefreshProbeText();
        });
    }

    /// <summary>诊断读数：本地事件计数 + 远端真实按键状态，两行同屏对照。</summary>
    private void RefreshProbeText()
    {
        if (!_probeOn) return;

        if (_peerMask < 0)
        {
            _probeText.Text = "输入诊断：等待被控端上报…（0.2 秒内应出现）";
            _probeText.Foreground = (System.Windows.Media.Brush)FindResource("HudTextTertiary");
            return;
        }

        var on = new List<string>();
        if ((_peerMask & 1) != 0) on.Add("左键");
        if ((_peerMask & 2) != 0) on.Add("右键");
        if ((_peerMask & 4) != 0) on.Add("中键");
        if ((_peerMask & 8) != 0) on.Add("X1");
        if ((_peerMask & 16) != 0) on.Add("X2");

        var remote = on.Count == 0 ? "无" : string.Join(" + ", on);
        _probeText.Text =
            $"本地发出：移动 {_diagMoveEvents}（其中越界 {_diagMoveOutside}，越界时按着键 {_diagMoveOutsideHeld}）"
            + $"　按下 {_diagDown}　抬起 {_diagUp}　回到画面内 {_diagEnter}"
            + $"\n远端实际按着：{remote}";

        _probeText.Foreground = on.Count == 0
            ? (System.Windows.Media.Brush)FindResource("HudTextTertiary")
            : (System.Windows.Media.Brush)FindResource("Accent");
    }

    private void OnMenuClipboardClick(object sender, MouseButtonEventArgs e)
    {
        Settings.Current.ClipboardSync = !Settings.Current.ClipboardSync;
        Settings.Current.Save();
        UpdateClipboardLabel();
        ShowPill("剪贴板同步：" + (Settings.Current.ClipboardSync ? "已开启" : "已关闭"));
        CloseMenus();
    }

    private void OnComboClick(object sender, MouseButtonEventArgs e)
    {
        // Tag 用字符串而不是 x:Static 枚举：XAML 里的枚举字面量在编译期不做校验，
        // 拼错时是运行时静默失败；字符串至少能在 Parse 这里明确报错。
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        if (!Enum.TryParse<KeyCombo>(tag, out var combo)) return;
        CloseMenus();
        _ = SendComboAsync(combo);
    }

    /// <summary>
    /// 合成一次组合键：按下 → 抬起。走同一条 InputEvent 通道，
    /// 不需要协议新增帧类型（对端只是收到几个普通的键事件）。
    /// </summary>
    private async Task SendComboAsync(KeyCombo combo)
    {
        if (_session is null || _viewOnly) return;

        // 虚拟键码：Ctrl=0x11 Alt=0x12 Shift=0x10 Win=0x5B Del=0x2E Tab=0x09 Esc=0x1B
        const ushort ctrl = 0x11, alt = 0x12, win = 0x5B, del = 0x2E, tab = 0x09, esc = 0x1B;

        var keys = combo switch
        {
            KeyCombo.CtrlAltDel => new[] { ctrl, alt, del },
            KeyCombo.AltTab => new[] { alt, tab },
            KeyCombo.Win => new[] { win },
            KeyCombo.Esc => new[] { esc },
            _ => Array.Empty<ushort>(),
        };

        if (keys.Length == 0) return;

        try
        {
            foreach (var k in keys)
            {
                await _session.SendInputAsync(new InputEvent { Kind = InputEventKind.KeyDown, VirtualKey = k })
                    .ConfigureAwait(true);
            }

            // 逆序抬起：修饰键最后松，符合真实按键的物理顺序
            for (var i = keys.Length - 1; i >= 0; i--)
            {
                await _session.SendInputAsync(new InputEvent { Kind = InputEventKind.KeyUp, VirtualKey = keys[i] })
                    .ConfigureAwait(true);
            }

            ShowPill("已发送 " + combo switch
            {
                KeyCombo.CtrlAltDel => "Ctrl+Alt+Del",
                KeyCombo.AltTab => "Alt+Tab",
                KeyCombo.Win => "Win",
                _ => "Esc",
            });
        }
        catch (Exception ex)
        {
            ShowPill("组合键发送失败：" + ex.Message, isError: true);
        }
    }

    // ===================== 面板切换 =====================

    /// <summary>会话窗口里可切换的面板。公开出来是因为主窗口要从外部指定「连上后直接开哪个」。</summary>
    public enum PanelKind { Terminal, Files }

    /// <summary>这个窗口是否连的是指定设备。用于复用已有会话。</summary>
    public bool IsSameTarget(string deviceId) => _target.HostDeviceId == deviceId;

    /// <summary>从外部切面板（主窗口的快捷入口用）。</summary>
    public void ShowPanel(PanelKind kind) => ShowPanelInternal(kind);

    private void OnBackToScreenClick(object sender, RoutedEventArgs e)
    {
        PanelTabs.Selected = null;
        if (_menuOpen) CloseMenus();

        // 性能面板不跟随 HUD 的绑定，回来时按用户上次的选择恢复
        ApplyStatsVisibility();

        // 画面从右侧滑回：语义上「面板在画面之上」，返回就是把它推回右边
        Motion.CrossFade(outgoing: PanelLayer, incoming: ScreenLayer, offsetPx: 8, forward: false);

        // 回到画面必须把焦点还给输入区，否则键盘还在面板里，用户以为「控制断了」
        Dispatcher.BeginInvoke(() => MouseArea.Focus(), DispatcherPriority.Input);
    }

    /// <summary>当前显示的是哪个面板（都没显示时返回 null）。</summary>
    private PanelKind? KindOfVisiblePanel()
    {
        if (PanelLayer.Visibility != Visibility.Visible) return null;
        if (Terminal.Visibility == Visibility.Visible) return PanelKind.Terminal;
        if (Files.Visibility == Visibility.Visible) return PanelKind.Files;
        return null;
    }

    private void OnTabTerminalClick(object sender, RoutedEventArgs e) => ShowPanelInternal(PanelKind.Terminal);
    private void OnTabFilesClick(object sender, RoutedEventArgs e) => ShowPanelInternal(PanelKind.Files);

    private void ShowPanelInternal(PanelKind kind)
    {
        // 主窗口可能在 Show() 之后立刻切面板，而 Loaded 还没跑完：
        // 这时 _session 还是 null，但协调器里已经有了。主动取一次，不依赖事件顺序。
        _session ??= _coordinator.Session;

        if (_session is null)
        {
            ShowPill("会话尚未建立", isError: true);
            return;
        }

        // 能力位是握手期由对端声明的：没有 Terminal 位说明对方不接受终端请求，
        // 提前拦下比让用户看到「一片空白终端」好
        if (kind == PanelKind.Terminal && !_session.PeerCapabilities.HasFlag(Capability.Terminal))
        {
            ShowPill("对方未授权远程终端", isError: true);
            return;
        }

        // 提示语是浮在画面上的，所以无论走哪条失败路径，画面层都必须可见

        if (kind == PanelKind.Files && !_session.PeerCapabilities.HasFlag(Capability.Files))
        {
            ShowPill("对方未授权文件传输", isError: true);
            return;
        }

        var current = KindOfVisiblePanel();

        var firstOpen = PanelLayer.Visibility != Visibility.Visible;

        // 已经在这个面板上再点一次：不重播动画，否则会有一次「闪一下」
        if (!firstOpen && current == kind) return;

        StatsPanel.Visibility = Visibility.Collapsed;
        if (_menuOpen) CloseMenus();

        switch (kind)
        {
            case PanelKind.Terminal:
                if (_terminal is null)
                {
                    _terminal = Terminal;
                    _terminal.SetSession(_session, isHost: false);
                    _terminal.RequestRemoteShell();
                }
                Terminal.Visibility = Visibility.Visible;
                Files.Visibility = Visibility.Collapsed;
                PanelTabs.Selected = TabTerminal;
                TabTerminal.IsChecked = true;
                break;

            case PanelKind.Files:
                if (_files is null)
                {
                    _files = Files;
                    _files.Attach(_session, isHost: false);
                }
                Terminal.Visibility = Visibility.Collapsed;
                Files.Visibility = Visibility.Visible;
                PanelTabs.Selected = TabFiles;
                TabFiles.IsChecked = true;
                break;
        }

        // 首次从画面切到面板：整块交叉淡入，方向按「从画面到内容」向右
        if (firstOpen) Motion.CrossFade(outgoing: ScreenLayer, incoming: PanelLayer, offsetPx: 8, forward: true);
        else Motion.FadeIn(PanelLayer, Motion.Fast);
    }

    // ===================== 关闭 =====================

    private void ApplyViewerMode()
    {
        ViewerBadge.Visibility = _viewOnly ? Visibility.Visible : Visibility.Collapsed;
        MouseArea.IsHitTestVisible = !_viewOnly;
        Cursor = _viewOnly ? Cursors.Arrow : Cursors.None;
    }

    private async void OnCloseClick(object sender, RoutedEventArgs e)
    {
        // 关窗/断开前先清掉本地按着的按钮，否则对端会一直以为左键按着（拖拽卡住）
        ReleaseHeldMouseButtons("断开连接");
        await CloseSessionAsync(CloseReason.UserClosed);
        Close();
    }

    private async Task CloseSessionAsync(CloseReason reason)
    {
        if (_closed) return;
        _closed = true;
        try { _mediaQueue.Writer.TryComplete(); } catch { }
        try { _videoQueue.Writer.TryComplete(); } catch { }

        ReleaseHeldMouseButtons("关闭会话");
        StopMoveFlush();
        InputSink.ReleaseAll();
        _terminal?.Close();
        _files?.Detach();
        try { _ = _portForwards?.DisposeAsync(); } catch { }
        _portForwards = null;

        try
        {
            if (_session is not null) await _session.CloseAsync(reason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Debug("关闭会话时出错（可忽略）：" + ex.Message);
        }

        try { await _coordinator.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Debug("释放会话失败：" + ex.Message); }
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        // 会话结束务必恢复本机系统光标：OverrideCursor 是应用级的，
        // 不清掉会让用户回到主界面后整个程序都没有鼠标指针。
        Mouse.OverrideCursor = null;

        // 材质是窗口级的系统状态，不主动关掉会在窗口销毁后留下残影
        Materials.DisableAcrylic(this);

        _stats.Stop();
        _pillTimer?.Stop();
        _predictSettle?.Stop();
        _predictSettle = null;
        _cursorSyncTimeout?.Stop();
        _cursorSyncTimeout = null;
        _awaitingCursorSync = false;
        _submenuDelay?.Stop();
        _mouseStateTimer?.Stop();
        _mouseStateTimer = null;
        StopMoveFlush();

        _coordinator.PunchStatusChanged -= OnPunchStatusChanged;
        _systemKeyHook?.Dispose();
        _systemKeyHook = null;
        if (_session is not null)
        {
            _session.MediaReceived -= OnMedia;
            _session.MediaGapDetected -= OnMediaGap;
            _session.VideoReceived -= OnVideo;
            _session.VideoGapDetected -= OnVideoGap;
            _session.TerminalReceived -= OnControlStreamReceived;
            _session.HostNoticeReceived -= OnHostNotice;
            _session = null;
        }

        try { _videoQueue.Writer.TryComplete(); } catch { }
        // 等解码队列退出后再释放原生解码器：H264Sharp 的 Dispose 与 Decode 并发会踩坏原生缓冲
        try { _videoDecodeTask?.Wait(TimeSpan.FromMilliseconds(1500)); } catch { }
        try { _videoDecoder?.Dispose(); } catch { }
        _videoDecoder = null;
        try { _videoRgb?.Dispose(); } catch { }
        _videoRgb = null;

        CleanupTask = CloseSessionAsync(CloseReason.UserClosed);
        await CleanupTask;
    }
}










