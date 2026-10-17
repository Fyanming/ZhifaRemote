using System.Collections.Concurrent;
using System.Net;

namespace ZhifaRemote.Services.Udp;

/// <summary>
/// 链路建立协调器：负责打洞（P2P 直连）并在一段时间内无法打通时自动降级到服务端中继。
/// 直连与中继最终都产出同一种 <see cref="PeerLink"/>，上层无需区分。
/// </summary>
public sealed class PeerConnector : IDisposable
{
    private const int DirectTimeoutMs = 5_000;

    private readonly UdpTransport _transport;
    private readonly IPEndPoint _serverUdp;
    private readonly Func<object, Task> _sendSignal;

    private readonly ConcurrentDictionary<string, PendingSession> _sessions = new();
    private readonly ConcurrentDictionary<string, string> _upcomingDirect = new();
    private readonly ConcurrentQueue<string> _upcomingRelay = new();
    private readonly List<PeerLink> _unknownCandidates = new();
    private readonly object _unknownLock = new();
    private bool _disposed;

    public event Action<PeerLink>? LinkEstablished;

    public PeerConnector(UdpTransport transport, IPEndPoint serverUdp, Func<object, Task> sendSignal)
    {
        _transport = transport;
        _serverUdp = serverUdp;
        _sendSignal = sendSignal;
        _transport.OutgoingConnected += OnOutgoingConnected;
        _transport.IncomingConnection += OnIncomingConnection;
        _transport.UnconnectedReceived += OnUnconnectedReceived;
    }

    public UdpTransport Transport => _transport;

    /// <summary>
    /// 为一条会话开始建立链路。双方都会用同一个 <paramref name="isInitiator"/> 判定（按设备码排序），
    /// 以保证 ECDH 双向密钥方向一致。<paramref name="peerHint"/> 为信令交换到的对端公网端点。
    /// </summary>
    public void StartSession(string sessionId, string peerLabel, IPEndPoint? peerHint, bool isInitiator)
    {
        if (_disposed || string.IsNullOrEmpty(sessionId)) return;
        var session = new PendingSession
        {
            Id = sessionId,
            PeerLabel = peerLabel,
            IsInitiator = isInitiator,
            Deadline = Environment.TickCount64 + DirectTimeoutMs
        };
        _sessions[sessionId] = session;

        _transport.SendUnconnected(UdpControl.Encode(UdpControlKind.PunchRequest, sessionId), _serverUdp);
        if (peerHint is { Port: > 0 }) TryConnectDirect(session, peerHint);
        _ = WatchTimeoutAsync(session);
    }

    /// <summary>收到信令 relay.grant 后连接服务端中继通道。</summary>
    public void GrantRelay(string sessionId, int udpPort)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.Established) return;
        _upcomingRelay.Enqueue(sessionId);
        _transport.Connect(new IPEndPoint(_serverUdp.Address, udpPort), ConnectionKeys.Relay);
    }

    private async Task WatchTimeoutAsync(PendingSession session)
    {
        while (Environment.TickCount64 < session.Deadline)
        {
            await Task.Delay(200).ConfigureAwait(false);
            if (session.Established || _disposed) return;
        }
        if (!session.Established) RequestRelay(session);
    }

    /// <summary>请求服务端中继。服务端判定无法打洞时也会由 <see cref="OnUnconnectedReceived"/> 提前触发。</summary>
    private void RequestRelay(PendingSession session)
    {
        if (session.RelayRequested) return;
        session.RelayRequested = true;
        _ = _sendSignal(new { type = "relay", sessionId = session.Id });
    }

    private void OnUnconnectedReceived(IPEndPoint from, byte[] data)
    {
        if (UdpControl.TryParse(data) is not { Kind: UdpControlKind.PunchResponse } response) return;
        var parts = response.Text.Split('|');
        if (parts.Length < 3) return;
        if (!_sessions.TryGetValue(parts[0], out var session) || session.Established) return;
        // 服务端发现客户端公网端点不可路由（如走 frp 等应用层 UDP 转发）时下发 "-"，
        // 此时不必再等打洞超时，直接走中继。
        if (parts[1] == "-")
        {
            RequestRelay(session);
            return;
        }
        if (!IPAddress.TryParse(parts[1], out var address) || !int.TryParse(parts[2], out var port)) return;
        TryConnectDirect(session, new IPEndPoint(address, port));
    }

    private void TryConnectDirect(PendingSession session, IPEndPoint endpoint)
    {
        if (session.Established || session.DirectTried) return;
        session.DirectTried = true;
        _upcomingDirect[endpoint.ToString()] = session.Id;
        _transport.Connect(endpoint, ConnectionKeys.Peer);
    }

    private void OnOutgoingConnected(UdpConnection connection)
    {
        var key = connection.RemoteEndPoint.ToString();
        if (_upcomingDirect.TryRemove(key, out var sessionId) && _sessions.TryGetValue(sessionId, out var session))
        {
            AttachKnown(session, connection, isDirect: true);
            return;
        }

        if (connection.RemoteEndPoint.Equals(_serverUdp)
            && _upcomingRelay.TryDequeue(out var relaySessionId)
            && _sessions.TryGetValue(relaySessionId, out var relaySession))
        {
            // 先声明中继会话，服务端才会开始转发后续数据
            connection.Send(UdpControl.Encode(UdpControlKind.RelayJoin, relaySessionId));
            AttachKnown(relaySession, connection, isDirect: false);
        }
    }

    private void OnIncomingConnection(UdpConnection connection) => AttachUnknown(connection);

    private void AttachKnown(PendingSession session, UdpConnection connection, bool isDirect)
    {
        if (session.Established)
        {
            connection.Close();
            return;
        }

        var link = new PeerLink(connection, session.Id, session.IsInitiator, isDirect);
        lock (session) session.Candidates.Add(link);
        link.Ready += () => Establish(session, link);
        link.BeginHandshake(sendFirst: true);
    }

    /// <summary>对端主动连入但我们尚不知会话标识，只等待对方握手包再确定归属。</summary>
    private void AttachUnknown(UdpConnection connection)
    {
        var link = new PeerLink(connection, null, true, isDirect: true);
        lock (_unknownLock) _unknownCandidates.Add(link);

        link.Ready += () =>
        {
            if (link.SessionId is not { } sessionId
                || !_sessions.TryGetValue(sessionId, out var session)
                || session.Established)
            {
                link.Close();
                return;
            }

            lock (_unknownLock) _unknownCandidates.Remove(link);
            lock (session)
            {
                session.Candidates.Add(link);
            }
            Establish(session, link);
        };
        link.Closed += () =>
        {
            lock (_unknownLock) _unknownCandidates.Remove(link);
        };
        link.BeginHandshake(sendFirst: false);
    }

    private void Establish(PendingSession session, PeerLink link)
    {
        PeerLink[] others;
        lock (session)
        {
            if (session.Established)
            {
                link.Close();
                return;
            }
            session.Established = true;
            others = session.Candidates.Where(c => !ReferenceEquals(c, link)).ToArray();
        }

        foreach (var other in others) other.Close();

        link.PeerLabel = session.PeerLabel;
        _sessions.TryRemove(session.Id, out _);
        LinkEstablished?.Invoke(link);
    }

    public void AbortAll()
    {
        _sessions.Clear();
        PeerLink[] pending;
        lock (_unknownLock)
        {
            pending = _unknownCandidates.ToArray();
            _unknownCandidates.Clear();
        }
        foreach (var link in pending) link.Close();
    }

    public void Dispose()
    {
        _disposed = true;
        AbortAll();
    }

    private sealed class PendingSession
    {
        public string Id { get; init; } = "";
        public string PeerLabel { get; init; } = "对端";
        public bool IsInitiator { get; init; }
        public long Deadline { get; init; }
        public bool DirectTried { get; set; }
        public bool RelayRequested { get; set; }
        public bool Established { get; set; }
        public List<PeerLink> Candidates { get; } = new();
    }
}
