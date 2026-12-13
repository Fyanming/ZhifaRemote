using System.Security.Cryptography;
using System.Threading.Channels;
using RemoteDesk.Core.Crypto;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Relay;

namespace RemoteDesk.Core.Session;

public enum SessionState
{
    Idle,
    Handshaking,
    Active,
    Closed,
    Failed,
}

public sealed class SessionFailedEventArgs : EventArgs
{
    public required string Message { get; init; }
    public Exception? Exception { get; init; }
}

/// <summary>
/// 一个远程会话：握手 → 协商 → 收发。
///
/// 通道分工（这是整个架构里最重要的一个决定）：
///   - 屏幕画面与鼠标/键盘输入走同一条通道：P2P 可用时都走 UDP，低延迟且两端
///     体验一致；UDP 不可用时一起回落中继 TCP。输入里的状态切换事件
///     （按键/按钮 down/up）在 UDP 上冗余双发，接收端按帧 seq 去重，避免「卡键」。
///   - 终端/文件/剪贴板/能力协商等控制消息仍走中继 TCP：量小且要求可靠有序。
/// 所有通道用同一个 sessionId 关联。
/// </summary>
public sealed class RemoteSession : IAsyncDisposable
{
    private readonly RelayClient _relay;
    private readonly SessionOptions _options;
    private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    private readonly ECDiffieHellman _ephemeral;
    private readonly byte[] _ephemeralPub;
    private readonly byte[] _nonce;

    /// <summary>
    /// 会话 id。两端必须先对齐再派生密钥，否则 HKDF 的 info 不同、密钥不同，
    /// 会表现为「握手一直卡住」而且日志上完全看不出原因。
    /// 规则：先说话的一方用随机 id，后说话的一方（收到非 0 的 id）直接采用它。
    /// </summary>
    private uint _sessionId;

    /// <summary>派生密钥时实际使用的会话 id（业务帧的帧头必须与它一致）。</summary>
    private uint _cryptoSessionId;

    private bool _sessionEstablished;

    private SessionCrypto? _crypto;
    private uint _seq;
    private Task? _pump;
    private bool _attached;

    /// <summary>
    /// 输入帧 seq 去重窗口。冗余双发/双通道回落会让同一 seq 到达多次，
    /// 这里记住最近见过的 seq，重复的丢弃。用环形数组 + HashSet，内存恒定。
    /// </summary>
    private readonly uint[] _seenInputSeqs = new uint[256];
    private readonly HashSet<uint> _seenInputSeqSet = new();
    private int _seenInputSeqCursor;

    private bool TryMarkInputSeq(uint seq)
    {
        lock (_seenInputSeqSet)
        {
            if (!_seenInputSeqSet.Add(seq)) return false;
            // 环形覆盖：窗口满时淘汰最老的一个
            var slot = _seenInputSeqs[_seenInputSeqCursor];
            if (slot != 0) _seenInputSeqSet.Remove(slot);
            _seenInputSeqs[_seenInputSeqCursor] = seq;
            _seenInputSeqCursor = (_seenInputSeqCursor + 1) % _seenInputSeqs.Length;
            return true;
        }
    }

    /// <summary>
    /// 可选的 P2P UDP 数据通道。为 null 表示纯中继；非 null 时屏幕与鼠标/键盘输入
    /// 优先走它，未在 Active 状态则自动回落中继。终端/文件/剪贴板等仍走中继。
    /// </summary>
    private IUdpDataChannel? _udp;

    /// <summary>本帧经由哪条通道发出（诊断/UI 显示用）。</summary>
    public string MediaRoute => _udp is { IsActive: true } ? "P2P" : "中继";

    /// <summary>当前 P2P 媒体对端地址（诊断 0fps/单向链路用）。</summary>
    public string? MediaPeerEndpoint => _udp?.RemoteEndpoint;
    public event Action<string>? MediaRouteChanged;

    /// <summary>
    /// UDP 媒体通道激活状态变化（true=切入 P2P 直连，false=回落中继）。
    /// 切换瞬间差分器的块基准与对端画布必然脱节——被控端订阅它强制下一帧全量重传，
    /// 否则切换瞬间（或单向链路期间）丢掉的块永远补不上，控制端永久花屏。
    /// </summary>
    public event Action<bool>? UdpRouteChanged;

    /// <summary>
    /// 会话自身的生命周期令牌，DisposeAsync 时取消。
    /// 用来中断「还没等到对端就先被释放」时悬挂在 ReadAsync 上的握手等待 ——
    /// 不能只靠 20 秒超时兜底，那样释放后仍会留一个任务挂到超时才醒。
    /// </summary>
    private readonly CancellationTokenSource _lifetime = new();

    public SessionState State { get; private set; } = SessionState.Idle;
    public uint SessionId => _sessionEstablished ? _cryptoSessionId : _sessionId;
    public bool IsHost => _options.IsHost;
    public byte[]? PeerSignPub { get; private set; }
    public Capability PeerCapabilities { get; private set; }
    public bool PeerIsViewer { get; private set; }

    /// <summary>对端身份已通过验签/授权，可以信任地显示「已连接」。</summary>
    public event Action? Established;
    public event Action<SessionState>? StateChanged;
    public event Action<SessionFailedEventArgs>? Failed;
    public event Action<MediaPacket>? MediaReceived;

    /// <summary>终端通道数据（streamId 区分会话）。载荷为 TerminalCodec 定义的子类型 + 数据。</summary>
    public event Action<ushort, byte[]>? TerminalReceived;

    /// <summary>文件通道数据（streamId 区分传输实例）。</summary>
    public event Action<ushort, byte[]>? FileReceived;

    /// <summary>
    /// 端口映射数据（streamId = 一条映射连接，v1.2.46）。
    /// 控制端与被控端共用这一个事件：Open/OpenOk/Data/Close 由两端各自的转发服务处理。
    /// </summary>
    public event Action<ushort, PortForwardMessage>? PortForwardReceived;
    public event Action<InputEvent>? InputReceived;
    public event Action<Capability>? CapabilitiesReceived;
    public event Action<bool>? ViewerModeChanged;

    /// <summary>控制端报告的本地鼠标按键位掩码（0x17）。被控端据此纠偏粘滞的按键。</summary>
    public event Action<byte>? MouseStateReceived;

    /// <summary>
    /// 被控端报告「现在为什么操控不了」（0x1B）：reason 见 ControlCodec.HostNoticeReason，
    /// text 为可直接展示的说明。控制端用它替代用户的盲目重连。
    /// </summary>
    public event Action<byte, string>? HostNoticeReceived;

    /// <summary>
    /// 收到被控端的光标消息（独立控制帧，走本机合成）。
    /// 参数依次是屏幕坐标 x/y、宽、高、可见性、可选图标 PNG。
    /// </summary>
    public event Action<ControlCodec.CursorFrame>? CursorReceived;

    /// <summary>对端要求开启/关闭输入诊断（0x18）。被控端响应。</summary>
    public event Action<bool>? InputProbeRequested;

    /// <summary>
    /// 收到虚拟屏配置（0x1D，v1.2.60）。只在被控端（host）侧订阅：参数依次是
    /// 目标宽、高（0=跟随当前）与 DPI 缩放百分比（0=跟随当前）。处理方应写入
    /// 本地设置并对活跃会话即时重建画面管线。
    /// </summary>
    public event Action<int, int, int>? VdConfigReceived;

    /// <summary>
    /// 收到控制端的光标同步请求（0x1C，v1.2.46）：被控端应立刻回一帧当前光标位置。
    /// 只在 host 侧订阅；用 SendCursorAsync 回报，走与光标相同的低延迟路由。
    /// </summary>
    public event Action? CursorQueryRequested;

    /// <summary>
    /// 最近一帧光标消息的发送序号。光标帧可能走 UDP（无序、可丢），
    /// 迟到的旧帧如果被直接应用，会把已经画到新位置的光标拉回去——
    /// 这正是「乱跳」的一种来源。这里只接受序号递增的光标帧。
    /// </summary>
    private uint _lastCursorSeq;

    /// <summary>诊断计数：收到/因乱序丢弃的光标帧（0fps、光标不跟手排查用）。</summary>
    public long CursorFramesReceived;

    /// <summary>已应用的最新光标帧 seq（控制端判断“回包是否晚于本次查询”用）。</summary>
    public uint LastCursorSeq => Volatile.Read(ref _lastCursorSeq);

    /// <summary>已发送的最大帧 seq（控制端用它界定“查询前 / 查询后”）。</summary>
    public uint LastSentSeq => Volatile.Read(ref _seq);
    public long CursorFramesDropped;
    /// <summary>收到延迟探测：isPong=true 是回包（配对 token），false 是对端的 ping（需原 token 回 pong）。</summary>
    public event Action<bool, ulong>? LatencyProbeReceived;

    public event Action<string>? ClosedByPeer;

    /// <summary>协议级诊断输出（不入正式日志，联调与「握手卡住」类问题用）。</summary>
    public event Action<string>? Trace;

    public RemoteSession(RelayClient relay, SessionOptions options)
    {
        _relay = relay;
        _options = options;
        _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        _ephemeralPub = EcPointCodec.Export(_ephemeral);
        _nonce = RandomNumberGenerator.GetBytes(Handshake.NonceSize);
        _sessionId = options.SessionId ?? (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    }

    /// <summary>
    /// 两端的会话 id 必须一致，否则 HKDF 的 info 不同、密钥不同，表现为「握手永远卡住」。
    ///
    /// 谁跟随谁：由 host 决定。host 的 hello 是在 host 已在房间、guest 还不在的时候发出的，
    /// guest 收到时立刻改名跟随；host 收到 guest 的 hello 时，**验签通过之后**才跟随 ——
    /// 因为 guest 的 hello 是先发的，它不可能知道 host 的 id。
    /// 绝不能直接采用帧头里的 id 就认：那是未经认证的字段，任何人都能填。
    /// </summary>
    private void AdoptSessionId(uint peerSessionId)
    {
        lock (_sessionGate) _sessionId = peerSessionId;
    }

    private readonly object _sessionGate = new();

    private static uint NextSessionId()
    {
        uint id;
        do { id = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue); } while (id == 0);
        return id;
    }

    private void SetState(SessionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>
    /// 开始处理入站帧。构造后立刻调用，不要等到 StartAsync。
    ///
    /// 原因：中继是「先进房间的先说话」。访客一进房间就可能把 hello 发过来了，
    /// 如果此时 host 还没 Attach，BinaryReceived 没有订阅者，那条 hello 直接丢失，
    /// 然后双方各自等到 20 秒超时。所以 Attach 必须与建连完成同步，
    /// 而不是等到用户点「接受」/握手开始时。
    /// </summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _relay.BinaryReceived += OnBinary;
        _relay.PeerLeft += OnPeerLeft;
        _pump = Task.Run(PumpAsync);
        _linkLoop = Task.Run(() => LinkKeepAliveLoopAsync(_lifetime.Token));
        // 订阅之前到达的帧（建连瞬间的对端 hello 就属于这一类）在这里补发
        _relay.FlushPendingBinary();
    }

    /// <summary>链路存活看门狗（v1.2.51）：任何入站字节都刷新时刻，超时判死。</summary>
    private readonly LinkWatchdog _link = new(Environment.TickCount64);
    private Task? _linkLoop;
    private const int LinkKeepAliveIntervalMs = 10_000;
    private const long LinkStaleTimeoutMs = 35_000;

    /// <summary>
    /// 会话层双向心跳 + 假死判死（v1.2.51）。每 10 秒经中继发一帧会话 KeepAlive
    ///（服务端按普通数据帧转发，对端 HandleFrame 直接忽略，但入站时刻被刷新）；
    /// 若 35 秒没收到任何入站字节，判定链路死亡并触发 Failed——把「TCP 半开、
    /// 数据进黑洞」的假死会话转成明确的错误提示，而不是让控制端永远等待画面。
    /// 发送失败只记 Trace 不判死：打洞成功时中继断了也能继续跑媒体，不应误杀。
    /// </summary>
    private async Task LinkKeepAliveLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(LinkKeepAliveIntervalMs));
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
            }
            catch (OperationCanceledException) { break; }

            try
            {
                if (State != SessionState.Active || !_sessionEstablished) continue;
                if (_link.IsStale(Environment.TickCount64, LinkStaleTimeoutMs))
                {
                    FailLink("链路无响应超过 35 秒：服务器中继或对端连接已中断，请重新连接");
                    return;
                }
                await _relay.SendAsync(
                    FrameCodec.BuildKeepAlive(_cryptoSessionId, _crypto), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Trace?.Invoke($"会话心跳发送失败（忽略，等待看门狗判死）：{ex.Message}");
            }
        }
    }

    private void FailLink(string message)
    {
        SetState(SessionState.Failed);
        Failed?.Invoke(new SessionFailedEventArgs { Message = message });
    }

    /// <summary>
    /// 对端离开了中继房间。
    ///
    /// 这个事件必须订阅，否则会出现「第一次能连、第二次握手失败」：
    /// guest 如果是异常退出（进程被杀、断网、窗口被强关来不及发 Bye），
    /// 被控端永远收不到 ClosedByPeer，这条会话就一直「活着」、房间一直被占着。
    /// 下一个访客连进来时，握手还在用上一个访客的加密状态，必然对不上。
    ///
    /// 被控端收到即结束本次会话，交给 HostLoop 拆房重连。
    /// 控制端不在这里处理：host 掉线时中继会直接关闭 guest 的连接，由 relay.Closed 兜底。
    /// </summary>
    private void OnPeerLeft(string peerId)
    {
        if (!_options.IsHost) return;
        if (State is SessionState.Closed or SessionState.Failed) return;
        Trace?.Invoke($"对端离开房间（{peerId}），结束本次会话");
        ClosedByPeer?.Invoke("对方已断开");
    }

    private void OnBinary(byte[] data)
    {
        RelayFrameCount++;
        Interlocked.Increment(ref _relayFrames);
        _inbound.Writer.TryWrite(data);
    }

    /// <summary>
    /// 挂接 P2P 媒体通道。可在会话 Active 后随时调用（打洞是异步的，可能晚于握手完成）。
    /// UDP 收到的帧与中继帧格式完全一致（都是加密整帧），因此直接喂回同一个 inbox，
    /// 复用 HandleFrame 的解密与解析逻辑——两条通道共用一套协议处理，不会有分叉。
    /// </summary>
    public void AttachUdpChannel(IUdpDataChannel udp)
    {
        _udp = udp;
        udp.FrameReceived += OnUdpFrame;
        udp.StateChanged += active =>
        {
            MediaRouteChanged?.Invoke(MediaRoute);
            UdpRouteChanged?.Invoke(active);
        };
        // RTT 采样 → MediaPacer（v1.2.50 拥塞控制）。非 UdpHoleChannel 的实现没有探测循环，
        // 此时 pacer 收不到样本、速率停在初始值，仍然比「完全不设防」好。
        if (udp is UdpHoleChannel hole) hole.RttMeasured += OnUdpRttSample;
        MediaRouteChanged?.Invoke(MediaRoute);
    }

    /// <summary>UDP 媒体通道的发送预算（v1.2.50 拥塞控制），见 <see cref="MediaPacer"/>。</summary>
    private readonly MediaPacer _pacer = new();

    /// <summary>喂入 UDP 路径的 RTT 样本（由 UdpHoleChannel 的探测循环驱动）。</summary>
    public void OnUdpRttSample(double rttMs) => _pacer.OnRttSample(rttMs, Environment.TickCount64);

    /// <summary>当前媒体发送速率与 RTT（诊断用）。</summary>
    public (long RateBytesPerSec, double RttMs, double BaseRttMs) MediaPacerState
    {
        get { var (last, @base) = _pacer.Rtt; return (_pacer.RateBytesPerSec, last, @base); }
    }

    /// <summary>
    /// 画面管线发帧前取发送预算（v1.2.50）。只在「UDP 稳定激活」时限速：
    /// 中继走 WebSocket/TCP，自带拥塞控制，直接放行。
    /// 返回 false 表示预算不足，管线应跳过本帧——不采集、不差分，块基准不推进，
    /// 下一 tick 内容变化仍会被检出，所以跳帧不会产生黑块。
    /// </summary>
    public bool TryConsumeMediaBudget(long bytes)
        => _udp is not { IsStableActive: true } || _pacer.TryConsume(bytes, Environment.TickCount64);

    /// <summary>
    /// 交互反馈帧专用预算（v1.2.52）：允许有限透支（见 MediaPacer.TryConsumeInteractive）。
    /// 用户正在操作时的画面反馈帧优先于常规帧率——「点了没反应」比画面慢一帧糟糕得多。
    /// </summary>
    public bool TryConsumeInteractiveMedia(long bytes)
        => _udp is not { IsStableActive: true } || _pacer.TryConsumeInteractive(bytes, Environment.TickCount64);

    private void OnUdpFrame(byte[] frame)
    {
        UdpFrameCount++;
        Interlocked.Increment(ref _udpFrames);
        _inbound.Writer.TryWrite(frame);
    }

    /// <summary>诊断：经 UDP / 中继收到的原始帧数量（P2P 单向链路排查用）。</summary>
    public long UdpFrameCount;
    public long RelayFrameCount;

    /// <summary>
    /// v1.2.68：传输层诊断循环。每 5 秒经 Trace 输出一条两端链路统计——
    /// UDP/中继收到的原始帧数、重组完成/丢弃的整帧数。排查「块消失/卡顿」
    /// 时这是判定丢包发生在哪一层的决定性数据（此前两端都没有这个读数，
    /// 只能靠被控端盲重发日志间接推断，等于盲修）。
    /// </summary>
    private async Task TransportDiagnosticsLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        long lastUdp = 0, lastRelay = 0, lastDropped = 0, lastCompleted = 0;
        try
        {
            // v1.2.70：先等会话进入 Active。诊断循环在 StartAsync（Handshaking）时
            // 就被 spawn——被控端 host 在空房间等访客、控制端在握手期间，State 都
            // 不是 Active；旧实现把 State 检查放在 while 条件里，第一次求值即 false，
            // 循环一个 tick 都没跑就退出（两端都中招，诊断从未输出过）。
            while (State != SessionState.Active && !ct.IsCancellationRequested)
                await Task.Delay(1000, ct).ConfigureAwait(false);

            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (State != SessionState.Active) break;
                var udp = Interlocked.Read(ref _udpFrames);
                var relay = Interlocked.Read(ref _relayFrames);
                var udpCh = _udp;
                long dropped = 0, completed = 0;
                if (udpCh is not null) (dropped, completed) = udpCh.ReassemblyStats;
                var dUdp = udp - lastUdp; var dRelay = relay - lastRelay;
                var dDrop = dropped - lastDropped; var dDone = completed - lastCompleted;
                lastUdp = udp; lastRelay = relay; lastDropped = dropped; lastCompleted = completed;

                Trace?.Invoke($"传输诊断(5s)：UDP帧 {dUdp}(累计{udp}) 中继帧 {dRelay}(累计{relay}) " +
                              $"重组完成 {dDone}(累计{completed}) 重组丢弃 {dDrop}(累计{dropped})");
                // 同时走 Info 级：Trace 接的是 Debug 日志（受 DebugLogging 开关门控），
                // 控制端默认不开调试日志就会把诊断静音——Info 级无门控，两端必达。
                CoreLog.Info($"[传输诊断] 5s：UDP帧 {dUdp} 中继帧 {dRelay} 重组完成 {dDone} 重组丢弃 {dDrop}");
            }
        }
        catch (OperationCanceledException) { }
    }

    private long _udpFrames;
    private long _relayFrames;

    public async Task StartAsync(CancellationToken ct)
    {
        Attach();
        SetState(SessionState.Handshaking);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        // v1.2.68→69：诊断循环必须挂会话级 token（_lifetime），不能挂 linked——
        // linked 在 StartAsync 返回时就被 Dispose，诊断循环一个 tick 都跑不到。
        _ = TransportDiagnosticsLoopAsync(_lifetime.Token);

        try
        {
            // 20 秒握手超时不放在这里统一套住整段 —— host 在空房间等访客是正常状态，
            // 可能挂很久；一旦套上超时，没人连也会每 20 秒报一次「握手超时」并重建房间。
            // 改为各自进入「真正握手」后再自建超时：
            //   · host 在收到访客 hello 之后才开始计时（见 RunHostAsync）
            //   · guest 是主动发起方，发出 hello 之后才计时（见 RunGuestAsync）
            if (_options.IsHost) await RunHostAsync(linked.Token).ConfigureAwait(false);
            else await RunGuestAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            // 只有「真正握手阶段」自建的超时才会带着未取消的外层令牌走到这里。
            SetState(SessionState.Failed);
            Failed?.Invoke(new SessionFailedEventArgs { Message = "握手超时：对方没有回应，可能网络不通或版本不匹配" });
        }
        catch (OperationCanceledException)
        {
            // 外层取消（程序退出）或本会话被 Dispose：正常收尾，不算握手失败。
        }
        catch (Exception ex)
        {
            SetState(SessionState.Failed);
            Failed?.Invoke(new SessionFailedEventArgs { Message = "握手失败：" + ex.Message, Exception = ex });
        }
    }

    /// <summary>
    /// 进入真正握手后使用的 20 秒超时。链接外层令牌与会话生命周期，
    /// 因此取消程序或释放会话都能立刻中断超时等待。
    /// </summary>
    private CancellationTokenSource BeginHandshakeTimeout(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.HandshakeTimeout);
        return timeout;
    }

    /// <summary>
    /// host 先发 hello（含自身签名），随后等 guest 的 hello。
    ///
    /// 顺序很关键：中继是「guest 一到就把消息转给 host」，如果 host 在手握手前
    /// 先阻塞等待，guest 的 hello 已经躺进 inbox 了，不会丢；但反过来 host 若先
    /// 等再发，guest 可能永远收不到 ack。所以 host 的第一件事必须是「发」。
    /// </summary>
    private async Task RunHostAsync(CancellationToken ct)
    {
        // 空房间等访客：这一段可能挂很久（被控端一开机就进房间，没人连是常态），
        // 绝不能套握手超时。只受外层取消与会话释放约束。
        var hello = await WaitHelloAsync(Handshake.RoleGuest, ct).ConfigureAwait(false);

        // 访客真的来了，从这里才开始计 20 秒 —— 连上了却完不成握手才是异常。
        using var timeout = BeginHandshakeTimeout(ct);
        var hs = timeout.Token;

        Trace?.Invoke($"收到 guest hello role={hello.Role}");
        await VerifyGuestAsync(hello, hs).ConfigureAwait(false);
        Trace?.Invoke("guest 身份校验通过");
        PeerSignPub = hello.SignPub;

        // 会话 id 由 host 决定：guest 那边是「先发 hello 再听」，所以它一开始并不知道用哪个 id。
        // hello / ack 用各自的临时 id 传，ack 里带上 host 的正式 id，guest 收到后立刻切换。
        // 这样两端计算 HKDF 时用的是同一个值，也不存在「互相跟随」的死循环。
        var sid = NextSessionId();
        await SendHandshakePayloadAsync(Handshake.BuildAck(
                Handshake.RoleHost, _nonce, _ephemeralPub, SignOwnRole(Handshake.RoleHost), sid),
            hs, sessionId: sid).ConfigureAwait(false);
        Trace?.Invoke($"发出 ack，会话 id 定为 {sid:x8}");

        lock (_sessionGate) { _sessionId = sid; _cryptoSessionId = sid; }
        DeriveKeys(hello.EphPub, isHost: true, salt: _nonce, sessionId: sid);

        // 双方各发一次 finish，用 HMAC 证明派生结果一致
        var expected = Handshake.ComputeFinishHmac(_crypto!.VerifyKey, _nonce, hello.Nonce, sid);
        await SendHandshakePayloadAsync(Handshake.BuildFinish(expected), hs, sid).ConfigureAwait(false);

        var (peerFinish, _) = await WaitPhaseAsync(Handshake.PhaseFinish, hs).ConfigureAwait(false);
        var mac = Handshake.ParseFinish(peerFinish);
        if (!CryptographicOperations.FixedTimeEquals(mac, expected))
            throw new CryptographicException("密钥校验失败（finish HMAC 不匹配）");

        await ActivateAsync(hs).ConfigureAwait(false);
    }

    private async Task RunGuestAsync(CancellationToken ct)
    {
        // 先挂订阅再发 hello：中继在 guest 进房那一刻就推过 peer.present，
        // 如果先发再等，可能永远等不到下一次通知。
        var hostPresent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPresent(string _) => hostPresent.TrySetResult();
        _relay.PeerPresent += OnPresent;
        try
        {
            if (!_relay.PeerIsPresent)
            {
                Trace?.Invoke("等待 host 就位");
                await hostPresent.Task.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _relay.PeerPresent -= OnPresent;
        }

        // host 已就位，发出 hello 之后才算进入真正握手，从这里起计 20 秒。
        using var timeout = BeginHandshakeTimeout(ct);
        var hs = timeout.Token;

        await SendHelloAsync(Handshake.RoleGuest, _options.GrantToken, hs).ConfigureAwait(false);

        var (ackPayload, ackSid) = await WaitPhaseAsync(Handshake.PhaseAck, hs).ConfigureAwait(false);
        var ack = Handshake.ParseAck(ackPayload);

        // ack 里带的是 host 的临时 id 与正式会话 id：先验签（防止有人抢先回一个假 ack），
        // 验过之后才切换会话 id。
        var expectedHostPub = _options.ExpectedHostSignPub
                              ?? throw new InvalidOperationException("未提供被控端公钥，无法验证对方身份");
        using (var hostKey = EcPointCodec.ImportECDsa(Base64Url.Decode(expectedHostPub)))
        {
            if (!EcPointCodec.Verify(hostKey, Handshake.SigningData(ack.EphPub, ack.Role, ack.Nonce), ack.Signature))
                throw new CryptographicException("被控端身份验证失败：签名不匹配（可能被中间人劫持）");
        }
        if (ack.Role != Handshake.RoleHost) throw new InvalidDataException("ack 的对端角色不是 host");

        var sid = ack.SessionId != 0 ? ack.SessionId : ackSid;
        lock (_sessionGate) { _sessionId = sid; _cryptoSessionId = sid; }
        Trace?.Invoke($"采用 host 的会话 id {sid:x8}");

        DeriveKeys(ack.EphPub, isHost: false, salt: ack.Nonce, sessionId: sid);

        var (peerFinish, _) = await WaitPhaseAsync(Handshake.PhaseFinish, hs).ConfigureAwait(false);
        var mac = Handshake.ParseFinish(peerFinish);
        var expected = Handshake.ComputeFinishHmac(_crypto!.VerifyKey, ack.Nonce, _nonce, sid);
        if (!CryptographicOperations.FixedTimeEquals(mac, expected))
            throw new CryptographicException("密钥校验失败（finish HMAC 不匹配）");

        await SendHandshakePayloadAsync(Handshake.BuildFinish(expected), hs, sid).ConfigureAwait(false);
        await ActivateAsync(hs).ConfigureAwait(false);
    }

    private void DeriveKeys(byte[] peerEph, bool isHost, byte[] salt, uint sessionId)
    {
        // v1 不做 PSK：被控端只存密码哈希，无法算出与访客相同的 PSK。
        // 双方身份分别由「设备公钥验签」和「grantToken 服务端核销」保证，已足够。
        _crypto = SessionCrypto.Derive(_ephemeral, peerEph, sessionId, isHost, salt, ReadOnlySpan<byte>.Empty);
        _sessionEstablished = true;
    }

    private byte[] SignOwnRole(byte role)
        => EcPointCodec.Sign(_options.Identity.SigningKey, Handshake.SigningData(_ephemeralPub, role, _nonce));

    private async Task VerifyGuestAsync(Handshake.Hello hello, CancellationToken ct)
    {
        // 先验签名，确认对端确实持有该公钥对应的私钥
        using var guestKey = EcPointCodec.ImportECDsa(hello.SignPub);
        if (!EcPointCodec.Verify(guestKey, Handshake.SigningData(hello.EphPub, hello.Role, hello.Nonce), hello.Signature))
            throw new CryptographicException("访客身份验证失败：签名不匹配");

        if (!string.IsNullOrEmpty(hello.GrantToken))
        {
            // 跨账号：把票据交给服务端核销，服务端才是唯一可信的判据
            if (_options.ConsumeGrant is null)
                throw new InvalidOperationException("跨账号连接未配置票据核销");
            var grant = await _options.ConsumeGrant(hello.GrantToken!).ConfigureAwait(false);
            if (!grant.Ok) throw new CryptographicException("授权票据无效或已被使用");
            _grantedGuest = grant;
            return;
        }

        // 同账号：公钥必须出现在本账号的设备列表里
        if (_options.IsTrustedDeviceKey is null || !_options.IsTrustedDeviceKey(hello.SignPub))
            throw new CryptographicException("该设备不在你的账号下，且未通过设备码授权");
    }

    private GrantOutcome? _grantedGuest;
    public GrantOutcome? GrantedGuest => _grantedGuest;

    private async Task ActivateAsync(CancellationToken ct)
    {
        SetState(SessionState.Active);

        // 能力协商：告诉对端本端能做什么。被控端据此决定是否接受终端/文件请求，
        // 但真正的权限判断在服务端的 allowTerminal/allowFile 上，这里只是提示。
        await SendControlAsync(ControlCodec.Capabilities(_options.LocalCapabilities), ct).ConfigureAwait(false);
        Established?.Invoke();
    }

    private async Task PumpAsync()
    {
        await foreach (var raw in _inbound.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                HandleFrame(raw);
            }
            catch (Exception ex)
            {
                Failed?.Invoke(new SessionFailedEventArgs { Message = "处理入站帧失败：" + ex.Message, Exception = ex });
            }
        }
    }

    private void HandleFrame(byte[] raw)
    {
        // 任何入站字节都证明链路活着（v1.2.51 看门狗）——放在所有校验之前，
        // 哪怕是格式错误的帧也算「对端还在说话」。
        _link.RecordInbound(Environment.TickCount64);
        if (raw.Length < FrameHeader.Size) return;
        var probe = FrameHeader.Read(raw);
        Trace?.Invoke($"入站 {raw.Length}B type={probe.Type} sid={probe.SessionId:x8} phase={(raw.Length > FrameHeader.Size ? raw[FrameHeader.Size] : -1)}");

        // 密钥已经建立之后，sessionId 必须严格一致（它进 HKDF，不一致就解不开）。
        // 握手阶段例外：那时双方还没对齐，标识由验过签的 hello 决定，见 AlignHelloAsync。
        // KeepAlive 也豁免：中继房间层的保活帧 sid 固定为 0，与会话 id 无关
        //（v1.2.40 起被 sid 校验误丢，日志里表现为「丢弃 sid=00000000」）。
        if (_crypto is not null && _sessionEstablished
            && probe.Type != FrameType.KeepAlive
            && probe.SessionId != _cryptoSessionId)
        {
            Trace?.Invoke($"丢弃会话 id 不匹配的帧 sid={probe.SessionId:x8} 本端={_cryptoSessionId:x8}");
            return;
        }

        // 密钥建立之后，除握手外的业务帧必须是加密的。
        // 少了这一道，攻击者可以直接往中继灌明文 Control 帧伪造鼠标键盘。
        if (_crypto is not null && !probe.IsEncrypted && probe.Type is not (FrameType.Handshake or FrameType.KeepAlive))
        {
            Failed?.Invoke(new SessionFailedEventArgs { Message = "收到未加密的业务帧，已拒绝（可能被中间人注入）" });
            return;
        }

        if (!FrameCodec.TryParse(raw, _crypto, out var frame, out var error) || frame is null)
        {
            // 密钥派生完成之前收到加密帧是正常竞态，绝不能判死会话：
            //   · 中继模式下 host 一直在推加密媒体帧，guest 一进房间就会被 FlushPendingBinary
            //     补发这些帧；握手（明文 Handshake）还没走完，此时 _crypto 仍为 null。
            //   · UDP 通道可在握手期间先激活，乱序的加密帧会抢在握手帧之前到达。
            // 早期版本在这里直接 Failed，于是 guest 刚连上就被误判失败，紧接着 20 秒
            // 握手超时又报一次——表现就是「每次都连不上 / 打洞必失败」。
            // 这类帧只是迟到或抢跑的正常数据，静默丢弃即可；真正的握手帧照常处理，
            // 密钥派生完成后后续媒体帧自然能解开。
            if (_crypto is null && error is not null && error.Contains("尚未建立密钥"))
            {
                Trace?.Invoke("握手期丢弃提前到达的加密帧（本端尚未派生密钥）");
                return;
            }
            // 保活帧不会走到这里；其余解析失败通常是版本不匹配或密钥不一致，仍按致命处理。
            if (error is not null && !error.Contains("短于帧头"))
                Failed?.Invoke(new SessionFailedEventArgs { Message = error });
            return;
        }

        switch (frame.Type)
        {
            case FrameType.KeepAlive:
                break;

            case FrameType.Handshake:
                Trace?.Invoke($"握手帧入队 phase={PhaseOf(frame.Payload)} len={frame.Payload.Length}");
                _handshakeInbox.Writer.TryWrite(frame);
                break;

            case FrameType.Media:
                if (MediaPacket.TryDecode(frame.Payload, out var packet) && packet is not null)
                    MediaReceived?.Invoke(packet);
                else
                    // v1.2.72：TryDecode 失败此前完全静默——媒体帧到达但永远不渲染时
                    // 无任何痕迹。失败必须留痕（长度 + 前几字节）才能定位格式问题。
                    CoreLog.Debug($"[媒体] MediaPacket 解码失败 len={frame.Payload.Length} " +
                                  $"head={Convert.ToHexString(frame.Payload.AsSpan(0, Math.Min(16, frame.Payload.Length)))}");
                break;

            case FrameType.Terminal:
                TerminalReceived?.Invoke(frame.StreamId, frame.Payload);
                break;

            case FrameType.File:
                FileReceived?.Invoke(frame.StreamId, frame.Payload);
                break;

            case FrameType.PortForward:
                if (PortForwardCodec.TryParse(frame.Payload, out var forward))
                    PortForwardReceived?.Invoke(frame.StreamId, forward);
                else
                    Trace?.Invoke($"端口映射帧格式非法（stream={frame.StreamId}，{frame.Payload.Length}B）");
                break;

            case FrameType.Control:
            {
                if (frame.Payload.Length == 0) break;
                var code = (ControlCode)frame.Payload[0];
                switch (code)
                {
                    case ControlCode.Capabilities when frame.Payload.Length >= 5:
                        PeerCapabilities = (Capability)System.Buffers.Binary.BinaryPrimitives
                            .ReadUInt32LittleEndian(frame.Payload.AsSpan(1));
                        CapabilitiesReceived?.Invoke(PeerCapabilities);
                        break;
                    case ControlCode.ViewerMode when frame.Payload.Length >= 2:
                        PeerIsViewer = frame.Payload[1] == 1;
                        ViewerModeChanged?.Invoke(PeerIsViewer);
                        break;
                    case ControlCode.InputProbe when frame.Payload.Length >= 2:
                        InputProbeRequested?.Invoke(frame.Payload[1] != 0);
                        break;
                    case ControlCode.MouseState when frame.Payload.Length >= 2:
                        MouseStateReceived?.Invoke(frame.Payload[1]);
                        break;
                    case ControlCode.Cursor:
                        // UDP 会乱序：只应用比上一帧更新的光标，迟到的旧帧直接丢。
                        // 否则「新位置已画上去 → 旧帧晚到 → 光标被拉回」就是肉眼可见的跳动。
                        if (!IsNewerSeq(frame.Seq, _lastCursorSeq)) { CursorFramesDropped++; break; }
                        CursorFramesReceived++;
                        _lastCursorSeq = frame.Seq;
                        if (ControlCodec.TryDecodeCursor(frame.Payload, out var cursorFrame))
                            CursorReceived?.Invoke(cursorFrame);
                        break;
                    case ControlCode.CursorQuery:
                        // 控制端停手、结束本地预测前请求一帧精确位置（v1.2.46）
                        CursorQueryRequested?.Invoke();
                        break;
                    case ControlCode.VdConfig:
                        // 虚拟屏配置下发（v1.2.60）：被控端写设置 + 即时重建管线
                        if (ControlCodec.TryDecodeVdConfig(frame.Payload, out var vdW, out var vdH, out var vdS))
                            VdConfigReceived?.Invoke(vdW, vdH, vdS);
                        break;
                    case ControlCode.LatencyProbe:
                        if (ControlCodec.TryDecodeLatencyProbe(frame.Payload, out var pong, out var probeToken))
                            LatencyProbeReceived?.Invoke(pong, probeToken);
                        break;
                    case ControlCode.HostNotice:
                        if (ControlCodec.TryDecodeHostNotice(frame.Payload, out var noticeReason, out var noticeText))
                            HostNoticeReceived?.Invoke(noticeReason, noticeText);
                        break;
                    case ControlCode.SessionBye:
                        var reason = frame.Payload.Length >= 2 ? frame.Payload[1] : 0;
                        ClosedByPeer?.Invoke(reason == (byte)CloseReason.UserClosed ? "对方已断开" : "对方结束了会话");
                        break;
                    default:
                        // 输入事件按 seq 去重：
                        //   · UDP 冗余双发会产生两个内容相同、seq 相同的帧（P2P 下）
                        //   · UDP 失败回落中继时，同一帧也可能两路都到达
                        // 去重避免「按一次键输入两个字符 / 抬键被重复处理」。
                        // 按键的 down/up 是幂等的，但 KeyDown 重复会多打一个字符，必须去重。
                        if (!TryMarkInputSeq(frame.Seq)) break;
                        if (ControlCodec.TryDecode(frame.Payload, out var ev, out _))
                            InputReceived?.Invoke(ev);
                        break;
                }
                break;
            }
        }
    }

    private readonly Channel<Frame> _handshakeInbox = Channel.CreateUnbounded<Frame>();

    private Task SendHelloAsync(byte role, string? grant, CancellationToken ct)
        => SendHandshakePayloadAsync(Handshake.BuildHello(
            role, _nonce, _ephemeralPub, _options.Identity.SignPublicRaw,
            SignOwnRole(role), grant), ct);

    /// <summary>
    /// 取握手帧，并断言 phase / role。
    ///
    /// 注意不能只按 FrameType.Handshake 过滤：主机与访客的 hello 都是 Handshake 帧，
    /// 中继又把双方的消息喂进同一个 inbox，只按类型等会拿到自己刚发出去的那一条
    /// （实测就是这样拿到 163 字节的 ack，然后报「hello 格式非法」）。
    /// 这里按 payload[0] 的 phase 精确匹配，并且跳过对端重发的同名报文。
    /// </summary>
    private async Task<Handshake.Hello> WaitHelloAsync(byte expectedRole, CancellationToken ct)
    {
        var (payload, peerSessionId) = await WaitPhaseAsync(Handshake.PhaseHello, ct).ConfigureAwait(false);
        Handshake.Hello hello;
        try
        {
            hello = Handshake.ParseHello(payload);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(
                $"{ex.Message}（实际 {payload.Length} 字节，phase={PhaseOf(payload)}）", ex);
        }

        if (hello.Role != expectedRole)
            throw new InvalidDataException($"对端角色不是 {RoleName(expectedRole)}（收到 {hello.Role}）");

        hello.PeerSessionId = peerSessionId;
        return hello;
    }

    /// <summary>
    /// 等到指定 phase 的握手报文。
    ///
    /// 只按 phase 过滤，不按 role 过滤 —— role 过滤曾经在这里埋了个坑：
    /// 「自己这一侧的回灌」判断条件写错时会把真正的对端报文一起丢掉，
    /// 而症状是「对方收到了我的 ack，但我一直在等 hello」，完全看不出相关性。
    /// ack / finish 里都不带 role，本来就无法据此区分，不如统一只认 phase。
    /// </summary>
    private async Task<(byte[] Payload, uint SessionId)> WaitPhaseAsync(byte phase, CancellationToken ct)
    {
        while (true)
        {
            var frame = await _handshakeInbox.Reader.ReadAsync(ct).ConfigureAwait(false);
            if (frame.Type != FrameType.Handshake) continue;
            if (frame.Payload.Length == 0) continue;
            if (frame.Payload[0] != phase)
            {
                Trace?.Invoke($"跳过 phase={frame.Payload[0]}（在等 {phase}）");
                continue;
            }

            return (frame.Payload, frame.SessionId);
        }
    }

    private static int PhaseOf(byte[] payload) => payload.Length == 0 ? -1 : payload[0];

    /// <summary>
    /// 序号比较（RFC 1982 环形语义）：seq 比 last 新返回 true。
    /// last==0 表示还没收到过任何一帧，任何正序号都算新。
    /// </summary>
    private static bool IsNewerSeq(uint seq, uint last)
        => last == 0 || unchecked((int)(seq - last)) > 0;

    private static string RoleName(byte role) => role == Handshake.RoleHost ? "host" : "guest";

    private Task SendHandshakePayloadAsync(byte[] payload, CancellationToken ct, uint? sessionId = null)
    {
        var sid = sessionId ?? _sessionId;
        Trace?.Invoke($"发送握手 phase={(payload.Length > 0 ? payload[0] : -1)} len={payload.Length} sid={sid:x8}");
        return _relay.SendAsync(FrameCodec.Build(FrameType.Handshake, sid, NextSeq(), 0, payload), ct);
    }

    public Task SendControlAsync(byte[] control, CancellationToken ct = default)
        => _relay.SendAsync(FrameCodec.Build(FrameType.Control, _sessionId, NextSeq(), 0, control, _crypto), ct);

    /// <summary>
    /// 发送光标位置帧：优先走 P2P UDP（低延迟），无 P2P 时回落中继。
    ///
    /// 为什么不复用 SendControlAsync（固定走 TCP 中继）：
    /// 光标 90Hz 高频，TCP 的有序确认与队头阻塞会让"跟手"变成"跟一拍"。
    /// UDP 单发就够了——光标是绝对位置状态，丢一帧下一帧立刻覆盖，
    /// 且图标有 700ms 兜底重发，不会丢图标。
    /// 有序性这里不需要： newer 位置覆盖 older，即使乱序到达，偶尔闪一下也远好过延迟。
    /// </summary>
    public async Task SendCursorAsync(byte[] control, CancellationToken ct = default)
    {
        var frame = FrameCodec.Build(FrameType.Control, _sessionId, NextSeq(), 0, control, _crypto);

        // v1.2.46：光标帧「UDP 快路径 + 中继可靠副本」双发。
        //
        // 只走 UDP 时，一旦 P2P 是单向链路（现场实测：双方锁定到不同地址族时，
        // HUD 显示 P2P 已连接，但控制端再也收不到光标——鼠标停在原地不动），
        // 只能等 10 秒健康判定回落中继。光标帧只有十几到几十字节，
        // 250Hz 全量冗余也只有 ~5KB/s，相比中继 8MB/s 的上限可以忽略；
        // 而收益是「任何链路劣化下光标都不消失」。两份帧共用同一个 seq，
        // 接收端按 seq 去重，先到的那份生效，迟到的那份丢弃，不会来回跳。
        var relayTask = _relay.SendAsync(frame, ct);
        var udp = _udp;
        if (udp is { IsActive: true })
        {
            try
            {
                await udp.SendFrameAsync(frame, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // UDP 发送失败无所谓：中继副本仍在路上
            }
        }
        await relayTask.ConfigureAwait(false);
    }

    /// <summary>
    /// 鼠标/键盘输入。与画面走同一条通道：P2P active 时走 UDP，否则回落中继。
    ///
    /// 用户要的是「输入和画面同一条通道」——画面已走 UDP，若输入仍走中继 TCP，
    /// 两条链路的排队/拥塞完全不同步，体感就是「画面动了但操作慢半拍」。统一到
    /// UDP 后两者共享一条链路，延迟一致。
    ///
    /// UDP 会丢包，而按键 down/up、鼠标按钮 down/up 一旦丢失会导致对端「卡键」
    /// （一直按住），代价远高于多发一个包。故对这类状态切换事件冗余再发一次；
    /// 接收端按帧 seq 去重，重复帧被丢弃，不会造成二次按键。
    /// 鼠标移动/滚轮是高频绝对/增量值，丢一帧无感，不冗余以免放大流量。
    /// </summary>
    public async Task SendInputAsync(InputEvent ev, CancellationToken ct = default)
    {
        var frame = FrameCodec.Build(FrameType.Control, _sessionId, NextSeq(), 0,
            ControlCodec.Encode(ev), _crypto);

        var udp = _udp;
        if (udp is { IsActive: true })
        {
            try
            {
                await udp.SendFrameAsync(frame, ct).ConfigureAwait(false);
                if (IsStateToggle(ev.Kind))
                    await udp.SendFrameAsync(frame, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // UDP 偶发失败不致命：回落中继保证这一帧仍送达。
                // 通道自身的保活会把持续失败的 IsActive 置 false，之后稳定走中继。
            }
        }
        await _relay.SendAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 强制走中继发送一条输入事件（不做 UDP 尝试）。
    ///
    /// 用于"必须送达"的事件：鼠标抬起、按键抬起。这些事件丢了的代价是按键永久粘住，
    /// 而中继是 TCP 上的 WebSocket，天然可靠有序。接收端有 seq 去重，
    /// 与 UDP 那份重复到达也不会被处理两次。
    /// </summary>
    public Task SendInputViaRelayAsync(InputEvent ev, CancellationToken ct = default)
    {
        var frame = FrameCodec.Build(FrameType.Control, _sessionId, NextSeq(), 0,
            ControlCodec.Encode(ev), _crypto);
        return _relay.SendAsync(frame, ct);
    }

    private static bool IsStateToggle(InputEventKind kind) => kind is
        InputEventKind.KeyDown or InputEventKind.KeyUp or
        InputEventKind.MouseButtonDown or InputEventKind.MouseButtonUp;

    /// <summary>
    /// 发一个媒体包。<paramref name="reliable"/> 为 true 时（v1.2.49）强制走中继，
    /// 跳过 UDP——用于关键帧（全量重传帧）：
    /// UDP 是不可靠分片通道，60KB 的关键帧会被 Fragmenter 切成约 50 个分片，
    /// Reassembler 丢任一分片就整帧作废。而关键帧恰恰在通道切入/回落 UDP 的
    /// 瞬间发出（那正是丢包高发期），一丢控制端就留下大片持续黑块——静止区域
    /// 的块哈希基准已推进，没有内容变化就永远不会再发。差分增量包小、丢了
    /// 下一帧立刻补，才适合 UDP。
    /// </summary>
    public async Task SendMediaAsync(MediaPacket packet, CancellationToken ct = default, bool reliable = false)
    {
        // 先构造加密整帧：P2P 与中继发的是同一份字节，AAD/密钥完全一致。
        var frame = FrameCodec.Build(FrameType.Media, _sessionId, NextSeq(), 0, packet.Encode(), _crypto);
        var udp = _udp;
        // 只走「稳定」的 UDP：打洞刚通的头几秒，ACK 只能证明对端收得到我们，
        // 若对端入站 UDP 被防火墙拦，就是单向链路——首帧全量发出去等于进黑洞，
        // 控制端要等 30~45 秒打洞回落才看到画面。稳定期内走中继，首帧必达。
        var viaUdp = !reliable && udp is { IsStableActive: true };
        // v1.2.71：路径直证日志。排查「画面帧消失」必须知道每帧实际走了哪条路——
        // 调用成功 ≠ 送达，但至少能区分「没发」「发 UDP」「发中继」三种事实。
        CoreLog.Debug($"[媒体发送] {frame.Length}B → {(viaUdp ? "UDP" : "中继")}（reliable={reliable}）");
        if (viaUdp)
        {
            try
            {
                await udp.SendFrameAsync(frame, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // 单个 UDP 帧发送失败不致命：回落中继，保证这一帧仍能送达。
                // 连续失败时通道自身的保活会把 IsActive 置 false，之后稳定走中继。
            }
        }
        await _relay.SendAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>发终端通道数据。<paramref name="streamId"/> 用于同一条会话上的多个 shell。</summary>
    public Task SendTerminalAsync(ushort streamId, byte[] payload, CancellationToken ct = default)
        => _relay.SendAsync(FrameCodec.Build(FrameType.Terminal, _sessionId, NextSeq(), streamId, payload, _crypto), ct);

    /// <summary>发文件通道数据。</summary>
    public Task SendFileAsync(ushort streamId, byte[] payload, CancellationToken ct = default)
        => _relay.SendAsync(FrameCodec.Build(FrameType.File, _sessionId, NextSeq(), streamId, payload, _crypto), ct);

    /// <summary>
    /// 发端口映射通道数据（v1.2.46）。走中继 TCP 而不是 UDP：
    /// 端口映射承载的是 TCP 字节流，丢一个字节整条连接就废了，可靠性优先于延迟。
    /// </summary>
    public Task SendPortForwardAsync(ushort streamId, byte[] payload, CancellationToken ct = default)
        => _relay.SendAsync(FrameCodec.Build(FrameType.PortForward, _sessionId, NextSeq(), streamId, payload, _crypto), ct);

    public Task SetViewerModeAsync(bool on, CancellationToken ct = default)
        => SendControlAsync(ControlCodec.ViewerMode(on), ct);

    /// <summary>
    /// 下发虚拟屏配置（v1.2.60，控制端 → 被控端）。w/h 为 0 表示「跟随当前」不改
    /// 分辨率，scale 为 0 同理。被控端持久化到本地设置并对活跃会话即时重建画面管线。
    /// </summary>
    public Task SetVirtualDisplayAsync(int width, int height, int scalePercent, CancellationToken ct = default)
        => SendControlAsync(ControlCodec.VdConfig(width, height, scalePercent), ct);

    public Task SendClipboardAsync(string text, CancellationToken ct = default)
        => SendControlAsync(ControlCodec.ClipboardText(text), ct);

    private uint NextSeq() => Interlocked.Increment(ref _seq);

    public async Task CloseAsync(CloseReason reason = CloseReason.UserClosed, CancellationToken ct = default)
    {
        try
        {
            if (State == SessionState.Active) await SendControlAsync(ControlCodec.Bye(reason), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            // 对端可能已经断了，忽略
        }
        SetState(SessionState.Closed);
        _inbound.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        // 会话一旦释放，State 必须离开 Active：画面管线/光标线程/看门狗都以
        // `State == Active` 作为继续工作的条件。旧实现只取消内部令牌，State 停在
        // Active，于是被控端在会话结束后仍有采集循环往已释放的中继发帧
        // （每帧异常被吞掉），下一次会话又开一条新管线，最终多个 DXGI 复制会话
        // 互相抢同一个 output —— 现场表现就是「连上了、HUD 一直是 0fps」。
        State = SessionState.Closed;
        // 先取消生命周期：若会话还没等到对端就被拆掉，StartAsync 里
        // 悬挂的 WaitHelloAsync / WaitPhaseAsync 会立刻醒来并按正常取消收尾。
        _lifetime.Cancel();
        _relay.BinaryReceived -= OnBinary;
        _relay.PeerLeft -= OnPeerLeft;
        if (_udp is not null) _udp.FrameReceived -= OnUdpFrame;
        _inbound.Writer.TryComplete();
        if (_pump is not null)
        {
            try { await _pump.ConfigureAwait(false); } catch { /* ignore */ }
        }
        if (_linkLoop is not null)
        {
            try { await _linkLoop.ConfigureAwait(false); } catch { /* ignore */ }
        }
        _crypto?.Dispose();
        _ephemeral.Dispose();
        _lifetime.Dispose();
    }
}

public sealed class GrantOutcome
{
    public bool Ok { get; init; }
    public string? GuestUserId { get; init; }
    public string? GuestDeviceId { get; init; }
    public bool AllowView { get; init; }
    public bool AllowTerminal { get; init; }
    public bool AllowFile { get; init; }
}

public sealed class SessionOptions
{
    public bool IsHost { get; init; }
    public required DeviceIdentity Identity { get; init; }
    public uint? SessionId { get; init; }
    public Capability LocalCapabilities { get; init; } = Capability.Screen | Capability.Clipboard;

    /// <summary>host：判断访客公钥是否属于本账号可信设备。</summary>
    public Func<byte[], bool>? IsTrustedDeviceKey { get; init; }

    /// <summary>host：跨账号票据核销。</summary>
    public Func<string, Task<GrantOutcome>>? ConsumeGrant { get; init; }

    /// <summary>guest：期望的被控端签名公钥（base64url）。</summary>
    public string? ExpectedHostSignPub { get; init; }

    /// <summary>guest：跨账号授权票据。</summary>
    public string? GrantToken { get; init; }

    /// <summary>
    /// 真正握手阶段的超时（收到对端 hello / host 就位之后才开始计时）。
    /// 默认 20 秒；测试可注入短值以便快速验证「等对端不计时」。
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(20);
}






