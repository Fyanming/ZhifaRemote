using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoteDesk.App.Services;
using RemoteDesk.Core.Media;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Media;

/// <summary>
/// 被控端画面管线：采集 → 分块比对 → 只编码变化的块 → 打包发送。
///
/// 四个刻意的设计取舍：
///
/// 1. **按块 JPEG 而不是整屏 JPEG**。整屏编码一次要 8–15ms，30fps 就吃掉一半帧预算；
///    按块只编码变化区域，静止桌面几乎不产生流量（这才是远程桌面「放着不动不发烧」的原因）。
///
/// 2. **不做帧率「补偿」**。如果编码来不及，就少发一帧，绝不排队。
///    排队会让延迟持续累积，用户感觉「越用越卡」，比偶尔掉帧糟糕得多。
///
/// 3. **按帧上限分包，绝不丢块**。FrameCodec 帧头 PayloadLength 是 u16，
///    单帧明文上限 65507 字节；一帧 1080p 全量或大范围变化会超过这个值。
///    做法是把这一帧的脏块拆成多个 MediaPacket 依次发送，每个都控制在
///    MaxPacketBytes 以内——既不会踩线被拒，也不会丢块留下永久花屏。
///
/// 4. **画面与光标彻底解耦（v1.2.28）**。背景永远"干净"，光标是一个 7 字节的小包，
///    由控制端用本机合成直接画。理由是「跟手」这件事被两件事拖累：
///      · 光标画在画面里 → 每动一下都要重编 2 个 128×128 块（8~16KB），
///        网络一抖光标就卡住，用户第一感觉就是"不跟手"；
///      · 光标贴片要经过 JPEG 解码 → 控制端每帧多一次缩放开销。
///    现在光标只在 59 字节的控制帧里传位置，控制端零解码、零编码，永远顺滑；
///    整屏也只在真有内容变化时才抓 BitBlt。
/// </summary>
public sealed class ScreenPipeline : IDisposable
{
    // v1.2.40：采集源抽象为 IScreenSource，优先 DXGI Desktop Duplication，
    // 失败/虚拟屏区域模式自动回退 GDI。管线只认「BGRA top-down 帧 + 光标」契约。
    private readonly IScreenSource _source = new AutoScreenSource();
    private readonly BlockDiffer _differ;
    private readonly int _quality;
    private readonly int _fps;
    private readonly int _blockSize;

    private RemoteSession? _session;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>上一次发出的光标状态，用于去重（隐藏时判断是否要从可见翻转）。</summary>
    private GdiScreenSource.CursorBox _lastCursorSent;

    /// <summary>
    /// 光标层要不要带上光标图标本身（首次出现、或每隔 <see cref="CursorIconRefreshMs"/>）。
    /// 图标是 32×32 的小 PNG（约 1KB），每次移动都带就没意义了；
    /// 但 UDP 丢一帧就会让控制端"没有图标可画"，所以低频重发是必须的兜底。
    /// </summary>
    // 0 而不是 long.MinValue：TickCount64 是正数，减 long.MinValue 会溢出成负数，
    // 导致第一次永远不发图标。0 保证第一次必定带图标。
    private long _lastCursorIconAt;
    private const int CursorIconRefreshMs = 700;

    /// <summary>上一帧实际发出的字节数与时刻，用于判断「通道是否正忙」。</summary>
    private long _lastFrameBytes;
    private long _lastFrameSentAt;

    /// <summary>
    /// 输入时间戳（v1.2.39）：控制端的鼠标/键盘一到就记时，画面循环据此临时进入
    /// "响应模式"——间隔从 33ms（均衡档）压到约 8ms，操作反馈不再傻等下一帧。
    ///
    /// 为什么记时间而不是布尔标志：输入若正好落在刚抓完帧的瞬间，布尔标志会被
    /// 下一次抓帧清掉，导致这次输入反而等满 33ms。时间戳没有"丢失唤醒"的问题：
    /// 只要 300ms 内有输入就保持响应模式，稳稳覆盖鼠标连续移动。
    ///
    /// <see cref="_forceFrame"/> 用于按钮/键盘这类"一次就变"的事件，强制立即出帧。
    /// 用 Volatile 读写：会话线程写、画面循环线程读，不需要锁。
    /// </summary>
    private long _lastInputAt;
    private bool _forceFrame;

    /// <summary>
    /// 全量重传请求（v1.2.41）：P2P 通道切入/回落中继的瞬间，差分器的块哈希基准已经推进，
    /// 但对端在切换瞬间（或单向链路期间）丢掉的块永远等不到重发——表现就是大片黑块和
    /// 错位的旧内容混在一起的花屏。媒体路由任何变化都请求下一帧全量，画布立刻重建。
    /// </summary>
    private int _keyframeRequested;

    /// <summary>请求下一帧做全量重传（媒体通道切入/回落 P2P 时由会话层调用）。</summary>
    public void RequestKeyframe()
    {
        Volatile.Write(ref _keyframeRequested, 1);
        // 视频模式下「全量」等价于强制一个 IDR
        Interlocked.Exchange(ref _videoForceKeyframe, 1);
    }

    /// <summary>控制端报告 JPEG 包组缺失：强制下一帧全量，并允许下一轮发新的组号。</summary>
    public void RequestFullRefresh()
    {
        Volatile.Write(ref _keyframeRequested, 1);
        Interlocked.Exchange(ref _videoForceKeyframe, 1);
    }

    /// <summary>
    /// 请求立刻回报一帧光标位置（控制端结束本地预测前发来的同步请求，v1.2.46）。
    /// 只置标志、不直接发：发送动作留给光标线程，避免跨线程碰 _session 与图标编码。
    /// </summary>
    public void ForceCursorSync() => Volatile.Write(ref _forceCursorSync, 1);

    private int _forceCursorSync;

    /// <summary>光标线程是否已成功发出过至少一帧（诊断 0fps/无光标用）。</summary>
    public bool CursorStreamStarted => Interlocked.Read(ref _sentCursorMessagesSinceStart) > 0;
    private long _sentCursorMessagesSinceStart;

    // 画面循环诊断读数（debug 日志用）
    private bool _lastCaptureOk = true;
    private int _lastDirtyCount = -1;
    private long _cursorCaptureFails;

    /// <summary>输入唤醒时画面的最小间隔（约 125Hz），再快 CPU 和带宽吃不消。</summary>
    private const double WakeIntervalMs = 8;

    /// <summary>键盘/按钮等离散事件强制无视帧间隔立即出帧；纯移动只提帧不强制。</summary>
    public void WakeForInput(bool forceFrame)
    {
        Volatile.Write(ref _lastInputAt, Environment.TickCount64);
        if (forceFrame) Volatile.Write(ref _forceFrame, true);
    }

    /// <summary>光标可见性上一次的日志状态，只在状态翻转时打日志（便于现场排查「看不到鼠标」）。</summary>
    private bool _cursorLogged;

    /// <summary>上一次抓取像素时画面是否"静态"（用于把帧率自适应拉到 60fps）。</summary>
    private bool _lastFrameStatic = true;

    public int SentFrames { get; private set; }
    public long SentBytes { get; private set; }
    public double LastEncodeMs { get; private set; }

    /// <summary>光标消息发送次数（诊断用）。</summary>
    public long SentCursorMessages { get; private set; }

    // 虚拟屏模式：采集锁定到虚拟显示器矩形（虚拟桌面坐标）。宽高为 0 表示采集整个虚拟桌面。
    private readonly int _regionX, _regionY, _regionW, _regionH;
    private bool HasRegion => _regionW > 0 && _regionH > 0;

    // ===================== 视频编码（v1.2.48） =====================
    //
    // 与 JPEG 脏块的关系：两者是互斥的画面通道。视频模式每帧整屏编码，
    // 静止时直接跳过（不产生流量）；JPEG 模式只发变化块。
    // 任何一步失败都退回 JPEG——视频是「更好的画质/更低的码率」，不是可用性前提。
    private readonly bool _preferVideo;
    private readonly bool _hardwareAcceleration;
    private MfH264Encoder? _encoder;
    private bool _videoDecided;
    private uint _videoFrameId;
    private int _videoForceKeyframe = 1;
    private int _videoFallbackRequested;
    private int _videoProbeStarted;
    private int _videoWaitingForKeyframe = 1;
    private int _videoNoIdrCalls;
    private uint _mediaGroupId;
    private long _lastJpegPacketSentAt;
    private long _startedAt;
    private readonly object _videoProbeGate = new();
    private Task? _videoProbeTask;
    private int _stopped;
    private Action? _keyframeHandler;
    private Action? _fullRefreshHandler;
    private Action? _videoFallbackHandler;

    /// <summary>当前画面编码方式（日志/HUD 诊断）。</summary>
    public string EncodingName => _encoder is not null
        ? (_encoder.Hardware ? "H.264 硬编" : "H.264 软编")
        : "JPEG 脏块";

    public ScreenPipeline(int quality, int maxFps)
        : this(quality, maxFps, 0, 0, 0, 0, false, true) { }

    public ScreenPipeline(int quality, int maxFps, int regionX, int regionY, int regionW, int regionH)
        : this(quality, maxFps, regionX, regionY, regionW, regionH, false, true) { }

    public ScreenPipeline(
        int quality, int maxFps, int regionX, int regionY, int regionW, int regionH,
        bool preferVideo, bool hardwareAcceleration)
    {
        var profile = QualityProfile.Of(quality, maxFps);
        _blockSize = profile.BlockSize;
        _quality = profile.JpegQuality;
        _fps = profile.Fps;
        _differ = new BlockDiffer(_blockSize);
        _regionX = regionX;
        _regionY = regionY;
        _regionW = regionW;
        _regionH = regionH;
        _preferVideo = preferVideo;
        _hardwareAcceleration = hardwareAcceleration;
    }

    /// <summary>按配置打开采集源：有区域就只采那块虚拟屏，否则采整个虚拟桌面。</summary>
    private bool OpenSource()
        => HasRegion
            ? _source.Open(_regionX, _regionY, _regionW, _regionH)
            : _source.Open();

    public bool Open()
    {
        if (!OpenSource())
        {
            AppLog.Warn("屏幕采集打开失败：可能处于锁屏或安全桌面");
            return false;
        }
        AppLog.Info($"屏幕采集已就绪 [{_source.Name}] {_source.Width}×{_source.Height}"
                    + (HasRegion ? $"（虚拟屏 @({_regionX},{_regionY})）" : ""));
        return true;
    }

    public void Start(RemoteSession session)
    {
        Volatile.Write(ref _stopped, 0);
        _session = session;
        _startedAt = Environment.TickCount64;
        Interlocked.Exchange(ref _sentCursorMessagesSinceStart, 0);

        // 控制端丢帧/解码失败时会请求关键帧：视频模式下立刻让下一帧变 IDR。
        _keyframeHandler = () => Interlocked.Exchange(ref _videoForceKeyframe, 1);
        session.VideoKeyframeRequested += _keyframeHandler;
        _fullRefreshHandler = RequestFullRefresh;
        session.MediaFullRefreshRequested += _fullRefreshHandler;
        _videoFallbackHandler = () => Interlocked.Exchange(ref _videoFallbackRequested, 1);
        session.VideoFallbackRequested += _videoFallbackHandler;

        _cts = new CancellationTokenSource();

        // 1) 会话期间把系统定时器精度提到 1ms（会话结束恢复）。
        //    默认 15.6ms 的粒度会让 Task.Delay(8) 实际睡 15.6ms：60fps 静态快门
        //    实际只有 30fps，光标采样也是一拍一拍的。
        //    这是**增强项**：winmm 缺失/函数不可用时必须降级按默认粒度跑，
        //    绝不能像 v1.2.37 那样让整个会话启动失败（控制端一直"等待画面"）。
        try
        {
            NativeTimeBeginPeriod(1);
            _timerPeriodSet = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("提高定时器精度失败，按系统默认粒度继续：" + ex.Message);
        }

        // 2) 光标采样独立线程（v1.2.37）。以前光标和抓屏/编码共用一个循环：
        //    一帧编码 20~40ms 期间光标停采，加上 15.6ms 的定时器粒度，
        //    光标位置在源头就滞后 30~50ms。专用线程 1ms 节拍，与画面管线互不阻塞。
        _cursorThread = new Thread(CursorLoop!)
        {
            IsBackground = true,
            Name = "rd-cursor",
            Priority = ThreadPriority.AboveNormal,
        };
        _cursorThread.Start(_cts.Token);

        // 3) 所有可能失败的初始化都做完，最后才启动画面循环。
        //    v1.2.37 把循环放在最前面，Start() 抛异常后循环仍在跑，
        //    会话销毁后继续用已释放的 SessionCrypto 加密 → 满屏 ObjectDisposedException。
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private Thread? _cursorThread;
    private bool _timerPeriodSet;

    /// <summary>光标位置帧的最小发送间隔：约 250Hz 封顶，1000Hz 鼠标也不会刷出一千个 UDP 包。</summary>
    private const int CursorMinSendIntervalMs = 4;

    private void CursorLoop(object state)
    {
        var ct = (CancellationToken)state;
        var last = CursorKeyWithInjection();
        var lastSentAt = 0L;
        var diagAt = Environment.TickCount64;
        long iterations = 0;

        // v1.2.47：1ms 高精度等待。
        //
        // 现场实测：在某些机器/会话里，即使 timeBeginPeriod(1) 返回成功，Thread.Sleep(1)
        // 仍按 15.6ms 的系统节拍返回（被控端日志里 iter 只有 ~64/s，正好 15.6ms）。
        // 光标采样被量化到 15.6ms，输入→光标回报的 p50 就直接多出 8ms、p90 多出 15ms，
        // 用户感知就是「跟手差一截」。这里改用 Windows 10 1803+ 的高精度可等待定时器
        //（CREATE_WAITABLE_TIMER_HIGH_RESOLUTION），1ms 节拍稳定且几乎不占 CPU；
        // 创建失败则退回 Sleep(1)，不影响功能。
        var timer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (timer != IntPtr.Zero)
                    WaitOneMillisecond(timer);
                else
                {
                    try { Thread.Sleep(1); } catch (ThreadInterruptedException) { break; }
                }

                try
                {
                    iterations++;
                if (_session is not { State: SessionState.Active }) continue;

                var diagNow = Environment.TickCount64;
                if (diagNow - diagAt >= 5000)
                {
                    diagAt = diagNow;
                    AppLog.Debug($"光标线程诊断：iter={iterations} 已发={SentCursorMessages} "
                                 + $"捕获失败={_cursorCaptureFails} 距上次发送={diagNow - lastSentAt}ms");
                }

                // v1.2.46：变化判定必须把「注入目标坐标」算进去。
                //
                // 以前只看 GetCursorInfo：在虚拟显示驱动/某些远控场景下，SetCursorPos
                // 之后 GetCursorInfo 读回会滞后甚至不变，于是 changed 一直为 false——
                // 光标帧只在每 700ms 的图标兜底时发一次。控制端靠本地预测看着没问题，
                // 但停手 120ms 后按「最后一帧回报」校正，就是往旧位置跳。
                // 改用注入目标作为判定与回报来源后，移动过程中每一帧都是真实目标位置，
                // 校正自然精确。
                var key = CursorKeyWithInjection();
                var force = Interlocked.Exchange(ref _forceCursorSync, 0) != 0;
                var changed = force || !key.Equals(last);
                var now = Environment.TickCount64;
                var iconDue = now - _lastCursorIconAt >= CursorIconRefreshMs;
                if (!changed && !iconDue) continue;

                if (!force && changed && now - lastSentAt < CursorMinSendIntervalMs) continue;

                last = key;
                lastSentAt = now;
                // 采集源正在重建（ResetSource）时会短暂打不开：这一轮跳过，下一轮再读
                if (!_source.Capture(needsPixels: false))
                {
                    _cursorCaptureFails++;
                    continue;
                }
                SendCursorMessage(forceIcon: iconDue);
            }
            catch (Exception ex)
                {
                    // 光标是增强项：采样失败不能影响画面管线，下一轮重新读
                    AppLog.Debug("光标采样异常（已忽略）：" + ex.Message);
                }
            }
        }
        finally
        {
            if (timer != IntPtr.Zero) CloseHandle(timer);
        }
    }

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string? name, uint flags, uint access);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr handle, ref long dueTime, int period,
        IntPtr routine, IntPtr arg, bool resume);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>精确等待 1ms（相对时间，100ns 单位取负）。</summary>
    private static void WaitOneMillisecond(IntPtr timer)
    {
        long due = -10_000; // 1ms
        if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            Thread.Sleep(1);
            return;
        }
        WaitForSingleObject(timer, 50);
    }

    /// <summary>
    /// 光标去重键：位置优先取「最后一次注入的目标坐标」。
    /// 注入是我们自己驱动的，注入目标就是权威位置；超过有效期没有注入时
    /// （用户在远端本机操作鼠标）才回退 GetCursorInfo。
    /// </summary>
    private static GdiScreenSource.CursorKey CursorKeyWithInjection()
    {
        var key = GdiScreenSource.QueryCursorKey();
        if (InputSink.TryGetLastInjectedPosition(out var injX, out var injY))
            key = key with { X = injX, Y = injY };
        return key;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // 画面采样节奏分两档，本质是在「流畅」「带宽」「CPU」之间取平衡：
        //   · 画面有变化：按用户设置的帧率（_fps）
        //   · 画面静止：60fps 的"相机快门"——变化立刻出帧
        // 光标不在这里：它有专用线程（见 CursorLoop），1ms 节拍，不受编码阻塞。
        var frameIntervalMs = 1000.0 / Math.Max(1, _fps);
        var fastFrameIntervalMs = 1000.0 / 60.0;
        const int pollMs = 8;

        var forceKeyframe = true;
        var consecutiveErrors = 0;
        var lastFrameAt = Environment.TickCount64;
        var diagAt = Environment.TickCount64;
        // 采集源在 Start() 之前由调用方 Open() 过一次，这里只负责 Capture。
        // 早期版本每帧都调 Open()：它每次都 GetDC/CreateDIBSurface 却不释放旧句柄，
        // 既泄漏 GDI 资源，又会在会话切换时留下不一致的宽高状态。
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pollMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }

            // 低频诊断（debug 日志）：0fps 现场唯一能区分「循环没跑」「采集失败」
            // 「一直判静态」「编码输出 0 包」的读数。只在 debugLogging 打开时落盘。
            var diagNow = Environment.TickCount64;
            if (diagNow - diagAt >= 5000)
            {
                diagAt = diagNow;
                AppLog.Debug($"画面循环诊断：state={_session?.State} capture={_lastCaptureOk} "
                             + $"dirty={_lastDirtyCount} frames={SentFrames} bytes={SentBytes}");
            }

            if (_session is not { State: SessionState.Active }) continue;

            try
            {
                var now = Environment.TickCount64;

                // ---------- 画面 ----------
                // 有输入时临时进入"响应模式"：间隔压到 WakeIntervalMs，让悬停/点击反馈
                // 紧跟操作；离散事件（按钮/键盘）强制立即出帧。静下来后恢复用户设定的帧率。
                var sinceInput = now - Volatile.Read(ref _lastInputAt);
                var interactive = _lastInputAt > 0 && sinceInput < 300;
                var forced = Volatile.Read(ref _forceFrame);

                // 媒体通道切入/回落 P2P 的瞬间请求全量：对端画布与差分器基准已脱节，
                // 不全量重传一次，缺失的块永远补不上（花屏自愈的关键）
                if (Interlocked.Exchange(ref _keyframeRequested, 0) != 0) forceKeyframe = true;

                var interval = _lastFrameStatic ? fastFrameIntervalMs : frameIntervalMs;
                if (interactive) interval = Math.Min(interval, WakeIntervalMs);
                if (forced) interval = 0;

                var due = now - lastFrameAt >= interval;
                if (!due && !forceKeyframe) continue;

                lastFrameAt = now;
                if (forced) Volatile.Write(ref _forceFrame, false);

                if (!_source.Capture(needsPixels: true))
                {
                    _lastCaptureOk = false;
                    // 锁屏 / 会话切换时采集会短暂失败，连续失败才重建采集源
                    if (++consecutiveErrors >= 30)
                    {
                        consecutiveErrors = 0;
                        ResetSource();
                    }
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                _lastCaptureOk = true;
                consecutiveErrors = 0;

                // 先让 JPEG 首屏/全量包发出，再后台探测 H.264。
                // 原来在第一帧之前同步探测，QSV 多候选可能阻塞数秒，控制端一直停在“等待画面”。
                if (_preferVideo && !_videoDecided && SentFrames > 0) StartVideoProbe();

                var sw = Stopwatch.StartNew();
                var dirty = _differ.Diff(_source.Pixels, _source.Width, _source.Height, forceKeyframe);
                _lastDirtyCount = dirty.Count;

                _lastFrameStatic = dirty.Count == 0;

                // ---------- 视频通道 ----------
                var fallbackRequested = Interlocked.Exchange(ref _videoFallbackRequested, 0) != 0;
                if (fallbackRequested)
                {
                    if (_encoder is not null) DisableVideo("控制端连续无法解码，回退 JPEG 全量");
                    else _differ.Reset(); // 已是 JPEG 也必须补发全量，不能被“无脏区”跳过
                    // DisableVideo/Reset 已清空差分基线；必须在本轮重新算一次全量脏区，
                    // 否则沿用上面的 dirty=空，会出现“已回退却仍然不发画面”。
                    forceKeyframe = true;
                    dirty = _differ.Diff(_source.Pixels, _source.Width, _source.Height, true);
                    _lastDirtyCount = dirty.Count;
                    _lastFrameStatic = false;
                }

                if (_encoder is not null)
                {
                    var requestKey = forceKeyframe || Interlocked.Exchange(ref _videoForceKeyframe, 0) != 0;
                    forceKeyframe = false;

                    // 静止画面不编码：不产生流量，也不占 CPU；动一下立刻出帧。
                    // 但仍需媒体心跳，否则控制端无法区分“静止”和“视频链路停摆”。
                    if (dirty.Count == 0 && !requestKey)
                    {
                        await SendMediaHeartbeatAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    var session0 = _session;
                    if (session0 is null) break;
                    await SendVideoFrameAsync(session0, requestKey, sw, ct).ConfigureAwait(false);
                    // 编码器可能在本轮因持续无输出而自我禁用。下一轮必须用重置后的
                    // 差分基线重发全量 JPEG，不能沿用上一轮“无脏区”的结论。
                    forceKeyframe = _encoder is null;
                    continue;
                }

                if (dirty.Count == 0)
                {
                    forceKeyframe = false;
                    // 静止画面不重复编码，但每秒发一个空媒体包作为“采集/发送循环存活”
                    // 心跳。控制端据此区分正常静止与真正的画面通道停摆。
                    await SendMediaHeartbeatAsync(ct).ConfigureAwait(false);
                    continue;
                }

                forceKeyframe = false;

                var packets = BuildPackets(dirty);
                if (packets.Count == 0)
                {
                    AppLog.Debug($"画面诊断：脏块 {dirty.Count} 个，但编码输出 0 包（尺寸 {_source.Width}×{_source.Height}）");
                    continue;
                }

                long sentBytes = 0;
                var groupId = ++_mediaGroupId;
                for (var i = 0; i < packets.Count; i++)
                {
                    packets[i].GroupId = groupId;
                    packets[i].GroupIndex = (ushort)i;
                    packets[i].GroupCount = (ushort)packets.Count;
                    sentBytes += packets[i].EstimatedSize;
                }
                if (SentFrames == 0)
                {
                    AppLog.Info($"首帧已发送：{_source.Width}×{_source.Height}，"
                                + $"{packets.Count} 包 / {sentBytes} 字节，编码 {sw.Elapsed.TotalMilliseconds:0.0}ms");
                }

                // 会话可能刚好在这一帧编码期间被对端关闭（_session 被 Stop() 置空）。
                // 直接读字段会 NRE —— 现场日志里那串
                // 「画面单帧异常 Object reference not set ... ScreenPipeline.LoopAsync」
                // 就是它：异常被吞掉、循环继续，但用户看到的是断线瞬间的黑屏卡顿。
                var session = _session;
                if (session is null) break;
                foreach (var packet in packets)
                    await session.SendMediaAsync(packet, ct).ConfigureAwait(false);
                SentFrames++;
                SentBytes += sentBytes;
                _lastFrameBytes = sentBytes;
                _lastFrameSentAt = now;
                LastEncodeMs = sw.Elapsed.TotalMilliseconds;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 单帧异常绝不能让整条管线永久退出——那正是「连上了却一直等待画面」的根因。
                // 记一笔后继续下一帧；下一帧重新做差异检测通常能自愈。
                consecutiveErrors++;
                AppLog.Warn("画面单帧异常（已忽略，继续）", ex);
                if (consecutiveErrors >= 30)
                {
                    // 连续异常说明采集源状态已坏：重置并强制下一帧全量重传
                    consecutiveErrors = 0;
                    forceKeyframe = true;
                    ResetSource();
                }
            }
        }
    }

    /// <summary>
    /// 决定这一场会话走不走视频通道。
    ///
    /// 三个前提缺一不可：
    ///   1. 用户设置允许（Auto / 强制 H.264）；
    ///   2. 对端在能力协商里声明支持 H.264 解码（老控制端没有，发过去就是黑屏）；
    ///   3. 本机探测到真正能出包的编码器（Intel QSV「只收不出」就是在这一步被挡掉）。
    /// 任何一项不满足都留在 JPEG 脏块模式，不影响可用性。
    /// </summary>
    private void StartVideoProbe()
    {
        if (Interlocked.Exchange(ref _videoProbeStarted, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try { TryInitVideo(); }
            catch (Exception ex) { AppLog.Warn("H.264 后台探测异常，继续使用 JPEG", ex); }
        });
    }

    private void TryInitVideo()
    {
        var session = _session;
        if (session is null || session.State != SessionState.Active) return;

        if (!session.PeerCapabilities.HasFlag(Capability.VideoH264))
        {
            // 能力帧比 Established 晚到一点是常态，等 3 秒再下结论。
            // 探测只启动一次：能力尚未到达时保持 JPEG，之后由首帧循环再次检查。
            if (Environment.TickCount64 - _startedAt < 3000)
            {
                // 下一轮再查；不要在能力帧到达前把 _videoDecided 永久置位。
                Interlocked.Exchange(ref _videoProbeStarted, 0);
                return;
            }
            _videoDecided = true;
            AppLog.Info("对端不支持 H.264 解码，画面继续使用 JPEG 脏块");
            return;
        }

        var w = _source.Width;
        var h = _source.Height;
        var fps = Math.Max(1, _fps);
        var bitrate = (int)Math.Clamp(w * (long)h * fps * 0.05, 1_500_000, 10_000_000);

        var encoder = MfH264Encoder.TryCreate(w, h, fps, bitrate, _hardwareAcceleration, out var error);
        if (encoder is null)
        {
            _videoDecided = true;
            AppLog.Warn("视频编码器不可用，回退 JPEG 脏块：" + error);
            return;
        }

        // 会话可能在探测期间关闭：不能把新编码器挂到旧管线上。
        if (_cts?.IsCancellationRequested != false || session.State != SessionState.Active)
        {
            encoder.Dispose();
            return;
        }

        _encoder = encoder;
        _videoDecided = true;
        _videoWaitingForKeyframe = 1;
        _videoNoIdrCalls = 0;
        Interlocked.Exchange(ref _videoForceKeyframe, 1);
        AppLog.Info($"画面切换到视频通道：{EncodingName} {encoder.CodedWidth}×{encoder.CodedHeight}@{fps} "
                    + $"目标码率 {bitrate / 1000}kbps");
    }

    /// <summary>编码并发送一帧视频（可能被 MFT 拆成多个输出帧）。</summary>
    private async Task SendVideoFrameAsync(RemoteSession session, bool requestKeyframe, Stopwatch sw, CancellationToken ct)
    {
        var encoder = _encoder;
        if (encoder is null) return;
        if (requestKeyframe)
        {
            // 每次请求 IDR 后都先冻结 P 帧，直到真正的 IDR 输出。
            Volatile.Write(ref _videoWaitingForKeyframe, 1);
            _videoNoIdrCalls = 0;
        }

        var frames = encoder.Encode(_source.Pixels, _source.Width * 4, requestKeyframe);
        LastEncodeMs = sw.Elapsed.TotalMilliseconds;

        if (frames.Count == 0)
        {
            // 探测通过但持续不出包（驱动被抢占 / 分辨率切换）：30 帧后彻底回退，
            // 避免整场会话停在「有连接没画面」。
            if (encoder.ConsecutiveEmpty >= 30) DisableVideo("连续 30 帧没有输出");
            return;
        }

        long bytes = 0;
        var now = (uint)Environment.TickCount64;
        foreach (var frame in frames)
        {
            // MFT 可能先输出 SPS/PPS 或非 IDR 帧。参考链尚未建立时，P 帧对控制端
            // 没有意义，还会让后续解码器持续花屏；只放行真正的 IDR。
            if (Volatile.Read(ref _videoWaitingForKeyframe) != 0)
            {
                if (!frame.Keyframe)
                {
                    _videoNoIdrCalls++;
                    continue;
                }
                Volatile.Write(ref _videoWaitingForKeyframe, 0);
                _videoNoIdrCalls = 0;
            }

            var id = ++_videoFrameId;
            var fragments = VideoPacket.Split(VideoCodec.H264, frame.Keyframe, id,
                encoder.CodedWidth, encoder.CodedHeight, now, frame.Data);
            foreach (var fragment in fragments)
            {
                await session.SendVideoAsync(fragment, ct).ConfigureAwait(false);
                bytes += fragment.Length;
            }
        }

        if (Volatile.Read(ref _videoWaitingForKeyframe) != 0 && _videoNoIdrCalls >= 90)
            DisableVideo("连续 3 秒未产出可解码 IDR");

        SentFrames += frames.Count;
        SentBytes += bytes;
        _lastFrameBytes = bytes;
        _lastFrameSentAt = Environment.TickCount64;
        if (SentFrames == frames.Count)
        {
            AppLog.Info($"首个视频帧已发送：{encoder.CodedWidth}×{encoder.CodedHeight}，"
                        + $"{frames.Count} 帧 / {bytes} 字节，编码 {LastEncodeMs:0.0}ms [{EncodingName}]");
        }
    }

    /// <summary>视频通道不可用：释放编码器并强制下一帧 JPEG 全量重传（控制端画布已空）。</summary>
    private void DisableVideo(string reason)
    {
        var encoder = _encoder;
        _encoder = null;
        // 本次会话不再自动重试同一个可能异常的编码器，避免 JPEG/H.264 来回切换。
        _videoDecided = true;
        _videoProbeStarted = 1;
        _videoWaitingForKeyframe = 1;
        try { encoder?.Dispose(); } catch { }
        _differ.Reset();
        AppLog.Warn("视频编码已回退到 JPEG 脏块：" + reason);
    }

    /// <summary>发一条光标消息（控制帧，59 字节级）。
    ///
    /// 内容只有「屏幕坐标 + 尺寸 + 可见性」，改由控制端用 WPF 本机合成画出来：
    ///   · 不经过 JPEG 编解码 → 没有振铃、没有额外缩放，箭头永远清晰
    ///   · 不占用画面帧率 → 90Hz 的位移也能一个不漏地送过去
    ///   · 不产生画面脏块 → 鼠标满屏飞也不会把带宽打满
    ///
    /// 图标本身（32×32 PNG）只在光标刚出现、或每 700ms 兜底带一次：
    /// 绝大多数包只有十几个字节，网络一抖也不会让控制端"没有鼠标可画"。
    /// </summary>
    private void SendCursorMessage(bool forceIcon = false)
    {
        var session = _session;
        if (session is null) return;

        var c = _source.Cursor;

        // v1.2.45：光标位置以「最后一次注入目标」为准。
        // 虚拟显示驱动上 SetCursorPos 后 GetCursorInfo 读回会滞后一拍（实测），
        // 直接用 c.X/c.Y（滞后值）回报，控制端停手 120ms 后就按旧坐标校正 → 光标乱跳。
        // 远端光标本就是我们注入驱动的，注入目标坐标才是权威；仅在最近注入过时采用。
        int cursorX = c.X, cursorY = c.Y;
        if (c.Visible && InputSink.TryGetLastInjectedPosition(out var injX, out var injY))
        {
            cursorX = injX - _source.OriginX - _source.CursorHotX;
            cursorY = injY - _source.OriginY - _source.CursorHotY;
        }

        if (!c.Visible)
        {
            // 光标被隐藏（全屏视频、输入法候选、切到安全桌面）：通知控制端把箭头去掉。
            // 只在"刚才还看得见"时发，避免每秒重复刷一条没意义的"隐藏"。
            if (_lastCursorSent.Visible)
            {
                _lastCursorSent = default;
                _cursorLogged = false;
                SendCursorPacket(session, 0, 0, 0, 0, visible: false, icon: null);
                AppLog.Info("光标跟踪已暂停（光标被隐藏或移出画面）");
            }
            return;
        }

        var now = Environment.TickCount64;

        // 位置没变、只是到了兜底时间：直接把同一个位置再发一遍（控制端幂等），
        // 换来的是图标不会丢。图标本身 700ms 才编一次，开销可以忽略。
        _lastCursorSent = c;

        byte[]? icon = null;
        if (forceIcon)
        {
            // 不论编码成功与否都记时：编码持续失败时不能退化成每 1ms 发一包
            _lastCursorIconAt = now;
            icon = GdiScreenSource.EncodeIconPng(c.Handle);
        }

        // 带上热点：控制端本地预测光标位置时要靠它把箭头尖端对齐到指针下
        if (!SendCursorPacket(session, cursorX, cursorY, c.Width, c.Height, visible: true, icon,
                _source.CursorHotX, _source.CursorHotY)) return;

        SentCursorMessages++;
        Interlocked.Increment(ref _sentCursorMessagesSinceStart);
        if (_cursorLogged != c.Visible)
        {
            _cursorLogged = true;
            AppLog.Info($"光标跟踪已启用（{c.Width}×{c.Height} @ {c.X},{c.Y}，热点 {_source.CursorHotX},{_source.CursorHotY}）");
        }
    }

    private static bool SendCursorPacket(
        RemoteSession session, int x, int y, int w, int h, bool visible, byte[]? icon, int hotX = -1, int hotY = -1)
    {
        try
        {
            var payload = ControlCodec.Cursor(x, y, (ushort)w, (ushort)h, visible, icon, hotX, hotY);
            _ = session.SendCursorAsync(payload).ContinueWith(
                t => AppLog.Debug("光标消息发送失败：" + t.Exception?.GetBaseException().Message),
                TaskContinuationOptions.OnlyOnFaulted);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug("光标消息构造失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>重建采集源（释放旧句柄再 Open），用于连续采集失败后的自愈。</summary>
    private void ResetSource()
    {
        try
        {
            _source.Dispose();
            if (!OpenSource())
                AppLog.Warn("画面采集源重建失败：可能处于锁屏或安全桌面");
        }
        catch (Exception ex)
        {
            AppLog.Warn("画面采集源重建异常", ex);
        }
    }

    /// <summary>
    /// 把一帧的脏块拆成若干个不超过帧上限的 MediaPacket。
    /// 关键：绝不丢块。早期版本在整包超过 200KB 时丢弃最大块并 break，
    /// 但 BlockDiffer 的 hash 已经更新，被丢的块永远不会再重发，导致永久花屏；
    /// 更糟的是 200KB 本身就远超 FrameCodec 的 u16 帧上限（65507），
    /// 每帧都在 SendMediaAsync 里抛异常被吞，对端一帧都收不到。
    /// 现在改为按 MaxPacketBytes 连续分包，所有块都发得出去。
    /// </summary>
    private List<MediaPacket> BuildPackets(List<BlockDiffer.DirtyRect> dirty)
    {
        var frameW = (ushort)Math.Min(ushort.MaxValue, _source.Width);
        var frameH = (ushort)Math.Min(ushort.MaxValue, _source.Height);

        var packets = new List<MediaPacket>();
        var packet = NewPacket(frameW, frameH);
        var stride = _source.Width * 4;
        var pixels = _source.Pixels;

        // 从大到小排：大块先发，控制端能更早看到画面主体
        dirty.Sort((a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));

        foreach (var rect in dirty)
        {
            var crop = BlockDiffer.Crop(pixels, stride, rect.X, rect.Y, rect.Width, rect.Height);
            // crop 是按块裁出的紧凑数组（每行 rect.Width*4 字节），必须用它自己的
            // stride 去建位图。传全屏 stride 会让 BitmapSource.Create 判定缓冲区不足，
            // 抛 ArgumentOutOfRangeException——这正是画面管线崩溃、对端一直等画面的元凶。
            var jpeg = EncodeJpeg(crop, rect.Width, rect.Height, rect.Width * 4);
            if (jpeg is null) continue;

            var block = new MediaBlock
            {
                X = (ushort)rect.X,
                Y = (ushort)rect.Y,
                Width = (ushort)rect.Width,
                Height = (ushort)rect.Height,
                Quality = (byte)_quality,
                Jpeg = jpeg,
            };

            AppendBlock(packets, ref packet, block, frameW, frameH);
        }

        if (packet.Blocks.Count > 0) packets.Add(packet);
        return packets;
    }

    /// <summary>按单包上限装箱；超了就封口当前包、另起一包。</summary>
    private static void AppendBlock(
        List<MediaPacket> packets, ref MediaPacket packet, MediaBlock block, ushort frameW, ushort frameH)
    {
        // 单块块头开销 13 字节（MediaPacket 编码格式）。
        if (packet.Blocks.Count > 0 &&
            packet.EstimatedSize + 13 + block.Jpeg.Length > MediaPacket.MaxPacketBytes)
        {
            packets.Add(packet);
            packet = NewPacket(frameW, frameH);
        }

        packet.Blocks.Add(block);
    }

    private async Task SendMediaHeartbeatAsync(CancellationToken ct)
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastJpegPacketSentAt) < 1000) return;
        if (_session is not { State: SessionState.Active } session) return;
        var heartbeat = NewPacket(
            (ushort)Math.Min(ushort.MaxValue, _source.Width),
            (ushort)Math.Min(ushort.MaxValue, _source.Height));
        await session.SendMediaAsync(heartbeat, ct).ConfigureAwait(false);
        Volatile.Write(ref _lastJpegPacketSentAt, Environment.TickCount64);
    }

    private static MediaPacket NewPacket(ushort frameW, ushort frameH) =>
        new()
        {
            TimestampMs = (uint)Environment.TickCount64,
            FrameWidth = frameW,
            FrameHeight = frameH,
        };

    private byte[]? EncodeJpeg(byte[] bgra, int width, int height, int stride)
    {
        try
        {
            var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
            var encoder = new JpegBitmapEncoder
            {
                QualityLevel = Math.Clamp(_quality, 30, 95),
            };
            encoder.Frames.Add(BitmapFrame.Create(bmp));

            using var ms = new MemoryStream(4096);
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or IOException)
        {
            // 单块编码失败不该影响整帧：跳过它，下一轮差异检测会再抓到
            return null;
        }
    }

    /// <summary>分辨率变化（切换显示器、改缩放）后强制重发整屏。</summary>
    public void Invalidate() => _differ.Reset();

    public void Stop()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        // 先停光标线程再置空 _session：线程里只读 _session 字段，不碰已释放资源
        try
        {
            if (_cursorThread is { IsAlive: true })
            {
                _cursorThread.Join(TimeSpan.FromMilliseconds(1500));
                if (_cursorThread.IsAlive) _cursorThread.Interrupt();
            }
        }
        catch { /* 关会话时不阻塞 */ }
        _cursorThread = null;

        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 关会话时不阻塞 */ }
        _loop = null;
        _cts?.Dispose();
        _cts = null;

        // 先摘掉会话事件再释放编码器：会话可能比管线活得久（重连/换画质）
        if (_session is { } session)
        {
            if (_keyframeHandler is not null)
                try { session.VideoKeyframeRequested -= _keyframeHandler; } catch { }
            if (_fullRefreshHandler is not null)
                try { session.MediaFullRefreshRequested -= _fullRefreshHandler; } catch { }
            if (_videoFallbackHandler is not null)
                try { session.VideoFallbackRequested -= _videoFallbackHandler; } catch { }
        }
        _keyframeHandler = null;
        _fullRefreshHandler = null;
        _videoFallbackHandler = null;
        _session = null;

        try { _encoder?.Dispose(); } catch { }
        _encoder = null;

        if (_timerPeriodSet)
        {
            _timerPeriodSet = false;
            try { NativeTimeEndPeriod(1); } catch { /* 降级路径：恢复失败也不影响关会话 */ }
        }
    }

    // 方法名带 Native 前缀时，P/Invoke 默认要找的同名导出（NativeTimeBeginPeriod）
    // 在 winmm.dll 里并不存在，必须显式指定 EntryPoint。v1.2.37 就是漏了这一步，
    // 一进会话就 EntryPointNotFoundException → 被控端会话启动失败 → 控制端永远等画面。
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint NativeTimeBeginPeriod(uint ms);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint NativeTimeEndPeriod(uint ms);

    public void Dispose()
    {
        Stop();
        _source.Dispose();
    }

    /// <summary>当前采集源（HUD 需要读它的尺寸/光标/名称，用于自绘光标层与状态展示）。</summary>
    public IScreenSource Source => _source;
}

