using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RemoteDesk.Core.Net;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Session;

namespace RemoteDesk.Core.Relay;

/// <summary>
/// P2P UDP 直连通道。
///
/// 生命周期：
///   1. Bind 一个 UDP socket（全程复用，不换——NAT 映射绑定在本地端口上）
///   2. 用这个 socket 做 STUN，拿到 srflx 公网地址；向第二台 STUN 再问一次，判断 NAT 类型
///   3. 通过信令把候选（本地 + srflx + NAT 类型）发给对端，同时收对端候选
///   4. 双方**同时**向对方所有候选打探针（NAT 开洞）
///   5. 收到对端探针 = 路径通了一半，立刻回 ACK；收到对端 ACK = 双向都通，进入 Active
///   6. 数据帧经 Fragmenter 分片发送；收到分片重组后回调
///   7. 5 秒保活；连续 4 次无包判定失效，回落中继
///
/// 这一层不碰加密：传入/传出的都是「已经加密好的整帧字节」。
/// 这样 AAD 与密钥完全沿用中继握手的成果，P2P 与中继发的帧格式一模一样，
/// 对端无论从哪条通道收到都能用同一套逻辑解析。
///
/// ============ 对称 NAT（被控端）↔ 锥形 NAT（控制端）为什么以前必败 ============
/// 对称 NAT 每换一个目的地址就换一个公网端口。被控端向控制端发探针时，用的是全新端口 X，
/// 而 STUN 得到的端口 S 只对 STUN 服务器有效。旧实现里控制端虽然能从收到的探针里「看到」X，
/// 却只往候选表里的 S 回发——被控端一个包都收不到，永远激活不了。
/// 现在三件事配合解决：
///   a. **学到即回**：收到未知地址的探针，立刻把它钉为对端并回 ACK（以前只在 15 秒保活时才回）。
///   b. **端口预测**：对端是对称 NAT 时，向 S+1..S+64、S-1..S-16 连发探针（对称 NAT 多为顺序分配），
///      其中打到 X 的那一包会被对端收到；对端回 ACK 时源地址就是 X，本端顺势锁定。
///   c. **双向确认才切换**：只有收到对端 ACK（或对端业务帧）才置 Active，避免「单通」时
///      媒体切到 UDP 却全被丢弃的黑屏。
/// </summary>
public sealed class UdpHoleChannel : IUdpDataChannel
{
    /// <summary>打洞探针（固定 8 字节），用于区分探针与业务分片。</summary>
    public static readonly byte[] Magic = { 0xD1, 0x5A, 0x3C, 0x7E, 0xA9, 0x04, 0xB2, 0x6F };

    /// <summary>探针 ACK：Magic + 0x01。表示「我已经收到过你的包」。老端不认，只会当垃圾分片丢弃。</summary>
    public static readonly byte[] MagicAckBytes = { 0xD1, 0x5A, 0x3C, 0x7E, 0xA9, 0x04, 0xB2, 0x6F, 0x01 };
    private static readonly byte[] MagicAck = MagicAckBytes;

    /// <summary>
    /// RTT 探测数据报长度：Magic(8) + kind(1) + tick(8) = 17 字节（v1.2.50）。
    /// kind 0x02 = 探测请求（收方立即原样回 0x03 + 同一 tick）；0x03 = 应答，
    /// 发方用「本机TickCount64 − tick」得到 RTT 样本，喂给 <see cref="MediaPacer"/>。
    /// 应答在接收循环里同步回发，不进业务泵——测量值只包含网络与 OS 缓冲排队，
    /// 这正是拥塞控制需要观测的信号。
    /// </summary>
    public const int RttProbeSize = 8 + 1 + 8;
    private const byte RttProbeKind = 0x02;
    private const byte RttReplyKind = 0x03;

    /// <summary>RTT 探测间隔：4 样本/秒，速率自适应足够灵敏，流量可忽略。</summary>
    private static readonly TimeSpan RttProbeInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>收到一个 RTT 应答（毫秒）。RemoteSession 订阅后喂给 MediaPacer。</summary>
    public event Action<double>? RttMeasured;

    /// <summary>端口预测：向上探测的端口数。对称 NAT 顺序分配时，实际端口几乎都落在 +1..+64。</summary>
    public const int PredictUpSpan = 64;

    /// <summary>端口预测：向下探测的端口数（覆盖少量乱序/复用端口的设备）。</summary>
    public const int PredictDownSpan = 16;

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Reassembler _reassembler = new();
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private Task? _keepAliveLoop;

    private IPEndPoint? _remote;

    /// <summary>是否已经收到过对端的包。之后发出的探针都带 ACK 标记。</summary>
    private volatile bool _seenPeer;

    /// <summary>双向确认：对端也收到了我们的包（收到 ACK 或业务帧）。只有确认后才 Active。</summary>
    private volatile bool _confirmed;

    private long _lastReplyTick;
    private uint _msgId;

    /// <summary>
    /// 最近一次收到「健康证据」的时刻（TickCount64）。
    /// 健康证据 = 对端的 ACK（9 字节探针，代表对端**收到过我们的包**）或业务分片。
    /// 裸打洞探针（8 字节）**不算**——对端打洞失败后会持续喷探针到 45 秒超时，
    /// 旧版把裸探针也算进 BytesReceived，单向链路（我发得出、收不到回应）会被误判
    /// 为链路健康，媒体一直发进黑洞：控制端 0fps + 永久花屏，直到对端停止探针后
    /// 再等 20 秒才回落。v1.2.41 改为按健康证据判定，单向 10 秒内即回落中继。
    /// </summary>
    private long _lastHealthyTick;

    public bool IsActive { get; private set; }

    /// <summary>
    /// P2P 稳定期（毫秒）：Active 后要连续保持这么久，媒体才允许切入 UDP。
    /// 为什么需要：打洞刚通时 ACK 只能证明「对端收得到我们」，控制端入站 UDP 被
    /// 防火墙拦的情况下会出现「被控端 Active、控制端永远收不到」的单向链路。
    /// 此前首帧全量在这头几秒发进 UDP 黑洞，控制端要等 30~45 秒打洞回落才看到画面。
    /// 稳定期内让媒体继续走中继，首帧必达；稳定期后双向仍通才切 UDP 拿低延迟。
    /// </summary>
    public const int StableDelayMs = 2500;

    private long _activeSince;

    /// <summary>媒体是否可以走 UDP：Active 且已稳定运行过稳定期。</summary>
    public bool IsStableActive => IsActive && _activeSince > 0 &&
        Environment.TickCount64 - _activeSince >= StableDelayMs;

    public string? RemoteEndpoint => _remote?.ToString();
    public IPEndPoint? LocalSrflx { get; private set; }
    public IReadOnlyList<IceCandidate> LocalCandidates { get; private set; } = Array.Empty<IceCandidate>();

    /// <summary>
    /// 本端 NAT 类型：cone（端口保持）/ symmetric（每个目的地一个端口）/ unknown（STUN 不通，测不出）。
    /// 通过信令告知对端，对端据此决定是否启用端口预测。
    /// </summary>
    public string NatType { get; private set; } = NatUnknown;

    public const string NatCone = "cone";
    public const string NatSymmetric = "symmetric";
    public const string NatUnknown = "unknown";

    /// <summary>媒体 socket 绑定的本地 UDP 端口，LAN 发现时通过对端告诉对方。</summary>
    public int LocalPort => _socket.LocalEndPoint is IPEndPoint ep ? ep.Port : 0;

    /// <summary>收到一个完整的加密帧字节（已重组）。</summary>
    public event Action<byte[]>? FrameReceived;

    /// <summary>通道状态变化：Active / Lost。</summary>
    public event Action<bool>? StateChanged;

    /// <summary>统计（诊断用）。</summary>
    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }
    public long DatagramsSent { get; private set; }
    public long DatagramsReceived { get; private set; }

    /// <summary>重组层统计（诊断用）：丢弃的整帧数 / 完成的整帧数。</summary>
    public (long Dropped, long Completed) ReassemblyStats => (_reassembler.DroppedFrames, _reassembler.CompletedFrames);

    /// <summary>
    /// 初始化 socket 并做 STUN 探测，收集本地候选（单服务器，不做 NAT 类型判断）。
    /// </summary>
    public Task<bool> PrepareAsync(string stunHost, int stunPort, CancellationToken ct = default)
        => PrepareAsync(stunHost, stunPort, null, ct);

    /// <summary>
    /// 初始化 socket 并做 STUN 探测，收集本地候选，并判断本端 NAT 类型。
    /// 返回 false 表示一个候选都没有（异常环境，上层回落中继）。
    ///
    /// NAT 类型判断：向主服务器问一次得到端口 P1，再向备用服务器问一次得到 P2。
    ///   P1 == P2 → cone（端口保持）；P1 != P2 → symmetric（每个目的地换端口）。
    /// 备用服务器不通则标记 unknown——对端会在常规打洞失败后再启用端口预测兜底。
    ///
    /// 关键修正：早期版本这里 `return LocalSrflx is not null`——STUN 拿不到公网地址
    /// 就整个放弃，连 host（内网）候选都不交换。现在只要收集到任意候选（内网 IP 也算）
    /// 就返回 true，继续走信令交换 → 内网 UDP 直连。
    /// </summary>
    public async Task<bool> PrepareAsync(
        string stunHost, int stunPort,
        IReadOnlyList<(string Host, int Port)>? altServers, CancellationToken ct = default)
    {
        _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        _socket.ReceiveBufferSize = 4 * 1024 * 1024;
        _socket.SendBufferSize = 1 * 1024 * 1024;

        var candidates = new List<IceCandidate>();

        // srflx：STUN 反射的公网地址（跨 NAT 靠它）
        var first = await StunClient.QueryAsync(_socket, stunHost, stunPort, TimeSpan.FromSeconds(3), ct)
            .ConfigureAwait(false);
        LocalSrflx = first;
        NatType = NatUnknown;

        if (first is not null)
        {
            // 只测到一次时不能下结论：端口保持与否要两台服务器的结果对比才知道。
            // 误判成 cone 会让对端放弃端口预测；判 unknown 则对端会在常规打洞无果后兜底预测。
            NatType = NatUnknown;

            // 备用服务器可能有多台（公网 STUN 并非台台可达），逐台尝试，第一台回应的为准。
            if (altServers is not null)
            {
                foreach (var (altHost, altPort) in altServers)
                {
                    if (string.IsNullOrWhiteSpace(altHost) || altPort <= 0) continue;
                    var second = await StunClient.QueryAsync(
                            _socket, altHost, altPort, TimeSpan.FromSeconds(2), ct)
                        .ConfigureAwait(false);
                    if (second is null) continue;

                    var same = second.Port == first.Port && second.Address.Equals(first.Address);
                    NatType = same ? NatCone : NatSymmetric;

                    // 对称 NAT 取「最近一次分配」的端口作为候选：下一次向对端发包时，
                    // 分配到的端口就在它后面不远的地方，对端的端口预测范围才能覆盖到。
                    if (!same) LocalSrflx = second;
                    break;
                }
            }

            candidates.Add(new IceCandidate(LocalSrflx!.Address.ToString(), LocalSrflx.Port, "srflx"));
        }

        // host：本机私网地址。同局域网直连就靠它——即使 STUN 完全不通也必须收集。
        foreach (var ip in LocalNetworkAddresses())
            candidates.Add(new IceCandidate(ip.ToString(), ((IPEndPoint)_socket.LocalEndPoint!).Port, "host"));

        LocalCandidates = candidates;
        return candidates.Count > 0;
    }

    /// <summary>
    /// 局域网模式初始化：只绑定 socket 并收集 host（私网）候选，**不做 STUN**。
    /// LAN 内两端内网 IP 直接可达，STUN 通不通都无所谓。返回 false 表示一个内网地址都没有。
    /// </summary>
    public Task<bool> PrepareLanAsync(CancellationToken ct = default)
    {
        _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        _socket.ReceiveBufferSize = 4 * 1024 * 1024;
        _socket.SendBufferSize = 1 * 1024 * 1024;

        var hosts = LocalNetworkAddresses()
            .Select(ip => new IceCandidate(ip.ToString(), LocalPort, "host"))
            .ToArray();
        LocalCandidates = hosts;
        return Task.FromResult(hosts.Length > 0);
    }

    /// <summary>
    /// 端口预测：以对端 srflx 端口为基准，生成「最可能被对称 NAT 分配出来」的端口序列。
    /// 顺序：+1, +2 … +N，然后 -1 … -M。越靠前越可能，调用方按序发送。
    /// 不包含基准端口本身（它已在常规候选里），越界端口直接丢弃。
    /// </summary>
    public static IReadOnlyList<int> PredictPorts(int basePort, int up = PredictUpSpan, int down = PredictDownSpan)
    {
        var list = new List<int>(Math.Max(0, up) + Math.Max(0, down));
        for (var d = 1; d <= up; d++)
        {
            var p = basePort + d;
            if (p <= ushort.MaxValue) list.Add(p);
        }
        for (var d = 1; d <= down; d++)
        {
            var p = basePort - d;
            if (p >= 1) list.Add(p);
        }
        return list;
    }

    /// <summary>
    /// 启动打洞：向对端候选持续发探针，直到双向确认或超时。
    /// <paramref name="remoteCandidates"/> 是信令交换来的对端候选。
    /// <paramref name="peerNat"/> 是对端上报的 NAT 类型：symmetric 时立刻启用端口预测；
    /// 其它类型在常规打洞 3 秒无果后也启用（对端测不出类型时的兜底）。
    /// 返回 true 表示打通。
    /// </summary>
    public async Task<bool> PunchAsync(
        IEnumerable<IceCandidate> remoteCandidates, CancellationToken ct = default, string? peerNat = null)
    {
        var all = remoteCandidates.ToArray();
        var targets = all
            .Select(c => IPEndPoint.Parse(c.Endpoint))
            .Where(ep => ep.AddressFamily == AddressFamily.InterNetwork)
            .Where(ep => !IsSelfEndpoint(ep))
            .Distinct()
            .ToArray();
        if (targets.Length == 0) return false;

        // 对端 srflx（公网端口）是端口预测的基准。内网候选不预测——同网段不需要。
        var srflx = all.FirstOrDefault(c =>
            string.Equals(c.Kind, "srflx", StringComparison.OrdinalIgnoreCase));
        IPEndPoint[] predicted = Array.Empty<IPEndPoint>();
        if (srflx is not null && IPEndPoint.TryParse(srflx.Endpoint, out var srflxEp))
        {
            predicted = PredictPorts(srflxEp.Port)
                .Select(p => new IPEndPoint(srflxEp.Address, p))
                .Where(ep => !IsSelfEndpoint(ep))
                .ToArray();
        }

        var sprayAfter = string.Equals(peerNat, NatSymmetric, StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(0.8)
            : TimeSpan.FromSeconds(3);
        var sprayUntil = TimeSpan.FromSeconds(12);
        var deadline = DateTime.UtcNow.AddSeconds(15);

        // 收包循环必须在打洞前就跑起来，否则对端先到的包会丢
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));

        var started = DateTime.UtcNow;
        var intervalMs = 60;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline && !IsActive)
        {
            var elapsed = DateTime.UtcNow - started;

            foreach (var target in targets)
                await SendProbeAsync(target).ConfigureAwait(false);

            // 端口预测：每轮把整个预测范围打一遍。80 个 8 字节的小包，对 UDP 来说微不足道。
            if (predicted.Length > 0 && elapsed >= sprayAfter && elapsed <= sprayUntil)
            {
                foreach (var target in predicted)
                    await SendProbeAsync(target).ConfigureAwait(false);
            }

            await Task.Delay(intervalMs, ct).ConfigureAwait(false);
            // 前期密、后期疏：首包决定能不能通，后面只是续命
            intervalMs = Math.Min(500, (int)(intervalMs * 1.25));
        }

        if (!IsActive) return false;

        _keepAliveLoop = Task.Run(() => KeepAliveLoopAsync(_cts!.Token));
        _rttProbeLoop = Task.Run(() => RttProbeLoopAsync(_cts!.Token));
        return true;
    }

    private Task? _rttProbeLoop;

    /// <summary>构造一个 RTT 探测数据报（kind 0x02 请求 / 0x03 应答，均携带原 tick）。</summary>
    public static byte[] BuildRttProbe(byte kind)
    {
        var buf = new byte[RttProbeSize];
        Array.Copy(Magic, buf, Magic.Length);
        buf[Magic.Length] = kind;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(Magic.Length + 1), Environment.TickCount64);
        return buf;
    }

    /// <summary>
    /// RTT 探测循环：每 250ms 发一枚 17 字节探测，对端在接收循环里同步回应答。
    /// RTT 高于基础值的部分 = 路径上的排队延迟——拥塞控制（MediaPacer）的信号源。
    /// </summary>
    private async Task RttProbeLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(RttProbeInterval);
        var probe = BuildRttProbe(RttProbeKind);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var remote = _remote;
                if (remote is null) continue;
                try
                {
                    await _socket.SendToAsync(probe, SocketFlags.None, remote, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { /* 单次失败忽略 */ }
                catch (ObjectDisposedException) { return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>发一枚探针。已收到过对端的包时带 ACK 标记，让对方知道「我看见你了」。</summary>
    private async Task SendProbeAsync(IPEndPoint to)
    {
        var buf = _seenPeer ? MagicAck : Magic;
        try
        {
            await _socket.SendToAsync(buf, SocketFlags.None, to).ConfigureAwait(false);
            DatagramsSent++;
        }
        catch (SocketException) { /* 单个目标失败不影响其它 */ }
        catch (ObjectDisposedException) { /* 通道已释放 */ }
    }

    /// <summary>
    /// 回应刚收到的对端包。带限速（最短 30ms 一发）：端口预测期间对端可能每秒打来几百个包，
    /// 一包回一包没有意义——ACK 只需要送达一次。
    /// </summary>
    private void ReplyProbe(IPEndPoint to)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastReplyTick);
        if (now - last < 30) return;
        if (Interlocked.CompareExchange(ref _lastReplyTick, now, last) != last) return;

        _ = Task.Run(async () =>
        {
            try { await SendProbeAsync(to).ConfigureAwait(false); }
            catch { /* 尽力而为 */ }
        });
    }

    /// <summary>探针已由外部（LAN 应答回调）持续发送，这里只等对方回包把 IsActive 置起来。</summary>
    public async Task<bool> WaitForActiveAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline && !IsActive)
            await Task.Delay(100, ct).ConfigureAwait(false);
        return IsActive;
    }

    private void MarkActive()
    {
        if (IsActive) return;
        IsActive = true;
        _activeSince = Environment.TickCount64;
        StateChanged?.Invoke(true);
    }

    private void MarkInactive()
    {
        if (!IsActive) return;
        IsActive = false;
        _activeSince = 0;
        StateChanged?.Invoke(false);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                EndPoint any = new IPEndPoint(IPAddress.Any, 0);
                SocketReceiveFromResult result;
                try
                {
                    result = await _socket.ReceiveFromAsync(
                            buffer.AsMemory(), SocketFlags.None, any, ct)
                        .ConfigureAwait(false);
                }
                catch (SocketException se) when (se.SocketErrorCode is
                    SocketError.ConnectionReset or SocketError.ConnectionRefused or
                    SocketError.HostUnreachable or SocketError.NetworkUnreachable)
                {
                    // Windows 会把「发往无人监听端口的 UDP 包」返回的 ICMP 不可达
                    // 以 WSAECONNRESET 的形式抛给下一次 ReceiveFrom。
                    // 打洞时向候选端口（大概率没人监听）发探针是常态，旧实现把它当
                    // 致命错误直接结束接收循环——之后再也收不到对端 ACK，打洞 100% 失败，
                    // 而且日志里什么都看不到。这类 ICMP 是正常的，忽略并继续收。
                    CoreLog.Debug($"[udp] 收到 ICMP 不可达（{se.SocketErrorCode}），接收循环继续");
                    continue;
                }

                BytesReceived += result.ReceivedBytes;
                DatagramsReceived++;
                var from = (IPEndPoint)result.RemoteEndPoint;
                CoreLog.Debug($"[udp] 收到 {result.ReceivedBytes}B from {from}（本端 {LocalPort}）");

                // 单个畸形/意外数据报不能打死整条接收循环：
                // 旧实现里 ProcessDatagram 一旦抛异常就会让循环彻底退出，
                // 之后的探针/ACK/媒体帧全部收不到（表现为打洞永远不成功、或 P2P 突然失联），
                // 而日志里只有一条「未观察的任务异常」。
                try
                {
                    ProcessDatagram(buffer, result.ReceivedBytes, from);
                }
                catch (Exception ex)
                {
                    CoreLog.Debug($"[udp] 数据报处理异常（已忽略）：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException ex)
        {
            CoreLog.Debug("[udp] 接收循环因 SocketException 退出：" + ex.SocketErrorCode);
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            CoreLog.Debug("[udp] 接收循环异常退出：" + ex.Message);
        }
        finally
        {
            MarkInactive();
        }
    }

    /// <summary>同步处理一个数据报（Span 只在这里出现，避免 async 方法的 ref struct 限制）。</summary>
    private bool ProcessDatagram(byte[] buffer, int count, IPEndPoint from)
    {
        // 忽略自己发给自己的包。
        //
        // 端口预测会把对端 srflx 端口 +1..+64 全打一遍，如果本端媒体端口恰好落在这个
        // 区间（同一台机器跑两个实例、或 NAT 回环），探针会打回自己：旧逻辑「收到未知
        // 地址就钉为对端」会把 _remote 锁成自己，随后真正对端的 ACK 全被当第三方丢弃，
        // 打洞永远失败（单测 PortPrediction_... 就是这个失败）。自环包一律不参与锁对端。
        if (IsSelfEndpoint(from)) return true;

        var data = buffer.AsSpan(0, count);
        if (data.Length >= Magic.Length && data[..Magic.Length].SequenceEqual(Magic))
        {
            // RTT 探测（v1.2.50）：请求立即原样应答（带同一 tick），应答在本端算出 RTT 样本。
            // 双向都算健康证据：RTT 探测能走通就证明链路往返可达（裸探针不算的规则不受影响）。
            if (data.Length >= RttProbeSize && data[Magic.Length] is RttProbeKind or RttReplyKind)
            {
                Interlocked.Exchange(ref _lastHealthyTick, Environment.TickCount64);
                var tick = BinaryPrimitives.ReadInt64LittleEndian(data[(Magic.Length + 1)..]);
                if (data[Magic.Length] == RttProbeKind)
                {
                    var reply = new byte[RttProbeSize];
                    Array.Copy(Magic, reply, Magic.Length);
                    reply[Magic.Length] = RttReplyKind;
                    BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(Magic.Length + 1), tick);
                    var target = from;
                    _ = Task.Run(async () =>
                    {
                        try { await _socket.SendToAsync(reply, SocketFlags.None, target).ConfigureAwait(false); }
                        catch { /* 尽力而为 */ }
                    });
                }
                else
                {
                    RttMeasured?.Invoke(Math.Max(0, Environment.TickCount64 - tick));
                }
                return true;
            }

            CoreLog.Debug($"[udp] 收到探针/ACK {count}B from {from}（当前对端 {_remote?.ToString() ?? "无"}，已确认={_confirmed}）");
            // 探针（8 字节）或 ACK（9 字节）。
            //
            // 对称 NAT 的对端会从一个「候选表里没有」的端口打过来——这正是我们需要的线索：
            // 第一次收到就把它钉为对端，之后的媒体帧全部发往这个地址。
            // 但**未确认前**允许改锁：先到的可能只是一个杂包（端口扫描、旧连接残留、
            // 对称 NAT 换端口后的旧映射）。确认（收到 ACK/业务帧）之后才固定不变。
            if (_remote is null || (!_confirmed && !Equals(_remote, from)))
            {
                _remote = from;
            }
            else if (!Equals(_remote, from))
            {
                return true; // 已确认后，其它来源一律忽略（防第三方注入）
            }

            _seenPeer = true;

            if (data.Length > Magic.Length && data[Magic.Length] == 0x01)
            {
                // 对端已经收到过我们的包 → 双向都通
                _confirmed = true;
                // 这一条 ACK 同时是「对端收得到我们」的直接证据：链路健康
                Interlocked.Exchange(ref _lastHealthyTick, Environment.TickCount64);
                MarkActive();
            }

            // 学到即回：告诉对端「我看到你了，往这个地址发」。被控端是对称 NAT 时，
            // 这一回包就是它能激活的**唯一**途径（旧实现要等到 15 秒保活才回，窗口早过了）。
            ReplyProbe(from);
            return true;
        }

        // 业务分片：来源地址可能和打洞阶段锁定的不一致。
        //
        // 现场最典型的失败形态：两端各自锁到不同的地址族——被控端锁到控制端的
        // Tailscale 地址、控制端锁到被控端的局域网地址，于是双方都在发、双方都收不到，
        // HUD 显示 P2P 已连接但 0fps、光标不动。真正的身份校验在会话加密层（解密失败
        // 的帧不会进业务），所以这里不需要用来源地址做安全边界：收到业务帧就认它，
        // 并把后续发送切到该地址，让不对称的锁定自愈。
        _remote = from;

        // 对端开始发业务帧 = 它那边已经把我们钉为对端并切到了 UDP。本端跟着确认，
        // 否则会出现「对端走 UDP、本端还走中继」的单通状态。
        if (_remote is null) _remote = from;
        _seenPeer = true;
        // 业务帧本身就证明对端在往这里发数据：链路健康（保活判定用它，裸探针不算）
        Interlocked.Exchange(ref _lastHealthyTick, Environment.TickCount64);
        if (!_confirmed)
        {
            _confirmed = true;
            MarkActive();
        }

        var frame = _reassembler.Add(data);
        if (frame is not null) FrameReceived?.Invoke(frame);
        return true;
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var misses = 0;
        var lastHealthy = Interlocked.Read(ref _lastHealthyTick);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // 链路健康只认「对端 ACK / 业务帧」（见 _lastHealthyTick 注释）。
                // 旧版按 BytesReceived 判：对端打洞失败时会持续喷 8 字节裸探针到超时，
                // 把字节数一直顶上去，单向链路被误判健康 → 媒体发进黑洞 60 多秒才回落。
                // 现在 2 个周期（约 10 秒）没有健康证据就回落中继。
                var healthy = Interlocked.Read(ref _lastHealthyTick);
                if (healthy == lastHealthy) misses++; else misses = 0;
                lastHealthy = healthy;
                if (misses >= 2)
                {
                    // 链路失效：通知上层回落中继。
                    MarkInactive();
                    return;
                }
                if (_remote is not null)
                {
                    try
                    {
                        await _socket.SendToAsync(MagicAck, SocketFlags.None, _remote, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (SocketException) { return; }
                    catch (ObjectDisposedException) { return; }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>发一个加密帧：分片成 UDP 数据报。仅在 IsActive 时调用。</summary>
    public async Task SendFrameAsync(byte[] frame, CancellationToken ct = default)
    {
        if (!IsActive || _remote is null)
            throw new InvalidOperationException("P2P 通道未激活");
        var id = Interlocked.Increment(ref _msgId);
        var chunks = Fragmenter.Split(id, frame);
        // v1.2.71：发送直证（帧大小/分片数/目标）。排查单向链路时对照对端接收计数。
        CoreLog.Debug($"[udp发送] {frame.Length}B → {chunks.Count} 片 → {_remote}");
        foreach (var datagram in chunks)
        {
            await _socket.SendToAsync(datagram, SocketFlags.None, _remote, ct).ConfigureAwait(false);
            BytesSent += datagram.Length;
            DatagramsSent++;
        }
    }

    private static IEnumerable<IPAddress> LocalNetworkAddresses()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(a))
                .Take(4);
        }
        catch { return Array.Empty<IPAddress>(); }
    }

    /// <summary>
    /// 这个 endpoint 是不是本端自己（同端口 + 回环/本机地址）。
    /// 用于过滤端口预测打回自己的探针，见 ProcessDatagram 的说明。
    /// </summary>
    private bool IsSelfEndpoint(IPEndPoint ep)
    {
        if (ep.Port != LocalPort) return false;
        if (IPAddress.IsLoopback(ep.Address)) return true;
        try
        {
            foreach (var ip in LocalNetworkAddresses())
            {
                if (ip.Equals(ep.Address)) return true;
            }
        }
        catch { /* 枚举失败就只按回环判断 */ }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        if (_receiveLoop is not null) { try { await _receiveLoop.ConfigureAwait(false); } catch { } }
        if (_keepAliveLoop is not null) { try { await _keepAliveLoop.ConfigureAwait(false); } catch { } }
        if (_rttProbeLoop is not null) { try { await _rttProbeLoop.ConfigureAwait(false); } catch { } }
        try { _socket.Dispose(); } catch { /* ignore */ }
        _cts?.Dispose();
    }
}

/// <summary>把对端信令里的候选 JSON 解析成候选列表。</summary>
public static class CandidateCodec
{
    /// <summary>
    /// 打洞信令 kind —— 必须与 udp-hole-punch-server 的 SIGNAL_KINDS 白名单一致。
    /// 历史 bug：客户端用 punch-offer/punch-answer，服务端白名单里没有，
    /// 每条候选都被 bad_kind 拒绝（线上 signalsRelayed 恒为 0），打洞 100% 失败。
    /// 这两个常量被 PunchCoordinator 引用，并由单测断言在白名单内，防止回归。
    /// </summary>
    public const string KindOffer = "offer";
    public const string KindAnswer = "answer";

    /// <summary>服务端 SIGNAL_KINDS 白名单（udp-hole-punch-server/src/signaling.js）。</summary>
    public static readonly string[] ServerAllowedKinds =
        { "offer", "answer", "candidate", "renegotiate", "bye", "keepalive" };

    /// <summary>
    /// 构造本端候选的 signal data（服务端不校验结构，原样透传）。
    /// nat 字段告诉对端本端 NAT 类型，对端据此决定是否启用端口预测。缺省 unknown，老端不带该字段。
    /// </summary>
    public static object BuildOffer(
        IReadOnlyList<IceCandidate> candidates, string type = KindOffer, string nat = UdpHoleChannel.NatUnknown) => new
    {
        type,
        nat,
        candidates = candidates.Select(c => new { ip = c.Ip, port = c.Port, kind = c.Kind }).ToArray(),
    };

    public static List<IceCandidate> Parse(JsonElement data)
    {
        var result = new List<IceCandidate>();
        if (data.ValueKind != JsonValueKind.Object) return result;
        if (!data.TryGetProperty("candidates", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var ip = item.TryGetProperty("ip", out var ipE) ? ipE.GetString() : null;
            var port = item.TryGetProperty("port", out var pE) && pE.TryGetInt32(out var pv) ? pv : 0;
            var kind = item.TryGetProperty("kind", out var kE) ? kE.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(ip) && port > 0)
                result.Add(new IceCandidate(ip!, port, kind));
        }
        return result;
    }

    /// <summary>读取对端上报的 NAT 类型；缺失或非法值一律按 unknown 处理。</summary>
    public static string ReadNat(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return UdpHoleChannel.NatUnknown;
        if (!data.TryGetProperty("nat", out var n) || n.ValueKind != JsonValueKind.String) return UdpHoleChannel.NatUnknown;
        var v = n.GetString();
        return v is UdpHoleChannel.NatCone or UdpHoleChannel.NatSymmetric ? v : UdpHoleChannel.NatUnknown;
    }
}
