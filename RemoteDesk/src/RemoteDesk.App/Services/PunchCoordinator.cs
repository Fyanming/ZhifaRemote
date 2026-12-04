using System.Net;
using System.Net.Sockets;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Net;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Services;

/// <summary>
/// P2P 打洞编排器。握手成功后在后台跑，目标是把画面通道从中继升级为 UDP 直连。
///
/// 铁律：**它永远不能让会话失败**。打洞是"锦上添花"——成功则画面更快且不占中继带宽，
/// 失败则原样走中继。所以整个 StartAsync 内部吞掉一切异常，只记日志、只上报状态。
///
/// 时序（两端对称）：
///   取 punch token → 连 wss 信令 → register → 建房/加房 → STUN 收集候选
///   → host 发 offer（带候选） → guest 收 offer 回 answer（带候选）
///   → 双方拿到对端候选 → 同时打洞 → 挂接到 RemoteSession
/// </summary>
public sealed class PunchCoordinator : IAsyncDisposable
{
    private readonly RemoteSession _session;
    private readonly string _room;
    private readonly string _role; // host / guest
    private readonly string _grantToken; // 跨账号授权票据；同账号为空
    private readonly CancellationTokenSource _cts = new();

    private PunchSignalClient? _signal;
    private UdpHoleChannel? _udp;
    private LanDiscovery? _lanDiscovery;

    /// <summary>PunchAsync 会重建接收循环，重复调用会起多个 keepalive loop，必须只打一次。</summary>
    private int _punchStarted;

    /// <summary>公网打洞准备完成（本端候选已收集）。在此之前到达的信令先暂存，之后回放。</summary>
    private volatile bool _ready;
    private readonly List<(string Kind, System.Text.Json.JsonElement Data)> _pendingSignals = new();
    private readonly object _pendingGate = new();

    /// <summary>局域网直连成功时接管的通道；编排器据此决定临时 socket 的去留。</summary>
    private UdpHoleChannel? _lanUdp;

    /// <summary>信令 kind 常量来自 Core（与服务端白名单对齐并由单测锁定）。</summary>
    private const string KindOffer = CandidateCodec.KindOffer;
    private const string KindAnswer = CandidateCodec.KindAnswer;

    /// <summary>内置公网备用 STUN：只用来做第二次反射，判断本端是不是对称 NAT。</summary>
    private const string FallbackStun = "stun.miwifi.com";

    public bool IsActive => _udp?.IsActive == true;
    public string Status { get; private set; } = "未启动";
    public event Action<string>? StatusChanged;

    public PunchCoordinator(RemoteSession session, string room, string role, string grantToken = "")
    {
        _session = session;
        _room = room;
        _role = role;
        _grantToken = grantToken ?? "";
    }

    private void SetStatus(string s)
    {
        Status = s;
        StatusChanged?.Invoke(s);
    }

    /// <summary>后台启动打洞。调用方 fire-and-forget，不要 await。</summary>
    public void Start()
    {
        _ = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        // 用户强制走中继：直接跳过，连信令都不碰
        if (Settings.Current.ForceRelay)
        {
            SetStatus("已禁用（强制中继）");
            return;
        }

        // 内置公网 STUN，用于第二次反射判断 NAT 类型。按可达性排序逐个尝试：
        // 实测 stun.miwifi.com 在部分运营商网络下不通，不能只认一台。
        var altStun = new List<(string Host, int Port)>
        {
            ("stun.cloudflare.com", 3478),
            ("stun.l.google.com", 3478),
            ("stun.miwifi.com", 3478),
        };

        try
        {
            // ── 第一步：局域网发现与信令**并行**开始 ──
            //
            // 旧时序是先连信令、再找局域网，而信令遇到 429 时退避重试要 13 秒。
            // 现场日志里就是：一端 13:50:40 开始被限流、另一端 13:50:52 才开始被限流，
            // 等两边都退避完、真正开始 UDP 广播时，会话往往已经被用户关掉了——
            // 同一局域网却永远走中继，这条时序是主因之一。
            // 局域网发现完全不依赖信令/STUN/公网，必须立刻开始，别让 429 拖住它。
            var lanTask = TryLanAsync(ct);

            // ── 第二步：进信令房间（公网打洞的前提）──
            PunchTicketResponse? ticket = null;
            PunchSignalClient? signal = null;
            var signalFail = "未配置信令";
            if (!string.IsNullOrWhiteSpace(ServerEndpoints.Signal))
            {
                SetStatus("申请信令票据");
                try
                {
                    // deviceId 是 token.sub（打洞服务器强校验 = register 上报的 deviceId）；
                    // grantToken 用于跨账号进房间的归属校验，同账号为空。
                    ticket = await AppServices.Devices.IssuePunchTicketAsync(
                        _room, _role, AppServices.Identity.DeviceId, _grantToken, ct).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(ticket.Token))
                    {
                        signalFail = "服务端未启用 P2P";
                        ticket = null;
                    }
                    else
                    {
                        var signalUrl = string.IsNullOrWhiteSpace(ticket.Signaling)
                            ? ServerEndpoints.Signal : ticket.Signaling;
                        var signalRoom = ToSignalRoom(_room);

                        SetStatus("连接打洞信令");
                        signal = await ConnectSignalWithRetryAsync(
                            signalUrl, ticket.Token, signalRoom, ct).ConfigureAwait(false);
                        signalFail = signal is null ? "信令连接被限流，本次走中继" : "";
                    }
                }
                catch (ApiException ex)
                {
                    // 服务端未实现 punch 接口属于预期情况：静默回落
                    signalFail = "服务端未启用 P2P";
                    ticket = null;
                    AppLog.Debug("打洞票据申请失败（回落中继）：" + ex.FriendlyMessage);
                }
            }
            _signal = signal;

            // 局域网已经打通（同网段通常 1 秒内）：信令没有存在意义，早点释放
            if (await IsLanWonAsync(lanTask).ConfigureAwait(false))
            {
                if (_signal is not null)
                {
                    try { await _signal.DisposeAsync().ConfigureAwait(false); } catch { }
                    _signal = null;
                }
                return;
            }

            // 服务端下发了多台 STUN 就优先用它们做备用
            if (ticket is not null)
            {
                foreach (var raw in ticket.Stun.Skip(1))
                {
                    var (h, pt) = ParseStun(raw);
                    if (!string.IsNullOrWhiteSpace(h) && !altStun.Any(x => x.Host == h && x.Port == pt))
                        altStun.Insert(0, (h, pt));
                }
            }

            // ── 第三步：公网打洞 ──
            if (signalFail.Length > 0 || ticket is null || signal is null)
            {
                // 信令不可用时，局域网仍有可能通（只是晚一点）：再等它一会儿
                if (await IsLanWonAsync(lanTask, TimeSpan.FromSeconds(20)).ConfigureAwait(false)) return;
                SetStatus(signalFail.Length > 0 ? signalFail : "服务端未启用 P2P");
                return;
            }

            // 局域网可能刚好在此时打通
            if (await IsLanWonAsync(lanTask).ConfigureAwait(false)) return;

            var publicUdp = new UdpHoleChannel();
            RegisterChannel(publicUdp);

            SetStatus("探测公网地址");
            var (stunHost, stunPort) = ParseStun(ticket.Stun.FirstOrDefault() ?? ServerEndpoints.Stun);
            var stunOk = await publicUdp.PrepareAsync(stunHost, stunPort, altStun, ct).ConfigureAwait(false);
            if (!stunOk)
            {
                await publicUdp.DisposeAsync().ConfigureAwait(false);
                if (await IsLanWonAsync(lanTask, TimeSpan.FromSeconds(20)).ConfigureAwait(false)) return;
                SetStatus("无可用网络候选，走中继");
                return;
            }
            AppLog.Info($"[punch] 本端 NAT 类型：{NatLabel(publicUdp.NatType)}；公网候选：{publicUdp.LocalSrflx}");
            // STUN 拿不到公网地址照样继续：内网候选仍可通过信令交换后尝试 UDP 直连。
            if (publicUdp.LocalSrflx is null)
                AppLog.Info("[punch] STUN 无反射地址，仅用内网候选尝试直连");

            // 把 UDP 通道挂到会话：收到帧会自动喂回会话的解密/解析管线。
            // 挂接后 SendMediaAsync 会优先走 UDP，IsActive=false 时自动回落中继。
            if (!TryAttachMedia(publicUdp, out var alreadyConverged))
            {
                // 局域网已经先一步打通：公网通道不再需要
                try { await publicUdp.DisposeAsync().ConfigureAwait(false); } catch { }
                if (alreadyConverged) return;
            }
            else
            {
                publicUdp.StateChanged += active => SetStatus(active ? "P2P 已连接" : "P2P 断开，回落中继");

                // 候选就绪：回放在局域网发现 / STUN 期间暂存的对端候选
                _ready = true;
                ReplayPendingSignals();

                SetStatus(_role == "host" ? "等待控制端" : "等待被控端");

                // 两端都周期性地把自己的候选发过去，直到打通或超时。
                // 以前是「host 发 offer、guest 收到才回 answer」的请求/应答：任何一端晚到、
                // 或漏收一条消息，就再也对不上。改成双方独立广播后，谁先谁后都能收敛——
                // 后到的一方一进房间就会收到对方正在循环发送的候选。
                var deadline = DateTime.UtcNow.AddSeconds(45);
                var nextSendAt = DateTime.MinValue;
                while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline && !MediaConverged())
                {
                    // 局域网可能在中途打通：立刻停止公网广播
                    if (await IsLanWonAsync(lanTask).ConfigureAwait(false)) break;

                    if (DateTime.UtcNow >= nextSendAt)
                    {
                        if (_role == "host") await SendOfferAsync(ct).ConfigureAwait(false);
                        else await SendAnswerAsync(ct).ConfigureAwait(false);
                        nextSendAt = DateTime.UtcNow.AddMilliseconds(1500);
                    }
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }

                if (!MediaConverged() && !await IsLanWonAsync(lanTask).ConfigureAwait(false))
                    SetStatus("打洞失败，走中继");
            }

            // 公网失败时给局域网最后一次机会（它的窗口比公网短，通常早就结束了）
            await IsLanWonAsync(lanTask, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { SetStatus("已取消"); }
        catch (Exception ex)
        {
            SetStatus("打洞失败，走中继");
            AppLog.Warn("P2P 打洞异常（已回落中继）", ex);
        }
    }

    /// <summary>媒体通道是否已经有任意一条打通（LAN 或公网）。</summary>
    private bool MediaConverged() => _session.MediaRoute == "P2P";

    /// <summary>
    /// 等待局域网任务出结果；已经决定走别的通道时立即返回 false，不再空等。
    /// </summary>
    private async Task<bool> IsLanWonAsync(Task<bool> lanTask, TimeSpan? maxWait = null)
    {
        if (lanTask.IsCompleted) return lanTask.Status == TaskStatus.RanToCompletion && lanTask.Result;
        if (MediaConverged()) return false;

        var wait = maxWait ?? TimeSpan.Zero;
        if (wait <= TimeSpan.Zero) return false;

        try
        {
            var done = await Task.WhenAny(lanTask, Task.Delay(wait)).ConfigureAwait(false);
            return ReferenceEquals(done, lanTask) && lanTask.Status == TaskStatus.RanToCompletion && lanTask.Result;
        }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>
    /// 把一条 UDP 通道挂到会话。只有「当前还没有活跃通道」时才允许接管，
    /// 否则 LAN 与公网两条路径会同时挂上去、媒体帧重复投递。
    /// </summary>
    private bool TryAttachMedia(UdpHoleChannel udp, out bool alreadyConverged)
    {
        lock (_mediaGate)
        {
            alreadyConverged = _session.MediaRoute == "P2P";
            if (alreadyConverged) return false;

            _udp = udp;
            _session.AttachUdpChannel(udp);
            return true;
        }
    }

    private readonly object _mediaGate = new();

    /// <summary>本协调器创建过的所有 UDP 通道（LAN/公网可能各一条，未打通的那条也要释放）。</summary>
    private readonly List<UdpHoleChannel> _channels = new();

    private void RegisterChannel(UdpHoleChannel udp)
    {
        lock (_mediaGate) _channels.Add(udp);
    }

    /// <summary>
    /// 局域网直连：UDP 广播发现对端内网地址 + 内网 IP 直接打探针。
    /// 不依赖信令服务器、STUN、公网——只要两端在同一二层网段就能秒连。
    ///
    /// 房间号 d-&lt;hostDeviceId&gt; 里的 deviceId 作为发现凭据：
    /// guest 广播「谁持有 hostDeviceId」，host 应答自己的媒体端口；
    /// host 收到探测后也向 guest 的媒体端口回打探针，双向开洞。
    /// 成功则把通道交给 <see cref="_lanUdp"/>，由调用方挂到会话。
    /// </summary>
    private async Task<bool> TryLanAsync(CancellationToken ct)
    {
        var deviceId = _room.StartsWith("d-", StringComparison.OrdinalIgnoreCase) ? _room[2..] : _room;
        if (string.IsNullOrWhiteSpace(deviceId)) return false;

        UdpHoleChannel? udp = null;
        LanDiscovery? discovery = null;
        var connected = false;
        try
        {
            udp = new UdpHoleChannel();
            RegisterChannel(udp);
            if (!await udp.PrepareLanAsync(ct).ConfigureAwait(false)) return false;

            discovery = new LanDiscovery();
            _lanDiscovery = discovery;

            // 20 秒窗口：两端握手完成时间可能差几百毫秒到几秒，18~20 秒足够覆盖。
            // 旧版把发现放在 429 退避之后，等它真正开始时用户常常已经放弃；
            // 现在发现与信令并行启动，同网段通常 1 秒内就能打通。
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));

            IPEndPoint? peer;
            if (_role == "host")
            {
                SetStatus("局域网待发现");
                var found = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    discovery.StartResponder(deviceId, udp.LocalPort, ep => found.TrySetResult(ep));
                }
                catch (SocketException)
                {
                    AppLog.Debug("局域网发现端口占用，回落公网打洞");
                    return false;
                }
                try { peer = await found.Task.WaitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            else
            {
                // 控制端：主动广播发现，并持续重发，覆盖 host 慢启动。
                SetStatus("局域网发现中");
                try
                {
                    peer = await discovery.DiscoverAsync(
                        deviceId, udp.LocalPort, TimeSpan.FromSeconds(20), cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return false; }
            }

            if (peer is null) return false;

            // 双方内网地址已知，互相发探针即可打通（同网段通常首包就通）。
            SetStatus("局域网连接中");
            var cand = new IceCandidate(peer.Address.ToString(), peer.Port, "host");
            var ok = await udp.PunchAsync(new[] { cand }, cts.Token).ConfigureAwait(false);
            if (!ok || !udp.IsActive) return false;

            if (!TryAttachMedia(udp, out var converged))
            {
                if (converged) AppLog.Info("[punch] 公网通道已先一步打通，忽略本次局域网结果");
                return false;
            }

            connected = true;
            _lanUdp = udp;

            // 打通：挂到会话。之后媒体与光标帧自动走 UDP，控制帧仍走中继。
            udp.StateChanged += active => SetStatus(active ? "LAN 直连已连接" : "LAN 断开，回落中继");
            SetStatus("LAN 直连已连接");
            AppLog.Info("局域网 UDP 直连已建立：" + udp.RemoteEndpoint);

            // 局域网都通了，信令连接没有存在意义，早点释放
            if (_signal is not null)
            {
                try { await _signal.DisposeAsync().ConfigureAwait(false); } catch { }
                _signal = null;
            }
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            AppLog.Debug("局域网直连未成功（回落公网打洞）：" + ex.Message);
            return false;
        }
        finally
        {
            // 没打通就释放临时 socket 与发现端口，不要占着资源回落公网。
            if (!connected)
            {
                if (discovery is not null) await discovery.DisposeAsync().ConfigureAwait(false);
                if (udp is not null) await udp.DisposeAsync().ConfigureAwait(false);
            }
            if (ReferenceEquals(_lanDiscovery, discovery)) _lanDiscovery = null;
        }
    }

    /// <summary>
    /// 连接打洞信令，遇到 429（并发/频率限制）时退避重试。
    ///
    /// 现场日志里出现过 `server returned status code '429'`：反复连接（用户手点重连、
    /// 两次会话切换过快）会把信令房间的连接数打满，服务端直接拒绝握手。
    /// 早期实现把 429 当成"打洞失败"就此放弃，用户看到的是"通道：中继"，
    /// 也就是"明明在同一网络却慢"。这里按 429 的 Retry-After 退避，最多 3 次。
    /// 仍然失败就静默回落中继——打洞永远是锦上添花，不能拖住连接。
    /// </summary>
    private async Task<PunchSignalClient?> ConnectSignalWithRetryAsync(
        string signalUrl, string token, string signalRoom, CancellationToken ct)
    {
        var delays = new[] { 800, 2000, 4000 };

        for (var attempt = 0; ; attempt++)
        {
            var client = new PunchSignalClient(AppServices.Trust);
            client.SignalReceived += OnSignal;
            client.Closed += reason => AppLog.Debug($"打洞信令关闭：{reason}");

            try
            {
                await client.ConnectAsync(
                    signalUrl, token, signalRoom, _role,
                    AppServices.Identity.DeviceId, Settings.Current.DeviceName, ct).ConfigureAwait(false);
                return client;
            }
            catch (System.Net.WebSockets.WebSocketException ex) when (IsRateLimited(ex))
            {
                await client.DisposeAsync().ConfigureAwait(false);
                if (attempt >= delays.Length)
                {
                    AppLog.Warn($"打洞信令持续限流（429），本次会话走中继；重试 {attempt} 次后放弃");
                    return null;
                }
                AppLog.Info($"打洞信令被限流（429），{delays[attempt]}ms 后重试（第 {attempt + 1} 次）");
                await Task.Delay(delays[attempt], ct).ConfigureAwait(false);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private static bool IsRateLimited(System.Net.WebSockets.WebSocketException ex)
        => (ex.Message ?? "").Contains("429", StringComparison.Ordinal);

    private async Task SendOfferAsync(CancellationToken ct)
    {
        if (_udp is null || _signal is null) return;
        var offer = CandidateCodec.BuildOffer(_udp.LocalCandidates, KindOffer, _udp.NatType);
        await _signal.SendSignalAsync(KindOffer, offer, ct: ct).ConfigureAwait(false);
        AppLog.Debug($"[punch] host 发出 offer；候选：{string.Join(", ", _udp.LocalCandidates.Select(c => c.Endpoint))}");
    }

    private async Task SendAnswerAsync(CancellationToken ct)
    {
        if (_udp is null || _signal is null) return;
        var answer = CandidateCodec.BuildOffer(_udp.LocalCandidates, KindAnswer, _udp.NatType);
        await _signal.SendSignalAsync(KindAnswer, answer, ct: ct).ConfigureAwait(false);
        AppLog.Debug($"[punch] guest 发出 answer；候选：{string.Join(", ", _udp.LocalCandidates.Select(c => c.Endpoint))}");
    }

    private static string NatLabel(string nat) => nat switch
    {
        UdpHoleChannel.NatSymmetric => "对称 NAT",
        UdpHoleChannel.NatCone => "锥形 NAT",
        _ => "未知",
    };

    private async void OnSignal(string kind, System.Text.Json.JsonElement data)
    {
        if (_cts.IsCancellationRequested) return;

        if (!_ready)
        {
            // 本端候选还没收集完（局域网发现 / STUN 中）。早期实现在这里直接 return，
            // 对端先到的候选就永远丢了。先暂存，每种 kind 只留最新一条，就绪后回放。
            lock (_pendingGate)
            {
                _pendingSignals.RemoveAll(p => p.Kind == kind);
                _pendingSignals.Add((kind, data.Clone()));
            }
            return;
        }

        await HandleSignalAsync(kind, data).ConfigureAwait(false);
    }

    /// <summary>候选就绪后，处理暂存的对端候选。</summary>
    private void ReplayPendingSignals()
    {
        List<(string Kind, System.Text.Json.JsonElement Data)> pending;
        lock (_pendingGate)
        {
            pending = new List<(string, System.Text.Json.JsonElement)>(_pendingSignals);
            _pendingSignals.Clear();
        }
        foreach (var (kind, data) in pending)
            _ = HandleSignalAsync(kind, data);
    }

    private async Task HandleSignalAsync(string kind, System.Text.Json.JsonElement data)
    {
        try
        {
            // 兼容新旧 kind：新服务端白名单是 offer/answer，历史版本可能是 punch-offer/punch-answer。
            var isOffer = kind is KindOffer or "punch-offer";
            var isAnswer = kind is KindAnswer or "punch-answer";
            if (!isOffer && !isAnswer) return;

            var candidates = CandidateCodec.Parse(data);
            if (candidates.Count == 0) return; // 对端候选还没收集完（空候选），等下一条

            // 对端 NAT 类型决定本端是否启用端口预测（对称 NAT 的公网端口每换一个目的地就变）。
            var peerNat = CandidateCodec.ReadNat(data);

            if (isOffer && _role == "guest")
            {
                AppLog.Debug($"[punch] guest 收到 offer；对端候选：{string.Join(", ", candidates.Select(c => c.Endpoint))}");
                await SendAnswerAsync(_cts.Token).ConfigureAwait(false); // 立即回一条，不让对端等下一个广播周期
                await TryPunchAsync(candidates, peerNat).ConfigureAwait(false);
            }
            else if (isAnswer && _role == "host")
            {
                AppLog.Debug($"[punch] host 收到 answer；对端候选：{string.Join(", ", candidates.Select(c => c.Endpoint))}");
                await TryPunchAsync(candidates, peerNat).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("[punch] 候选处理异常", ex);
        }
    }

    private async Task TryPunchAsync(List<IceCandidate> candidates, string? peerNat = null)
    {
        var udp = _udp;
        if (udp is null) return;
        // PunchAsync 会重建接收循环；两端现在都周期性广播候选，同一条会被收到多次。
        // 只让第一次生效，避免叠加出多个接收循环与保活循环。
        if (Interlocked.Exchange(ref _punchStarted, 1) != 0) return;
        if (peerNat == UdpHoleChannel.NatSymmetric)
            SetStatus("对端为对称 NAT，端口预测中");

        var ok = await udp.PunchAsync(candidates, _cts.Token, peerNat).ConfigureAwait(false);
        if (ok)
            AppLog.Info($"[punch] UDP 直连已建立：{udp.RemoteEndpoint}（本端 {NatLabel(udp.NatType)} / 对端 {NatLabel(peerNat ?? "unknown")}）");
        else
            AppLog.Info($"[punch] UDP 直连未成功（本端 {NatLabel(udp.NatType)} / 对端 {NatLabel(peerNat ?? "unknown")}），回落中继");
    }

    /// <summary>
    /// relay 房间号（d-&lt;32位deviceId&gt;，34 位）→ 打洞信令房间号（≤32 位）。
    /// 信令服务器限制房间号 4-32 位；这里取稳定 hash，保证两端对同一房间算出同一个值。
    /// </summary>
    private static string ToSignalRoom(string relayRoom)
    {
        // SHA-256 取前 16 字节转 hex = 32 位，稳定且落在合法字符集 [0-9a-f] 内。
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(relayRoom));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    /// <summary>解析 STUN 地址：stun:host:port → (host, port)，也兼容 host:port 与纯 host。</summary>
    private static (string Host, int Port) ParseStun(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase)) s = s[6..];
        else if (s.StartsWith("stun:", StringComparison.OrdinalIgnoreCase)) s = s[5..];

        var lastColon = s.LastIndexOf(':');
        if (lastColon > 0 && int.TryParse(s[(lastColon + 1)..], out var port) && port > 0)
            return (s[..lastColon], port);
        return (s, 3478);
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
        if (_signal is not null)
        {
            _signal.SignalReceived -= OnSignal;
            await _signal.DisposeAsync().ConfigureAwait(false);
        }
        if (_lanDiscovery is not null) await _lanDiscovery.DisposeAsync().ConfigureAwait(false);
        // LAN 与公网两条通道可能都创建过，只释放 _udp 会漏掉另一条（socket + 保活线程）
        UdpHoleChannel[] channels;
        lock (_mediaGate)
        {
            channels = _channels.ToArray();
            _channels.Clear();
        }
        foreach (var ch in channels)
        {
            try { await ch.DisposeAsync().ConfigureAwait(false); } catch { /* 单条失败不影响其它 */ }
        }
        _cts.Dispose();
    }
}
