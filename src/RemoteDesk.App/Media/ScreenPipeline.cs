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

    /// <summary>
    /// 请求下一帧做全量重传。媒体通道切入/回落 P2P 时由会话层调用：
    /// <paramref name="routeActive"/> 为 false（回落中继）时同时武装「回落保险丝」——
    /// v1.2.59：回落瞬间关键帧若在中继上发送失败（中继 WS 在 P2P 活跃期间长期闲置
    /// 可能已半死），异常被单帧 catch 吞掉、差分器基准却已推进，画面静止后永远
    /// dirty=0，控制端就是 HUD 上那个永久 0fps。保险丝：回落窗口内 3 秒无成功发送
    /// 就自动再补关键帧（最多 3 次），彻底消除「回落即冻结」。
    /// </summary>
    public void RequestKeyframe(bool routeActive = true)
    {
        Volatile.Write(ref _keyframeRequested, 1);
        if (routeActive)
        {
            _routeFallbackAt = 0;
        }
        else
        {
            _routeFallbackAt = Environment.TickCount64;
            _fallbackKeyframesSent = 0;
        }
    }

    /// <summary>回落保险丝锚点（TickCount64）：0 = 未武装。</summary>
    private long _routeFallbackAt;
    private int _fallbackKeyframesSent;

    /// <summary>最后一次成功发送画面帧的时刻（TickCount64），保险丝与诊断用。</summary>
    private long _lastGoodSendAt;

    /// <summary>上一次关键帧发送失败的时刻（TickCount64），失败重试节流 500ms 用。</summary>
    private long _lastKeyframeFailAt;

    /// <summary>
    /// v1.2.60 UDP 丢块自愈（repair 队列）：增量包走不可靠 UDP，P2P 链路一抖，
    /// 个别块丢了——动态桌面下一帧内容变化会重画（自愈）；**静态桌面**没有后续
    /// 变化，缺的块就永远空着，控制端看到「窗口一块一块地消失」。每发出一个含脏块
    /// 的帧，把脏块登记进 repair 队列，按 1.5s → 3s → 6s 指数退避重发（重编码当前
    /// 像素，内容已再变就发新内容，无害）。重发 3 次仍到期说明链路持续抖（repair
    /// 本身也在丢），升级为强制关键帧——关键帧走中继可靠 TCP，洞必然补上。
    /// 仅在画面循环线程访问，无需锁。
    /// </summary>
    private readonly List<(BlockDiffer.DirtyRect Rect, long DueAt, int Attempts)> _repairQueue = new();
    private const int RepairBaseDelayMs = 1500;
    /// <summary>重发到此次数仍缺块，转关键帧全量覆盖（走中继，必达）。</summary>
    private const int RepairMaxAttempts = 3;
    private const int RepairQueueCap = 400;
    private const int RepairMaxBlocksPerPass = 16;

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

    /// <summary>v1.2.58 区域锁定完整性：采集分辨率偏离锁定区域的连续次数（见 CheckRegionIntegrity）。</summary>
    private int _regionMismatchCount;

    /// <summary>管线宿主（SessionCoordinator），需要整条管线重建时回调其 RestartPipeline。</summary>
    internal Action<string>? OwnerRestartRequested;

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

    /// <summary>v1.2.69：发送环节丢弃的块数（编码失败 + 发送失败），诊断「块消失」用。</summary>
    private long _blocksDroppedBySend;
    public long BlocksDroppedBySend => Interlocked.Read(ref _blocksDroppedBySend);

    /// <summary>光标消息发送次数（诊断用）。</summary>
    public long SentCursorMessages { get; private set; }

    // 虚拟屏模式：采集锁定到虚拟显示器矩形（虚拟桌面坐标）。宽高为 0 表示采集整个虚拟桌面。
    private readonly int _regionX, _regionY, _regionW, _regionH;
    private bool HasRegion => _regionW > 0 && _regionH > 0;

    public ScreenPipeline(int quality, int maxFps) : this(quality, maxFps, 0, 0, 0, 0) { }

    public ScreenPipeline(int quality, int maxFps, int regionX, int regionY, int regionW, int regionH)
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

    /// <summary>
    /// v1.2.58：采集源打开后若实际分辨率与请求的虚拟屏区域不符，自动重启整条管线
    /// 重新走「虚拟屏锁定」。背景：虚拟屏锁定走 GDI 区域采集；用户随后在系统设置里
    /// 改虚拟屏分辨率时，Windows 可能把虚拟显示器顶到主屏（桌面 (0,0)）——DXGI
    /// 主屏采集立即得手，区域锁定被永久绕过。表现：会话中途突然看到被控端整块
    /// 物理桌面（含隐私窗口），虚拟屏形同虚设；画质切换（RestartPipeline）都会
    /// 恢复锁定，所以表现为「重新连接就好」。现在发现偏差就回请求的 1024×768
    /// 区域重建，偏差持续 3 次才动手（给系统完成分辨率切换的缓冲），分辨率一致
    /// 或已带区域时不触发。
    /// </summary>
    public void CheckRegionIntegrity()
    {
        // 宽松轮询：读两个 int + 原子计数，无锁。竞态无害——最坏是计数少记一次，
        // 偏差持续存在时下一 tick 照样累计到 3。
        if (!HasRegion) return;
        if (_source.Width == _regionW && _source.Height == _regionH)
        {
            // 分辨率一致：清除偏差计数（分辨率切回/管线重建后的常态）
            if (Volatile.Read(ref _regionMismatchCount) != 0)
                Interlocked.Exchange(ref _regionMismatchCount, 0);
            return;
        }

        var mismatch = Interlocked.Increment(ref _regionMismatchCount);
        if (mismatch == 1 || mismatch == 2)
        {
            AppLog.Warn($"采集分辨率偏离虚拟屏锁定区域（当前 {_source.Width}×{_source.Height}，"
                        + $"锁定 {_regionW}×{_regionH}，连续第 {mismatch} 次）");
            return;
        }
        if (mismatch > 3) return; // 重建请求已发出，等新管线接管（换代保护会丢弃旧循环）

        Interlocked.Exchange(ref _regionMismatchCount, 0);
        AppLog.Warn("判定虚拟屏被顶到主屏（用户改过虚拟屏分辨率），重建采集源恢复区域锁定");

        // 重建走 SessionCoordinator.RestartPipeline（关旧建新 + 换代保护，
        // 画质切换用的同一条线程安全路径）。采集源尺寸变化意味着差分器基准
        // 与画布尺寸脱节，新管线 Start 时本就强制关键帧，画布按新帧头重建。
        try { OwnerRestartRequested?.Invoke("虚拟屏锁定丢失，重建采集"); }
        catch (Exception ex) { AppLog.Warn("虚拟屏锁定重建请求失败：" + ex.Message); }
    }

    public void Start(RemoteSession session)
    {
        _session = session;
        Interlocked.Exchange(ref _sentCursorMessagesSinceStart, 0);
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

        // 3) 隐藏被控端系统光标（v1.2.53）：控制端已经本地合成光标（跟手、零延迟），
        //    被控端桌面若存在软件光标合成（指针轨迹/某些驱动），DXGI 桌面图会把真实
        //    光标采进画面 → 控制端看到「跟手的合成光标 + 滞后的画面内光标」双鼠标。
        //    隐藏是远控软件的标准做法。失败只记日志，不影响会话。
        HostCursorSuppressor.Start();

        // 4) 所有可能失败的初始化都做完，最后才启动画面循环。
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
        var isKeyframeTick = false; // 本 tick 是否在发关键帧（catch 里失败重试用）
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

                // v1.2.58 区域锁定完整性巡检：采集分辨率偏离虚拟屏锁定区域（虚拟屏被
                // 顶到主屏）时重建管线。放在会话检查之后，未建连时纯读两个 int，零开销。
                CheckRegionIntegrity();

                // 会话引用：repair 自愈与常规帧共用（循环 tick 内局部的稳定快照，
                // 发送期间 _session 被 Stop() 置空也只是本 tick 用旧引用发完）
                var session = _session;
                if (session is null) break;

                // ---------- 画面 ----------
                // 有输入时临时进入"响应模式"：间隔压到 WakeIntervalMs，让悬停/点击反馈
                // 紧跟操作；离散事件（按钮/键盘）强制立即出帧。静下来后恢复用户设定的帧率。
                var sinceInput = now - Volatile.Read(ref _lastInputAt);
                var interactive = _lastInputAt > 0 && sinceInput < 300;
                var forced = Volatile.Read(ref _forceFrame);

                // 媒体通道切入/回落 P2P 的瞬间请求全量：对端画布与差分器基准已脱节，
                // 不全量重传一次，缺失的块永远补不上（花屏自愈的关键）
                if (Interlocked.Exchange(ref _keyframeRequested, 0) != 0) forceKeyframe = true;

                // v1.2.59 回落保险丝：回落窗口（15s）内 3 秒无成功发送 → 自动补关键帧。
                // 兜底场景：回落瞬间关键帧在中继上发送失败（异常被单帧 catch 吞掉、
                // 差分器基准已推进），画面静止后永远 dirty=0 → 控制端永久 0fps。
                if (_routeFallbackAt != 0 && forceKeyframe != true)
                {
                    if (now - _routeFallbackAt > 15000)
                    {
                        _routeFallbackAt = 0; // 窗口关闭，解除武装
                    }
                    else if (now - Math.Max(_lastGoodSendAt, _routeFallbackAt) > 3000
                             && _fallbackKeyframesSent < 3)
                    {
                        _fallbackKeyframesSent++;
                        forceKeyframe = true;
                        AppLog.Warn($"回落保险丝触发：回落 {_fallbackKeyframesSent} 次后仍无画面，第 {_fallbackKeyframesSent} 次补发关键帧（走中继）");
                    }
                }

                // v1.2.60 UDP 丢块自愈：处理 repair 队列里到期的块（静态桌面也能跑——
                // 这正是它存在的意义：P2P 抖动丢的补丁块，退避重发补洞）。
                // 放在闸门之前：repair 是小额兜底流量（单次 ≤48 块），不能被限流饿死。
                var repairDue = DequeueDueRepairs(now, _source.Width, _source.Height,
                    out var repairAttempts, out var repairExhausted);
                if (repairExhausted)
                {
                    // 重发 3 次后块仍缺 → 链路在持续抖，repair 自己也在丢。
                    // 升级关键帧：走中继可靠 TCP 全量覆盖，洞必然补上（关键帧发送
                    // 失败已有 v1.2.59 的重排队机制兜底）。
                    forceKeyframe = true;
                    _repairQueue.Clear();
                    AppLog.Warn($"丢块自愈升级：repair 重发 {RepairMaxAttempts} 轮仍缺块，转关键帧全量覆盖（走中继）");
                }
                else if (repairDue.Count > 0 && !forceKeyframe)
                {
                    try
                    {
                        var (rp, rb, rFailed) = await SendFrameStreamingAsync(session, repairDue, keyframe: false, ct,
                                blocksPerPacket: 4)
                            .ConfigureAwait(false);
                        if (rp > 0)
                        {
                            SentFrames++;
                            SentBytes += rb;
                            _lastFrameSentAt = now;
                            _lastGoodSendAt = now;
                            AppLog.Debug($"丢块自愈：重发 {repairDue.Count} 块 / {rp} 包 / {rb}B");
                        }
                        // v1.2.69：重发失败的块回队再试（内部已不抛发送异常，失败走返回值）
                        foreach (var r in rFailed)
                            EnqueueRepair(r, now + (RepairBaseDelayMs << repairAttempts), repairAttempts);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        AppLog.Debug("丢块自愈重发失败（忽略）：" + ex.Message);
                        // 重发失败把块推回队列，按退避序列下一档再试（attempts 沿用）
                        foreach (var r in repairDue)
                            EnqueueRepair(r, now + (RepairBaseDelayMs << repairAttempts), repairAttempts);
                    }
                }

                var interval = _lastFrameStatic ? fastFrameIntervalMs : frameIntervalMs;
                if (interactive) interval = Math.Min(interval, WakeIntervalMs);
                if (forced) interval = 0;

                var due = now - lastFrameAt >= interval;
                if (!due && !forceKeyframe) continue;

                // 拥塞控制闸门（v1.2.50，v1.2.52 调整）：UDP 直连时按令牌桶预算发帧。
                // 预算不足就跳过本 tick——不采集不差分，块基准不推进，下一 tick 内容
                // 变化仍会被检出，所以限流不会丢块/黑块。关键帧绕过闸门：它强制走
                // 中继（可靠通道），且路由切换后的画布重建不能被限流拖住。
                //
                // v1.2.52 两个改动：
                //   1. 闸门放在 lastFrameAt 推进**之前**：被拒时下一 tick（8ms 后）
                //      立即重试，不再白等一个完整帧间隔；
                //   2. 用户正在操作（interactive）且距上次成功发送超过 60ms 时，
                //      反馈帧走交互旁路（有限透支）——画面限流不能把操作反馈饿死，
                //      那是「鼠标点了没反应、不跟手」的直接原因。
                if (!forceKeyframe)
                {
                    // 预支量 = max(8KB, 上一帧实际字节)，封顶 128KB：路由切换后
                    // _lastFrameBytes 可能残留整屏关键帧的大小，把预算预支成负数
                    // 会让切换后的常规帧长时间发不出去。
                    var budget = Math.Max(8 * 1024, Math.Min(_lastFrameBytes, 128 * 1024));
                    if (!session.TryConsumeMediaBudget(budget))
                    {
                        if (!(interactive && now - _lastFrameSentAt > 60 &&
                              session.TryConsumeInteractiveMedia(budget)))
                        {
                            continue;
                        }
                    }
                }

                lastFrameAt = now;
                if (forced) Volatile.Write(ref _forceFrame, false);

                if (!_source.Capture(needsPixels: true))
                {
                    _lastCaptureOk = false;
                    // 锁屏 / 会话切换时采集会短暂失败，连续失败才重建采集源。
                    // v1.2.66：阈值 30 → 12（约 3 秒）。分辨率切换这类拓扑变化
                    // 必须完整重建采集源，30 次（6~12 秒）的冻结太久了；
                    // 重建本身成本只有几百毫秒，失败也只是再循环一轮，无害。
                    if (++consecutiveErrors >= 12)
                    {
                        consecutiveErrors = 0;
                        ResetSource();
                    }
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                _lastCaptureOk = true;
                consecutiveErrors = 0;

                var sw = Stopwatch.StartNew();
                var dirty = _differ.Diff(_source.Pixels, _source.Width, _source.Height, forceKeyframe);
                _lastDirtyCount = dirty.Count;

                _lastFrameStatic = dirty.Count == 0;

                if (dirty.Count == 0)
                {
                    forceKeyframe = false;
                    continue;
                }

                // 本帧是不是关键帧（全量重传帧），必须在重置标志前捕获：
                // 关键帧的所有包都强制走中继（可靠 TCP），见 SendFrameStreamingAsync。
                var keyframe = forceKeyframe;
                forceKeyframe = false;
                isKeyframeTick = keyframe;

                // 会话可能刚好在这一帧编码期间被对端关闭（_session 被 Stop() 置空）。
                // session 在闸门处已取出并判空，这里直接用。

                // 流式编码 + 发送（v1.2.49）：每装满一个包立刻发出去，不等整帧编完。
                // 旧实现（BuildPackets）要把首帧全量的 ~1000 个块全部 JPEG 编码完
                // 才开始发送，「正在等待对方画面」要多熬好几秒。
                //
                // v1.2.65（参考 RustDesk）：v1.2.64 曾把高动态帧整帧改走中继可靠 TCP
                // 治「拖动一块块消失」，但 TCP 严格 FIFO——控制端回传的鼠标/键盘帧
                // 全部排在几十 KB 媒体帧后面，队头阻塞让输入延迟暴涨。
                // RustDesk 的做法是视频走不可靠通道 + 输入走小包立即发。现在恢复
                // 增量块一律走 UDP，洪泛问题改用「发送节奏」解决：大包之间让出
                // 2ms，一帧几十个包摊在几十毫秒里到达，接收端重组循环跟得上，
                // 不再因瞬时洪泛丢分片。输入帧继续走可靠通道且体积小，几乎零排队。
                var (packetCount, sentBytes, failedBlocks) =
                    await SendFrameStreamingAsync(session, dirty, keyframe, ct)
                        .ConfigureAwait(false);
                if (packetCount == 0 && failedBlocks.Count == 0)
                {
                    AppLog.Debug($"画面诊断：脏块 {dirty.Count} 个，但编码输出 0 包（尺寸 {_source.Width}×{_source.Height}）");
                    continue;
                }

                if (SentFrames == 0 && packetCount > 0)
                {
                    AppLog.Info($"首帧已发送：{_source.Width}×{_source.Height}，"
                                + $"{packetCount} 包 / {sentBytes} 字节，编码+发送 {sw.Elapsed.TotalMilliseconds:0.0}ms");
                }

                if (packetCount > 0) SentFrames++;
                SentBytes += sentBytes;
                _lastFrameBytes = sentBytes;
                _lastFrameSentAt = now;
                _lastGoodSendAt = now;
                LastEncodeMs = sw.Elapsed.TotalMilliseconds;

                // v1.2.69：凡是「基准已推进但未送达」的块（编码失败、发送失败），统计留痕。
                // 差分器在 Diff 时就推进了哈希基准，任何在发送环节被静默丢弃的块，
                // 若不进 repair 自愈队列，静态桌面上永远不会再发（内容不变 → 永远不脏
                // → 画布永久缺一块）——这正是「窗口一块块消失」的另一个缺口。
                if (failedBlocks.Count > 0)
                    Interlocked.Add(ref _blocksDroppedBySend, failedBlocks.Count);

                if (keyframe)
                {
                    // 关键帧已全量覆盖画布：清空 repair 队列（旧块基准已无效）。
                    // 关键帧自己的失败块在 Clear 之后登记，不能被误删。
                    _repairQueue.Clear();
                    if (failedBlocks.Count > 0) EnqueueRepairs(failedBlocks, now);
                }
                else
                {
                    // v1.2.59：登记本帧全部脏块（含失败块，重复登记无害），1.5s/3s 后
                    // 盲重发——UDP 丢块、发送失败、编码失败统一走这一条自愈通道。
                    EnqueueRepairs(dirty, now);
                }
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

                // v1.2.59：关键帧发送失败必须重试。差分器基准已推进（Diff 先于发送），
                // 画面静止后永远 dirty=0，不重试就是「P2P 回落中继瞬间永久 0fps」
                // 的根因之一（中继 WS 在 P2P 活跃期间可能已半死，SendAsync 抛异常）。
                // 节流 500ms：中继彻底断开时避免每 8ms 做一次全量编码打爆 CPU。
                if (isKeyframeTick && Environment.TickCount64 - _lastKeyframeFailAt >= 500)
                {
                    _lastKeyframeFailAt = Environment.TickCount64;
                    Volatile.Write(ref _keyframeRequested, 1);
                    AppLog.Warn("关键帧发送失败：已重新排队全量重传（下一 tick 重试）");
                }

                if (consecutiveErrors >= 12)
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
    /// 发一条光标消息（控制帧，59 字节级）。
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
            // 系统光标已被隐藏时（v1.2.53），GetCursorInfo 拿到的是透明光标——
            // 直接编码会让控制端收到全透明图标、精灵消失。
            // v1.2.55：用替换**之前**预编码好的箭头 PNG（活体句柄路径，与历史渲染
            // 完全一致）。v1.2.53 曾改用 CopyIcon 副本，WPF 的 HIcon 转换把副本的
            // AND 掩码平面画成箭头下方一条黑线（现场截图实锤）。
            icon = HostCursorSuppressor.Active && HostCursorSuppressor.ArrowIconPng is { Length: > 8 }
                ? HostCursorSuppressor.ArrowIconPng
                : GdiScreenSource.EncodeIconPng(c.Handle);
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
            // v1.2.66：成功路径也要留痕。旧实现成功时完全静默，只有「DXGI 采集目标」
            // 日志反复出现而看不到任何失败记录，排查"采集源为什么每 10 秒重开一次"
            // 时完全无迹可寻。
            AppLog.Info("连续采集失败：重建采集源");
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
    /// 流式编码 + 发送一帧（v1.2.49）。
    ///
    /// 旧实现（BuildPackets）先把整帧所有脏块 JPEG 编码完、攒成一个 List 再发送：
    /// 首帧全量在 2560×1600@64px 下约 1000 个块，被控端 CPU（2 核）上要编码好几秒，
    /// 期间一个字节都发不出去——「正在等待对方画面」的大部分时间就耗在这里。
    /// 现在改为边编码边发：每装满一个不超过 MaxPacketBytes 的 MediaPacket 就立刻
    /// 发送。脏块从大到小排序，所以最先发出的包恰好包含画面主体，
    /// 控制端能更早看到第一屏。
    ///
    /// <paramref name="keyframe"/>：本帧是否关键帧（全量重传帧）。关键帧的**所有**
    /// 包强制走中继（可靠 TCP，reliable: true）：UDP 上 60KB 帧会被切成约 50 个
    /// 分片，路由切换瞬间丢任一分片整帧作废，控制端就留下大片持续黑块——
    /// 静止区域的块基准已推进，没有内容变化就永远不会再发。
    ///
    /// 关键：绝不丢块。早期版本在整包超过 200KB 时丢弃最大块并 break，
    /// 但 BlockDiffer 的 hash 已经更新，被丢的块永远不会再重发，导致永久花屏；
    /// 现在按 MaxPacketBytes 连续装箱，所有块都发得出去。
    /// 返回（发出的包数，发出的字节数）。
    /// </summary>
    private async Task<(int Packets, long Bytes, List<BlockDiffer.DirtyRect> FailedBlocks)> SendFrameStreamingAsync(
        RemoteSession session, List<BlockDiffer.DirtyRect> dirty, bool keyframe, CancellationToken ct,
        int blocksPerPacket = int.MaxValue, bool? reliable = null)
    {
        // reliable 未指定时维持历史行为：只有关键帧走可靠通道。
        // v1.2.64 起高动态帧（拖动窗口等）由调用方判定后显式传 true。
        var rel = reliable ?? keyframe;

        var frameW = (ushort)Math.Min(ushort.MaxValue, _source.Width);
        var frameH = (ushort)Math.Min(ushort.MaxValue, _source.Height);
        var stride = _source.Width * 4;

        // v1.2.69：发送环节失败（编码失败 / 包发送失败）的块。差分器基准已在 Diff 时
        // 推进，这些块若不返回给调用方登记 repair 自愈，静态桌面上就永久缺失。
        var failedBlocks = new List<BlockDiffer.DirtyRect>();

        // 从大到小排：大块先编码先发，控制端能更早看到画面主体
        dirty.Sort((a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));

        var packet = NewPacket(frameW, frameH);
        var packets = 0;
        long bytes = 0;
        // v1.2.67 字节令牌桶：累计发送字节，每满 8KB 让出 1ms。8KB/ms ≈ 8MB/s 上限，
        // 远高于画面流量（~1MB/s），但能把「一帧几十个包挤在几毫秒内发出」的瞬时
        // 洪峰摊平——Wi-Fi AP 和接收端内核缓冲对微突发最敏感，洪峰正是成批丢包
        // 的直接来源。旧规则「只对 >8KB 的包睡 2ms」在 4KB 小包模式下形同虚设。
        long pacedBytes = 0;

        // v1.2.69：单包发送。失败不再抛出（旧实现一抛，整帧剩余块全部丢失且不进
        // repair——SendMediaAsync 内部已含「UDP 失败回落中继」的兜底，走到这里的
        // 异常意味着两条通道都失败了）。返回 false 由调用方把包里的块登记自愈。
        async Task<bool> SendPacketAsync(MediaPacket p)
        {
            try
            {
                await session.SendMediaAsync(p, ct, reliable: rel).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return false; }
            catch (Exception) { return false; }
        }

        foreach (var rect in dirty)
        {
            var jpeg = EncodeBlock(rect, stride);
            if (jpeg is null)
            {
                // v1.2.69：编码失败不再静默丢弃——旧实现 continue 后该块基准已推进，
                // 永远不会再发，画布上就是一块永久缺失。
                failedBlocks.Add(rect);
                continue;
            }

            var block = new MediaBlock
            {
                X = (ushort)rect.X,
                Y = (ushort)rect.Y,
                Width = (ushort)rect.Width,
                Height = (ushort)rect.Height,
                Quality = (byte)_quality,
                Jpeg = jpeg,
            };

            // 按单包上限装箱；装不下就立刻封口发送当前包、另起一包（流式）。
            // 单块块头开销 13 字节（MediaPacket 编码格式）。
            // blocksPerPacket（v1.2.63）：repair 重发用小包——巨包碎成几十个 IP 分片，
            // 丢一片整包作废，重发包自己再丢、风暴永不收敛；小包让部分重发必然到达。
            if (packet.Blocks.Count > 0 &&
                (packet.EstimatedSize + 13 + block.Jpeg.Length > MediaPacket.MaxPacketBytes
                 || packet.Blocks.Count >= blocksPerPacket))
            {
                if (await SendPacketAsync(packet).ConfigureAwait(false))
                {
                    packets++;
                    bytes += packet.EstimatedSize;

                    // v1.2.67：字节令牌桶节奏（见 pacedBytes 注释）。关键帧走中继 TCP
                    // 可靠通道，不需要 pace。
                    if (!rel)
                    {
                        pacedBytes += packet.EstimatedSize;
                        if (pacedBytes >= 8 * 1024 && packets < 512)
                        {
                            await Task.Delay(1, ct).ConfigureAwait(false);
                            pacedBytes = 0;
                        }
                    }
                }
                else
                {
                    foreach (var b in packet.Blocks)
                        failedBlocks.Add(new BlockDiffer.DirtyRect(b.X, b.Y, b.Width, b.Height));
                }

                packet = NewPacket(frameW, frameH);
            }

            packet.Blocks.Add(block);
        }

        if (packet.Blocks.Count > 0)
        {
            if (await SendPacketAsync(packet).ConfigureAwait(false))
            {
                packets++;
                bytes += packet.EstimatedSize;
            }
            else
            {
                foreach (var b in packet.Blocks)
                    failedBlocks.Add(new BlockDiffer.DirtyRect(b.X, b.Y, b.Width, b.Height));
            }
        }

        return (packets, bytes, failedBlocks);
    }

    private static MediaPacket NewPacket(ushort frameW, ushort frameH) =>
        new()
        {
            TimestampMs = (uint)Environment.TickCount64,
            FrameWidth = frameW,
            FrameHeight = frameH,
        };

    // ===================== v1.2.59 UDP 丢块自愈（repair 队列） =====================

    /// <summary>登记一批刚发出的脏块：1.5s 后首次重发。仅画面循环线程调用。</summary>
    private void EnqueueRepairs(List<BlockDiffer.DirtyRect> rects, long now)
    {
        // 先清过期，再登记；总量超上限时丢最旧的（兜底重发不值得无限膨胀）
        _repairQueue.RemoveAll(e => e.DueAt <= now);
        if (_repairQueue.Count >= RepairQueueCap) return;

        var room = RepairQueueCap - _repairQueue.Count;
        foreach (var r in rects)
        {
            if (room <= 0) break;
            _repairQueue.Add((r, now + RepairBaseDelayMs, 0));
            room--;
        }
    }

    /// <summary>单块登记（重发失败后延迟重试用，attempts 沿用当前轮次）。</summary>
    private void EnqueueRepair(BlockDiffer.DirtyRect rect, long dueAt, int attempts)
    {
        if (_repairQueue.Count >= RepairQueueCap) _repairQueue.RemoveAt(0);
        _repairQueue.Add((rect, dueAt, attempts));
    }

    /// <summary>
    /// 取出到期的 repair 块（最多 <see cref="RepairMaxBlocksPerPass"/> 个，其余推迟）。
    /// 出参 <paramref name="attempts"/> 是这批重发后的轮次（重发失败再入队时沿用，
    /// 保证退避序列与升级判断连续）；<paramref name="exhausted"/> 为 true 表示有块
    /// 已重发满 <see cref="RepairMaxAttempts"/> 轮仍缺，调用方应转关键帧全量覆盖。
    /// 分辨率变化后越界的块直接丢弃——内容基准已随关键帧重建，旧坐标无意义。
    /// </summary>
    private List<BlockDiffer.DirtyRect> DequeueDueRepairs(
        long now, int frameW, int frameH, out int attempts, out bool exhausted)
    {
        attempts = 0;
        exhausted = false;
        if (_repairQueue.Count == 0) return _emptyRepair;
        var due = new List<BlockDiffer.DirtyRect>();
        var keep = new List<(BlockDiffer.DirtyRect, long, int)>();
        foreach (var (rect, dueAt, oldAttempts) in _repairQueue)
        {
            if (dueAt > now) { keep.Add((rect, dueAt, oldAttempts)); continue; }
            var next = oldAttempts + 1;
            if (next >= RepairMaxAttempts) { exhausted = true; continue; }
            if (rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > frameW || rect.Y + rect.Height > frameH)
                continue; // 越界丢弃
            if (due.Count < RepairMaxBlocksPerPass)
            {
                due.Add(rect);
                attempts = next;
            }
            else keep.Add((rect, now + 400, oldAttempts)); // 本轮装不下，稍后再发
        }
        _repairQueue.Clear();
        _repairQueue.AddRange(keep);
        return due;
    }

    private static readonly List<BlockDiffer.DirtyRect> _emptyRepair = new();

    /// <summary>
    /// 编码单个脏块。必须留在同步方法里：ReadOnlySpan（ref struct）不能在
    /// async 方法里存活，所以每次都重新取 <see cref="IScreenSource.Pixels"/>——
    /// 它只是同一采集缓冲上的视图，本帧内两次调用等价。
    /// stride 必须用裁剪数组自己的（每行 rect.Width*4 字节），传全屏 stride 会让
    /// BitmapSource.Create 判定缓冲区不足抛异常——对端一直等画面的元凶之一。
    /// </summary>
    private byte[]? EncodeBlock(BlockDiffer.DirtyRect rect, int stride)
    {
        var crop = BlockDiffer.Crop(_source.Pixels, stride, rect.X, rect.Y, rect.Width, rect.Height);
        return EncodeJpeg(crop, rect.Width, rect.Height, rect.Width * 4);
    }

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
        _session = null;

        if (_timerPeriodSet)
        {
            _timerPeriodSet = false;
            try { NativeTimeEndPeriod(1); } catch { /* 降级路径：恢复失败也不影响关会话 */ }
        }

        // 会话结束恢复被控端系统光标（与 Start 中的隐藏配对；异常退出由下次启动 RecoverIfNeeded 兜底）
        HostCursorSuppressor.Stop();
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

