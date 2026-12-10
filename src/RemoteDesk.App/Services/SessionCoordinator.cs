using System.IO;
using RemoteDesk.App.Media;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Services;

/// <summary>连接进度。UI 用它来更新那一行状态文案，不要做弹窗。</summary>
public enum ConnectPhase
{
    Idle,
    RequestingTicket,
    ConnectingRelay,
    Handshaking,
    Established,
    Failed,
}

public sealed class ConnectProgressEventArgs : EventArgs
{
    public required ConnectPhase Phase { get; init; }
    public string Message { get; init; } = "";
    public Exception? Error { get; init; }
}

/// <summary>
/// 会话编排：把「拿票 → 建中继 → 握手 → 交出去」串起来，并保证失败路径干净。
///
/// 两端的差异只有 SessionOptions，其余完全一致；所以控制端与被控端共用一个协调器，
/// 避免出现「被控端能连、控制端不能连」这类只在单侧复现的问题。
/// </summary>
public sealed class SessionCoordinator : IAsyncDisposable
{
    private readonly CertificateTrust _trust;
    private RelayClient? _relay;
    private RemoteSession? _session;
    private ScreenPipeline? _pipeline;
    private PunchCoordinator? _punch;

    /// <summary>被控端端口映射服务：把访客转来的连接接到本机白名单端口（v1.2.46）。</summary>
    private PortForwardHost? _portForwardHost;

    /// <summary>画面管线代号：新会话开始时递增，旧管线的重试循环据此自行退出。</summary>
    private int _pipelineGeneration;

    // 输入诊断计数（v1.2.47）：现场区分「输入没到 / 没注入 / 注入慢」。
    private long _inputFrames;
    private long _inputMoves;
    private long _inputKeys;

    /// <summary>本会话是否由本应用关闭了物理显示器（结束时必须恢复，否则用户面对黑屏）。</summary>
    private bool _privacyScreenActive;

    /// <summary>被控端「输入为什么被拦截」看门狗的取消源，会话结束即停。</summary>
    private CancellationTokenSource? _inputNoticeCts;

    public RemoteSession? Session => _session;
    public RelayClient? Relay => _relay;

    /// <summary>P2P 打洞状态（UI 显示"画面通道：P2P/中继"）。</summary>
    public string PunchStatus => _punch?.Status ?? "未启用";
    public event Action<string>? PunchStatusChanged;

    /// <summary>被控端的画面管线。guest 侧为 null。</summary>
    public ScreenPipeline? Pipeline => _pipeline;

    /// <summary>
    /// 被控端换画质档。档位决定块大小与 JPEG 质量，改完必须重建差分器
    /// （旧差分器的块尺寸已经不对了，继续用会把画面切成错位的小块），
    /// 所以这里是「关掉重建」而不是「改个字段」。
    /// </summary>
    /// <summary>
    /// 管线「关旧建新」的串行闸门（v1.2.63）：画质切换、虚拟屏配置、自愈重建可能来自
    /// 不同线程（UI / 接收线程的 Task.Run / 管线自振），并发执行会交叉 Dispose/Start
    /// 两代管线。信号量把换代变成严格的先后关系。
    /// </summary>
    private static readonly SemaphoreSlim PipelineSwapGate = new(1, 1);

    public void RestartPipeline(int quality, int maxFps)
    {
        PipelineSwapGate.Wait();
        try
        {
            var session = _session;
            Interlocked.Increment(ref _pipelineGeneration);
            _pipeline?.Dispose();
            _pipeline = null;

            if (session is null) return;

            var next = BuildPipeline(quality, maxFps);
            if (!next.Open())
            {
                // 显示模式切换 / 拓扑重配的余波会让第一次打开采集源失败（DXGI 报设备移除等）：
                // 等一拍重试一次。两次都失败就保持无管线，等待 OwnerRestartRequested
                // 自愈或下次画质/配置变更再触发，不在这里无限打转。
                Thread.Sleep(600);
                next.Dispose();
                next = BuildPipeline(quality, maxFps);
                if (!next.Open())
                {
                    AppLog.Warn("画面管线重建失败（两次打开采集源均未成功），等待下次触发");
                    next.Dispose();
                    return;
                }
            }

            // v1.2.58：管线自愈重建（虚拟屏锁定丢失）挂钩——用当前设置的原参数重建，
            // 与画质切换共用 RestartPipeline 的关旧建新路径。
            next.OwnerRestartRequested = _ => RestartPipeline(Settings.Current.Quality, Settings.Current.MaxFps);

            next.Start(session);
            _pipeline = next;
        }
        finally
        {
            PipelineSwapGate.Release();
        }
    }

    /// <summary>
    /// 按当前设置构建画面管线。虚拟屏开启且系统有虚拟显示器时，采集锁定到那块虚拟屏——
    /// 这是「物理显示器关闭也能看见」的关键：采集源不再依赖物理屏是否在输出。
    /// 画质切换（RestartPipeline）与首次建连走同一入口，切换画质不会丢掉虚拟屏。
    /// </summary>
    private static ScreenPipeline BuildPipeline(int quality, int maxFps)
    {
        if (Settings.Current.VirtualDisplay)
        {
            var vd = VirtualDisplayService.FindVirtual();
            if (vd is not null)
            {
                // v1.2.59：按设置应用虚拟屏分辨率 / DPI 缩放（幂等，重复应用无害）。
                // 在锁定采集矩形之前做——分辨率变了矩形必须跟着新值走。
                var s = Settings.Current;
                if (s.VirtualDisplayWidth > 0 && s.VirtualDisplayHeight > 0
                    && (s.VirtualDisplayWidth != vd.Width || s.VirtualDisplayHeight != vd.Height))
                {
                    VirtualDisplayService.ApplyResolution(vd.DeviceName, s.VirtualDisplayWidth, s.VirtualDisplayHeight);
                    vd = VirtualDisplayService.FindVirtual() ?? vd; // 重读实际生效的矩形
                }
                if (s.VirtualDisplayScale > 0)
                {
                    VirtualDisplayService.ApplyDpiScale(vd.DeviceName, s.VirtualDisplayScale);
                }

                AppLog.Info($"虚拟屏采集：{vd.DeviceString} {vd.Width}×{vd.Height} @({vd.X},{vd.Y})");
                return new ScreenPipeline(quality, maxFps, vd.X, vd.Y, vd.Width, vd.Height);
            }
            AppLog.Warn("虚拟屏已开启但未检测到虚拟显示器，回退物理屏采集（请先安装 IDD 虚拟显示器驱动）");
        }
        return new ScreenPipeline(quality, maxFps);
    }

    public event Action<ConnectProgressEventArgs>? Progress;

    /// <summary>
    /// 当前活跃的被控端协调器（v1.2.59）：设置页改虚拟屏分辨率/缩放时触达它
    /// 即时重建管线。HostLoopAsync 建连时登记、会话结束时清空；无活跃会话为
    /// null——设置改动等下次建连生效（与毛玻璃开关同一哲学）。
    /// </summary>
    internal static SessionCoordinator? CurrentHostInstance;
    internal bool HasActiveHostSession => _session is { State: SessionState.Active };

    public SessionCoordinator(CertificateTrust trust) => _trust = trust;

    private void Report(ConnectPhase phase, string message, Exception? error = null)
        => Progress?.Invoke(new ConnectProgressEventArgs { Phase = phase, Message = message, Error = error });

    /// <summary>
    /// 建立一条到 <paramref name="target"/> 的会话（本机是控制端）。
    ///
    /// 失败路径必须彻底清理：v1.2.45 及以前这里是「一条直线」，握手等待一超时
    /// （<see cref="Task.WaitAsync(TimeSpan)"/> 抛 TimeoutException）就直接冒到 UI，
    /// 已经建好的中继 WS 与 RemoteSession 谁都没释放。用户第二次点连接时，
    /// 上一轮的房间/连接还占着，表现为「第二次连接必定超时」。现在所有失败都走
    /// 同一个 finally 式清理，并把超时翻译成能指导用户的中文文案。
    /// </summary>
    public async Task<RemoteSession> ConnectAsync(ConnectTarget target, CancellationToken ct = default)
    {
        try
        {
            // 拿票 + 建中继：这一段的失败分两类——「过几秒自己就好」的瞬时错误
            //（房间刚拆/重建窗口的 relay_rejected；frp 隧道闪断、DNS 抖动的
            // network_error，v1.2.49 纳入）和确定性失败（密码错/设备离线等）。
            // 只有瞬时错误重试，判定收在 ConnectRetryPolicy（有单测）里；
            // 每轮都重新取票，因为票据只有 120 秒有效期，且被拒绝的票不能复用。
            RelayTicketResponse ticket;
            for (var attempt = 1; ; attempt++)
            {
                Report(ConnectPhase.RequestingTicket,
                    attempt == 1 ? "正在请求中继票据" : $"正在重新请求中继票据（第 {attempt} 次）");
                ticket = await AppServices.Linker.TicketAsGuestAsync(target, ct).ConfigureAwait(false);

                Report(ConnectPhase.ConnectingRelay, "正在连接中继");
                _relay = new RelayClient(_trust, _ => Task.FromResult(ticket));
                try
                {
                    await _relay.ConnectAsync(ct).ConfigureAwait(false);
                    break;
                }
                catch (ApiException ex) when (ConnectRetryPolicy.ShouldRetry(ex.Code, attempt)
                                              && !ct.IsCancellationRequested)
                {
                    AppLog.Info($"{(ex.Code == "network_error" ? "服务端网络错误" : "中继拒绝建连")}"
                                + $"（第 {attempt} 次），{1200 * attempt} 毫秒后重试");
                    await _relay.DisposeAsync().ConfigureAwait(false);
                    _relay = null;
                    await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt), ct).ConfigureAwait(false);
                }
            }

            var session = new RemoteSession(_relay, new SessionOptions
            {
                IsHost = false,
                Identity = AppServices.Identity,
                ExpectedHostSignPub = target.HostSignPub,
                GrantToken = target.GrantToken,
                LocalCapabilities = Capability.Screen | Capability.Clipboard | Capability.PortForward |
                                    (target.AllowTerminal ? Capability.Terminal : Capability.None) |
                                    (target.AllowFile ? Capability.Files : Capability.None),
            });
            // guest 侧先 Attach 再 Start：中继在进房瞬间就可能推 peer.present
            session.Attach();
            HookDiagnostics(session, "guest");
            // 先挂到字段上：后面任何一步失败，CleanupAsync 都能释放它。
            // 旧实现只在握手成功后才赋值，失败时这条 session 的接收泵永远活着。
            _session = session;

            // 主机不在房间时，guest 会在 RunGuestAsync 里等 peer.present。
            // 12 秒是「对方刚断开、房间还在恢复」的合理等待；再长只是干等。
            Report(ConnectPhase.Handshaking, "正在与被控端建立加密通道");
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Established += () => done.TrySetResult(true);
            session.Failed += e => done.TrySetResult(false);

            _ = session.StartAsync(ct);

            bool ok;
            try
            {
                ok = await done.Task.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ApiException(0, "handshake_timeout",
                    $"等待被控端响应超时（{target.HostName} 没有回应）。"
                    + "对方可能正在重新就绪或不在线：等几秒再试一次通常就好。");
            }

            if (!ok || session.State != SessionState.Active)
            {
                throw new ApiException(0, "handshake_failed",
                    "握手失败：对方不在线，或刚断开还在恢复（等几秒再试一次通常就好）");
            }

            Report(ConnectPhase.Established, "已连接");
            StartPunch(session, ticket.Room, "guest", target.GrantToken ?? "");
            return session;
        }
        catch
        {
            // 任何失败（含上面翻译过的超时）都先把这一轮的中继/会话/打洞拆干净，
            // 否则第二次连接会撞上「上一轮还没释放」的房间与端口。
            await CleanupAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>握手成功后在后台尝试 P2P 打洞；失败自动回落中继，不影响主链路。</summary>
    private void StartPunch(RemoteSession session, string room, string role, string grantToken = "")
    {
        if (string.IsNullOrWhiteSpace(room)) return;
        _punch?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
        _punch = new PunchCoordinator(session, room, role, grantToken);
        _punch.StatusChanged += s => PunchStatusChanged?.Invoke(s);
        _punch.Start();
    }

    /// <summary>
    /// 被控端：开一个房间并等待访客。返回后会一直挂着，直到会话结束或取消。
    ///
    /// 房间生命周期 = 本连接生命周期，所以 host 掉线后必须重连一次才能再被连接。
    /// 这里用「重连循环」把这个复杂度收在内部，对上层表现为「始终保持可被连接」。
    /// </summary>
    public async Task HostLoopAsync(
        Func<RelayClient, SessionOptions, RemoteSession> sessionFactory,
        Action<RemoteSession> onSessionCreated,
        CancellationToken ct)
    {
        // v1.2.59：登记为当前活跃的被控端协调器（设置页触达它即时应用虚拟屏设置）
        CurrentHostInstance = this;
        var backoff = TimeSpan.FromSeconds(2);
        // 「中继拒绝建连」在房间刚拆/另一个实例还占着房间时会连续出现。
        // 前者几秒内就能恢复，不该按 30 秒指数退避慢慢爬起来；
        // 后者持续存在，快速重试 5 次后仍失败就交回慢退避，避免打爆服务端。
        var quickRelayRetries = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                Report(ConnectPhase.ConnectingRelay, "正在等待连接");
                var ticket = await AppServices.Linker.TicketAsHostAsync(ct).ConfigureAwait(false);
                // 用局部变量贯穿本轮会话：字段 _relay 可能被 DisposeAsync/CleanupAsync
                // 并发置 null（退出登录时二者会同时发生），直接读字段会 NRE。
                var relay = new RelayClient(_trust, _ => Task.FromResult(ticket));
                _relay = relay;
                await relay.ConnectAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) { await relay.DisposeAsync().ConfigureAwait(false); return; }
                backoff = TimeSpan.FromSeconds(2);
                quickRelayRetries = 0;

                // 可信设备判定与票据核销需要访问服务端，必须异步预取；
                // 放在 SessionOptions 里是因为它们要参与握手期的同步调用。
                var trusted = await AppServices.Linker.BuildTrustedKeyPredicateAsync(ct).ConfigureAwait(false);
                var linker = AppServices.Linker;

                var session = sessionFactory(relay, new SessionOptions
                {
                    IsHost = true,
                    Identity = AppServices.Identity,
                    IsTrustedDeviceKey = trusted,
                    ConsumeGrant = token => linker.ConsumeGrantAsync(token, ct),
                    LocalCapabilities = Capability.Screen | Capability.Clipboard |
                                        (Settings.Current.AllowTerminal ? Capability.Terminal : Capability.None) |
                                        (Settings.Current.AllowFile ? Capability.Files : Capability.None) |
                                        (Settings.Current.AllowPortForward ? Capability.PortForward : Capability.None),
                });

                session.Attach();
                HookDiagnostics(session, "host");
                onSessionCreated(session);

                // 端口映射：每条新会话重新建一个，旧会话的连接不能跨会话复用。
                _portForwardHost?.Dispose();
                _portForwardHost = new PortForwardHost(session);

                // P2P 通道切入/回落都强制下一帧全量重传（v1.2.41）：
                // 切换瞬间差分器基准与控制端画布脱节，不补一帧全量就是永久花屏。
                // 单向链路回落中继时尤其关键——控制端缺失的可能是一大片块。
                session.UdpRouteChanged += active =>
                {
                    AppLog.Info(active
                        ? "媒体切入 P2P 直连：下一帧全量重传"
                        : "P2P 断开回落中继：下一帧全量重传");
                    try { _pipeline?.RequestKeyframe(active); }
                    catch { /* 全量重传是自愈增强项，失败不影响回落 */ }
                };

                // 被控端核心职责：把控制端发来的输入事件注入本机。
                // 此前 InputReceived 无人订阅，症状是「能看画面但鼠标键盘都动不了」。
                // 对方把自己设为"仅观看"时不注入——这是被控端侧的权限兜底。
                session.InputReceived += ev =>
                {
                    if (session.PeerIsViewer) return;
                    try { InputSink.Apply(ev); }
                    catch (Exception ex) { AppLog.Debug("输入注入失败：" + ex.Message); }

                    // v1.2.47 诊断：输入是「能收到但延迟大」还是「根本没到/没注入」。
                    // 每 50 帧打一行，带注入目标坐标与光标回报计数，现场对一次日志就能定位。
                    var moves = InputEventKind.MouseMove == ev.Kind ? Interlocked.Increment(ref _inputMoves) : 0;
                    var keys = ev.Kind is InputEventKind.KeyDown or InputEventKind.KeyUp
                        ? Interlocked.Increment(ref _inputKeys) : 0;
                    var total = Interlocked.Increment(ref _inputFrames);
                    if (total % 50 == 0)
                    {
                        AppLog.Debug($"输入统计：帧={total} 移动={_inputMoves} 按键={_inputKeys} "
                                     + $"注入移动={InputSink.InjectedMoves} 光标回报={_pipeline?.SentCursorMessages}");
                    }
                    if (moves is > 0 and <= 5)
                    {
                        AppLog.Debug($"注入移动#{moves} 归一化=({ev.X},{ev.Y}) 本机={InputSink.LastInjectedPositionText()}");
                    }
                    if (keys is > 0 and <= 5)
                    {
                        // 键盘排障锚点：按键是否到达被控端、VK 是多少（控制端 IME 拦截时这里会是 0 增长）
                        AppLog.Debug($"注入按键#{keys} kind={ev.Kind} vk={ev.VirtualKey}");
                    }

                    // 输入一进来就叫醒画面管线：不用再等下一个帧间隔才抓屏。
                    // 本地光标预测让箭头零延迟，但悬停高亮/按钮反馈还要等帧——
                    // 这一唤醒把"操控慢半拍"补齐。注意放在 Apply 之后：先让注入生效，
                    // 再抓帧才看得到变化。
                    //
                    // v1.2.55：只有鼠标按钮/滚轮强制立即出帧（点击反馈是离散、低频的）。
                    // 键盘不再强制——打字每秒 10~20 个 KeyDown+KeyUp，每个都 interval=0
                    // 强制抓屏编码，画面管线直接被按键风暴打爆（"打字导致鼠标和画面全卡"）。
                    // 按键引发的画面变化（输入法候选窗、编辑内容）由响应模式在 8ms 间隔内
                    // 捕捉，体感无差别。
                    var discrete = ev.Kind is InputEventKind.MouseButtonDown or InputEventKind.MouseButtonUp
                        or InputEventKind.MouseWheel;
                    try { _pipeline?.WakeForInput(discrete); }
                    catch { /* 唤醒是增强项，失败也不影响输入注入 */ }
                };
                // 纠偏线：控制端每 500ms 报一次它本地真实按着的鼠标键，
                // 本机只抬起"自己按着、对方说没按"的那些。拖拽卡死/按键粘住全靠它兜底。
                session.MouseStateReceived += mask =>
                {
                    if (session.PeerIsViewer) return;
                    try { InputSink.ReconcileButtons(mask); }
                    catch (Exception ex) { AppLog.Debug("鼠标状态纠偏失败：" + ex.Message); }
                };

                // 光标同步：控制端停手、结束本地预测前请求一帧当前精确位置（v1.2.46）。
                // 只置标志，由光标线程在下一拍回报——不在这里碰发送与图标编码。
                session.CursorQueryRequested += () =>
                {
                    try { _pipeline?.ForceCursorSync(); }
                    catch (Exception ex) { AppLog.Debug("光标同步请求处理失败：" + ex.Message); }
                };

                // 虚拟屏配置下发（v1.2.60，v1.2.63 重写）：控制端「控制」菜单里改分辨率/缩放。
                //
                // 必须离开会话接收线程：ChangeDisplaySettingsEx + DPI 变更 + 管线重建会阻塞
                // 数秒，同步执行会把鼠标/键盘帧全部堵在接收循环里——「切虚拟屏时鼠标卡死」
                // 的根源。移到线程池后，接收循环照常吞吐输入帧。
                //
                // 等「系统真正完成重配」用轮询（最多 1.2s、每 120ms 查一次实际矩形），
                // 不再固定 sleep 800ms——模式切换完成早了就提前继续，配置下发更快。
                session.VdConfigReceived += (w, h, scale) =>
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var s = Settings.Current;
                            if (w > 0 && h > 0) { s.VirtualDisplayWidth = w; s.VirtualDisplayHeight = h; }
                            if (scale > 0) s.VirtualDisplayScale = scale;
                            s.Save();
                            AppLog.Info($"收到虚拟屏配置：{w}×{h} 缩放 {scale}%（0=跟随），重建画面管线");

                            if (s.VirtualDisplay && VirtualDisplayService.FindVirtual() is { } vd)
                            {
                                // 先应用目标分辨率/缩放（两者都幂等：已是目标值就跳过，不触发
                                // 无谓的桌面重排——重排本身就会让被控端桌面卡顿一两秒）
                                if (w > 0 && h > 0)
                                    VirtualDisplayService.ApplyResolution(vd.DeviceName, s.VirtualDisplayWidth, s.VirtualDisplayHeight);
                                if (scale > 0)
                                    VirtualDisplayService.ApplyDpiScale(vd.DeviceName, s.VirtualDisplayScale);

                                // 轮询等系统完成显示拓扑重配（FindVirtual 的矩形到位即算完成）；
                                // 纯缩放变更没有矩形可观察，固定短等 400ms 即可
                                if (w > 0 && h > 0)
                                {
                                    var deadline = Environment.TickCount64 + 1200;
                                    while (Environment.TickCount64 < deadline)
                                    {
                                        await Task.Delay(120).ConfigureAwait(false);
                                        var now = VirtualDisplayService.FindVirtual();
                                        if (now is null) break; // 显示器暂时消失（重配中）：别空转，交给重建兜底
                                        if (now.Width == w && now.Height == h) break;
                                    }
                                }
                                else
                                {
                                    await Task.Delay(400).ConfigureAwait(false);
                                }
                            }

                            RestartPipeline(s.Quality, s.MaxFps);
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn("虚拟屏配置处理失败：" + ex.Message);
                        }
                    });
                };

                // 延迟探测：控制端发 ping，这里原 token 回 pong。走与画面相同的路由（P2P 优先），
                // 控制端量到的就是「鼠标 → 画面」这条链路的真实往返延迟。
                session.LatencyProbeReceived += (pong, token) =>
                {
                    if (pong) return;
                    _ = Task.Run(async () =>
                    {
                        try { await session.SendCursorAsync(ControlCodec.LatencyProbe(true, token)).ConfigureAwait(false); }
                        catch { /* 探测帧丢了无所谓，下一秒还有 */ }
                    });
                };

                // 输入诊断：控制端点"对着远端点一下"时，把本机**真实**按着的键报回去。
                // 这条线是给"拖不动"这类问题定性的：能区分"根本没收到按下"和"抬起丢了"。
                var probeCts = new CancellationTokenSource();
                session.InputProbeRequested += on =>
                {
                    try { probeCts.Cancel(); } catch (ObjectDisposedException) { }
                    if (!on) { AppLog.Info("输入诊断：已关闭"); return; }
                    AppLog.Info("输入诊断：已开启（每 200ms 回报本机按键状态）");
                    probeCts = new CancellationTokenSource();
                    var token = probeCts.Token;
                    _ = Task.Run(async () =>
                    {
                        byte last = 0xFF;
                        while (!token.IsCancellationRequested && session.State == SessionState.Active)
                        {
                            try
                            {
                                var mask = InputSink.HeldButtonMask();
                                if (mask != last)
                                {
                                    last = mask;
                                    await session.SendControlAsync(ControlCodec.MouseState(mask), token)
                                        .ConfigureAwait(false);
                                    AppLog.Info($"输入诊断：本机按键状态回报 {mask}");
                                }
                                await Task.Delay(200, token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) { break; }
                            catch (Exception ex)
                            {
                                AppLog.Debug("输入诊断回报失败：" + ex.Message);
                                break;
                            }
                        }
                    }, token);
                };

                AppLog.Info("已启用本机输入注入（鼠标/键盘可操控）" + (InputSink.IsElevated ? "（管理员权限）" : "（普通权限）"));

                // 看门狗：每 2 秒看一次「注入为什么不生效」，状态变了就告诉控制端。
                // 持续被拦截时每 10 秒重发一次——控制端的提示会自动淡出，
                // 用户过一会儿再回来试，仍然要能看到原因，而不是以为程序坏了。
                var noticeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var noticeToken = noticeCts.Token;
                var lastCode = ControlCodec.HostNoticeReason.Ok;
                var lastReason = "";
                var lastSentAt = 0L;
                var toldPeer = false;      // 是否已告诉控制端「现在被拦截」
                _ = Task.Run(async () =>
                {
                    while (!noticeToken.IsCancellationRequested && session.State == SessionState.Active)
                    {
                        byte code = ControlCodec.HostNoticeReason.Ok;
                        string reason = "";
                        try { reason = InputSink.BlockReason(out code) ?? ""; }
                        catch (Exception ex) { AppLog.Debug("输入环境检查失败：" + ex.Message); }

                        var now = Environment.TickCount64;
                        if (code != lastCode || reason != lastReason)
                        {
                            var wasBlocked = lastCode != ControlCodec.HostNoticeReason.Ok;
                            (lastCode, lastReason) = (code, reason);

                            if (code == ControlCodec.HostNoticeReason.Ok)
                            {
                                if (wasBlocked) AppLog.Info("输入注入环境已恢复正常");
                                // 只在之前报过问题时才发「恢复」——刚连上就发一条是噪音
                                if (!toldPeer) { lastSentAt = now; goto Wait; }
                                toldPeer = false;
                            }
                            else
                            {
                                AppLog.Warn("输入注入被拦截：" + reason);
                                toldPeer = true;
                            }
                            lastSentAt = now;
                        }
                        else if (code == ControlCodec.HostNoticeReason.Ok || now - lastSentAt < 10000)
                        {
                            goto Wait;
                        }
                        else
                        {
                            lastSentAt = now;
                        }

                        try
                        {
                            await session.SendControlAsync(ControlCodec.HostNotice(code, reason), noticeToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { break; }
                        catch (Exception ex) { AppLog.Debug("输入状态通知发送失败：" + ex.Message); }

                    Wait:
                        try { await Task.Delay(2000, noticeToken).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }, noticeToken);
                _inputNoticeCts?.Cancel();
                _inputNoticeCts = noticeCts;

                // 握手成功后才开始编码：之前在编码等于把预览画面发给空气，
                // 而且首帧必然是全屏，白跑一次十几毫秒的编码
                session.Established += () =>
                {
                    // 每次新会话开始，都把系统里残留的「按着」状态清干净。
                    // 账本里的（ReleaseAll）和账本外的（RecoverRealState，直接问系统）都要清：
                    // 上一轮会话若在拖动中途断开、或 Down 晚于 Up 到达，系统会一直认为左键按着，
                    // 重连后整个桌面都在「拖拽中」，点什么都没反应。
                    InputSink.ReleaseAll();
                    try { InputSink.RecoverRealState(); }
                    catch (Exception ex) { AppLog.Debug("残留按键清理失败：" + ex.Message); }

                    // 画面管线放进独立方法：采集可能在锁屏/会话切换瞬间打开失败，
                    // 旧实现在这里失败一次就「本次会话无画面」，用户看到 HUD 0fps 直到重连。
                    // 现在会持续重试到会话结束，并在成功时开启隐私屏与打洞。
                    _ = StartHostPipelineAsync(session, ticket.Room);
                };

                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.ClosedByPeer += _ => ended.TrySetResult();
                session.Failed += _ => ended.TrySetResult();
                relay.Closed += _ => ended.TrySetResult();

                _ = session.StartAsync(ct);
                Report(ConnectPhase.Established, "本机可被连接");

                await Task.WhenAny(ended.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);

                // 一次会话结束就整间房拆掉，服务端的房间也就随之释放。
                // 不拆的话访客下次会被挂到「上一个 host 已经死掉」的房间里，
                // 表现为「连上了但画面永远不动」——比连不上更难排查。
                // 会话结束抬起本端注入过的所有按键/鼠标按钮，防止"Ctrl 卡住"。
                _inputNoticeCts?.Cancel();
                InputSink.ReleaseAll();

                // 隐私屏必须恢复：否则用户回到电脑前面对黑屏，只能长按电源键。
                if (_privacyScreenActive)
                {
                    VirtualDisplayService.TurnOnDisplays();
                    _privacyScreenActive = false;
                }

                // 管线必须在这里释放：它绑在即将销毁的 session 上，
                // 留着会一直空转（每帧抓屏 + 编码 + 往已关闭的中继发送），
                // 并且让下一轮 Established 误以为「已经有管线了」。
                Interlocked.Increment(ref _pipelineGeneration);
                _pipeline?.Dispose();
                _pipeline = null;

                if (_punch is not null) { await _punch.DisposeAsync().ConfigureAwait(false); _punch = null; }
                _portForwardHost?.Dispose();
                _portForwardHost = null;
                await session.DisposeAsync().ConfigureAwait(false);
                await relay.DisposeAsync().ConfigureAwait(false);
                if (_session == session) _session = null;
                if (ReferenceEquals(_relay, relay)) _relay = null;

                if (ct.IsCancellationRequested) return;
                Report(ConnectPhase.ConnectingRelay, "会话已结束，正在重新就绪");

                // 等 1.2 秒再重连，而不是 400ms：服务端要靠 WebSocket 的 close 帧
                // 才知道 host 走了、才能把房间删掉。抢在它前面重连会被 4409 拒绝，
                // 而这段时间里访客连进来会挂到一间「host 已死」的房间里，握手必然超时。
                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                var relayRejected = ex is ApiException { Code: "relay_rejected" };
                AppLog.Warn("被控端建连失败，稍后重试", ex);
                Report(ConnectPhase.Failed, ex is ApiException ae ? ae.FriendlyMessage : "无法就绪：" + ex.Message, ex);
                await CleanupAsync().ConfigureAwait(false);

                // 中继拒绝建连：房间可能还在旧连接的回收窗口里。
                // 先用短间隔快速重试（1.2s/2s/3s），超过 5 次再退回指数退避——
                // 旧实现从 2s 起步翻倍到 30s，用户遇到一次「第二次连不上」要等半分钟才恢复。
                TimeSpan wait;
                if (relayRejected && quickRelayRetries < 5)
                {
                    quickRelayRetries++;
                    wait = TimeSpan.FromMilliseconds(600 + 600 * quickRelayRetries);
                }
                else
                {
                    quickRelayRetries = 0;
                    wait = backoff;
                }

                try { await Task.Delay(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (!relayRejected || quickRelayRetries >= 5)
                    backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 1.7));
            }
        }

        // 循环退出（取消/停止被控）：解除登记，设置页恢复「下次建连生效」
        if (CurrentHostInstance == this) CurrentHostInstance = null;
    }

    /// <summary>
    /// 被控端在本轮会话里启动画面管线：采集失败会重试，直到成功或会话结束。
    ///
    /// 为什么必须重试：锁屏 / UAC 安全桌面 / 显示器切换的瞬间，Desktop Duplication 与
    /// GDI 都可能打不开。旧实现失败一次就放弃，用户在 HUD 上看到的就是 0fps、0KB/s，
    /// 而会话本身又是「已连接」——除了重连没有任何提示。采集一旦恢复，这里会自己接上，
    /// 同时补 GDPR 的隐私屏（先有虚拟屏输出再关物理屏）。
    /// </summary>
    private async Task StartHostPipelineAsync(RemoteSession session, string room)
    {
        // 换代：上一轮会话的管线/重试循环不能在这一轮里再抢采集源（DXGI 一个 output
        // 只允许一个 Duplication，两个管线会互相把对方打成 ACCESS_LOST）。
        var generation = Interlocked.Increment(ref _pipelineGeneration);

        _pipeline?.Dispose();
        _pipeline = null;

        // v1.2.66：拓扑调整前置。旧顺序「先启动管线 → 再设主屏/关物理屏」会让刚
        // 打开的 DXGI 立刻 ACCESS_LOST，触发 30 连败冻结 + 静默重开循环（实测
        // 一次会话 3 分钟内重开 10 次，每次伴随全量帧、黑块与数秒画面冻结——
        // 用户看到的就是"拖动卡、块消失、首帧久"）。现在先把虚拟屏设为主屏、
        // 关闭物理屏，等拓扑稳定后再打开采集源，DXGI 一次打开即稳定。
        // 空窗说明：关物理屏到管线出画面的约 1 秒内，远端停在「等待画面」页
        // （管线尚未启动，本来就没出过画面，不会出现黑屏闪烁）。
        var topologySettled = false;
        if (Settings.Current.VirtualDisplay && Settings.Current.PrivacyScreen
            && VirtualDisplayService.FindVirtual() is { } vd)
        {
            VirtualDisplayService.SetPrimary(vd.DeviceName);
            VirtualDisplayService.TurnOffDisplays();
            _privacyScreenActive = true;
            topologySettled = true;
            try { await Task.Delay(900).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (session.State != SessionState.Active) return;
            if (generation != Volatile.Read(ref _pipelineGeneration)) return;
        }

        var wait = TimeSpan.FromSeconds(1.2);
        for (var attempt = 1; attempt <= 40; attempt++)
        {
            if (session.State != SessionState.Active) return;
            if (generation != Volatile.Read(ref _pipelineGeneration)) return;

            var pipeline = BuildPipeline(Settings.Current.Quality, Settings.Current.MaxFps);
            if (pipeline.Open())
            {
                if (generation != Volatile.Read(ref _pipelineGeneration) || session.State != SessionState.Active)
                {
                    pipeline.Dispose();
                    return;
                }
                pipeline.Start(session);
                _pipeline = pipeline;

                // v1.2.58：管线自愈重建（虚拟屏锁定丢失）挂钩。
                pipeline.OwnerRestartRequested = _ => RestartPipeline(Settings.Current.Quality, Settings.Current.MaxFps);

                AppLog.Info($"画面管线已启动（第 {attempt} 次尝试）"
                            + (topologySettled ? "（拓扑已提前稳定，隐私屏已生效）" : ""));

                StartPunch(session, room, "host");
                StartFrameWatchdog(session, pipeline);
                return;
            }

            pipeline.Dispose();
            AppLog.Warn($"画面采集打开失败（第 {attempt} 次尝试），{wait.TotalSeconds:0.#}s 后重试：可能处于锁屏或安全桌面");
            try { await Task.Delay(wait).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            wait = TimeSpan.FromSeconds(Math.Min(6, wait.TotalSeconds * 1.35));
        }

        AppLog.Error("画面采集连续 40 次打开失败，本次会话无画面（请检查显示驱动/虚拟屏设置）");
    }

    /// <summary>
    /// 0fps 看门狗：会话已连接但管线 8 秒没发出任何帧时，请求一次全量重传并记录诊断。
    /// 这类问题现场只表现为 HUD 上的 0fps，日志里没有任何异常——必须主动留痕。
    /// </summary>
    private static void StartFrameWatchdog(RemoteSession session, ScreenPipeline pipeline)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                for (var round = 1; round <= 6; round++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                    if (session.State != SessionState.Active) return;

                    if (pipeline.SentFrames == 0)
                    {
                        AppLog.Warn($"画面看门狗：会话已连接 {round * 8}s 但没有发出任何帧，请求全量重传");
                        pipeline.RequestKeyframe();
                    }
                    else
                    {
                        return; // 已经有帧了，看门狗使命结束
                    }
                }
            }
            catch { /* 看门狗是诊断增强项，失败不影响会话 */ }
        });
    }

    private async Task CleanupAsync()
    {
        Interlocked.Increment(ref _pipelineGeneration);
        _pipeline?.Dispose();
        _pipeline = null;

        _portForwardHost?.Dispose();
        _portForwardHost = null;

        if (_punch is not null) { try { await _punch.DisposeAsync().ConfigureAwait(false); } catch { } _punch = null; }
        if (_session is not null) { try { await _session.DisposeAsync().ConfigureAwait(false); } catch { } }
        if (_relay is not null) { try { await _relay.DisposeAsync().ConfigureAwait(false); } catch { } }
        _session = null;
        _relay = null;
    }

    private static void HookDiagnostics(RemoteSession session, string side)
    {
        session.Trace += m => AppLog.Debug($"[{side}] {m}");
        session.Failed += e =>
        {
            AppLog.Warn($"[{side}] 会话失败：{e.Message}", e.Exception);
        };
        session.ClosedByPeer += reason =>
        {
            AppLog.Info($"[{side}] 对端关闭：{reason}");
            // 会话结束时把本机残留的按键抬起：控制端可能正是在"按着拖动"的时候断的。
            // 只在 host 侧做——guest 上没有注入过输入，ReleaseAll 也无害但没必要。
            if (side == "host") InputSink.ReleaseAll();
        };
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync().ConfigureAwait(false);
    }
}

/// <summary>画质档位到编码参数的映射。</summary>
public static class QualityProfile
{
    public sealed record Profile(int BlockSize, int JpegQuality, int Fps);

    public static Profile Of(int quality, int maxFps) => quality switch
    {
        0 => new Profile(192, 45, Math.Min(maxFps, 20)),   // 流畅：块更大、质量更低
        2 => new Profile(96, 82, Math.Min(maxFps, 30)),    // 高清
        3 => new Profile(64, 95, Math.Min(maxFps, 60)),    // 超清（4K）：块最小、JPEG 最高、允许 60fps
        _ => new Profile(128, 65, Math.Min(maxFps, 30)),   // 均衡
    };

    /// <summary>最高画质档位（HUD 循环与协议校验共用）。</summary>
    public const int MaxQuality = 3;
}


