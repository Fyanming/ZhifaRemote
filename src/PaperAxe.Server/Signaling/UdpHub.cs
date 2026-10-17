using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;

namespace PaperAxe.Server.Signaling;

/// <summary>
/// UDP 层枢纽，承担三件事：
/// 1. 打洞协调——记录双方公网端点并互相告知，促成 P2P 直连；
/// 2. 中继转发——打洞失败时原样转发密文，服务端无法解密；
/// 3. 端点登记——为已连接信令的设备保存公网 UDP 端点。
/// </summary>
public sealed class UdpHub : IDisposable
{
    public const string SignalKey = "pa-signal";
    public const string RelayKey = "pa-relay";

    private static readonly TimeSpan PunchLifetime = TimeSpan.FromMinutes(3);

    private readonly EventBasedNetListener _listener = new();
    private readonly NetManager _manager;
    private readonly PeerRegistry _registry;

    /// <summary>已绑定设备码的信令连接。</summary>
    private readonly ConcurrentDictionary<NetPeer, string> _signalByPeer = new();

    /// <summary>中继会话：sessionId -> 两端。</summary>
    private readonly ConcurrentDictionary<string, RelaySlot> _relay = new();

    /// <summary>中继 peer -> 所属会话。</summary>
    private readonly ConcurrentDictionary<NetPeer, string> _relaySessionByPeer = new();

    /// <summary>打洞等候区：令牌 -> 已上报的端点。</summary>
    private readonly ConcurrentDictionary<string, PunchWait> _punchWaits = new();

    private int _pollTick;

    public UdpHub(PeerRegistry registry)
    {
        _registry = registry;
        _listener.ConnectionRequestEvent += OnConnectionRequest;
        _listener.NetworkReceiveEvent += OnNetworkReceive;
        _listener.NetworkReceiveUnconnectedEvent += OnUnconnectedReceive;
        _listener.PeerDisconnectedEvent += OnPeerDisconnected;
        _manager = new NetManager(_listener)
        {
            AutoRecycle = true,
            UpdateTime = 15,
            ChannelsCount = 2,
            UnconnectedMessagesEnabled = true
        };
    }

    public bool IsRunning => _manager.IsRunning;

    public void Start(int port) => _manager.Start(port);

    public void Poll()
    {
        _manager.PollEvents();
        if (Interlocked.Increment(ref _pollTick) % 400 == 0) PrunePunchWaits();
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        var key = request.Data.GetString();
        if (key is SignalKey or RelayKey) request.Accept();
        else request.Reject();
    }

    // 打洞协调：两端各自上报令牌后，互相告知对方的公网端点
    private void OnUnconnectedReceive(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
    {
        var data = reader.GetRemainingBytes();
        if (UdpControl.TryParse(data) is not { Kind: UdpControlKind.PunchRequest } request) return;
        if (string.IsNullOrWhiteSpace(request.Text)) return;

        var slot = _punchWaits.GetOrAdd(request.Text, _ => new PunchWait());
        IPEndPoint? a = null;
        IPEndPoint? b = null;
        lock (slot)
        {
            slot.TouchedAt = DateTimeOffset.UtcNow;
            if (slot.First is null || slot.First.Equals(remoteEndPoint))
            {
                slot.First = remoteEndPoint;
            }
            else if (slot.Second is null || slot.Second.Equals(remoteEndPoint))
            {
                slot.Second = remoteEndPoint;
            }
            else
            {
                return; // 同一令牌只服务两台设备
            }

            if (slot.First is not null && slot.Second is not null && !slot.Notified)
            {
                a = slot.First;
                b = slot.Second;
                slot.Notified = true;
            }
        }

        if (a is not null && b is not null)
        {
            // 任一侧源地址不可公网路由（例如经 frp / nps 等应用层 UDP 转发接入，源地址被改写为转发器本机地址），
            // 则双方都打不通，直接下发不可打洞标记，让两端立刻走服务端中继，省掉打洞超时等待。
            var punchable = IsPubliclyRoutable(a.Address) && IsPubliclyRoutable(b.Address);
            SendPunchResponse(a, punchable ? b : null, request.Text);
            SendPunchResponse(b, punchable ? a : null, request.Text);
        }
    }

    private void SendPunchResponse(IPEndPoint target, IPEndPoint? peer, string token)
    {
        var endpoint = peer is null ? "-|-" : $"{peer.Address}|{peer.Port}";
        var payload = UdpControl.Encode(UdpControlKind.PunchResponse, $"{token}|{endpoint}");
        _manager.SendUnconnectedMessage(payload, target);
    }

    /// <summary>判断地址是否可在公网路由。回环、私有网段、链路本地与 CGNAT 地址均无法作为打洞端点。</summary>
    internal static bool IsPubliclyRoutable(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !address.Equals(IPAddress.IPv6Any)
                && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6Multicast;
        }
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;

        var b = address.GetAddressBytes();
        if (b[0] == 0 || b[0] == 10 || b[0] >= 224) return false;
        if (b[0] == 127) return false;
        if (b[0] == 169 && b[1] == 254) return false;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
        if (b[0] == 192 && b[1] == 168) return false;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
        return true;
    }

    private void PrunePunchWaits()
    {
        var cutoff = DateTimeOffset.UtcNow - PunchLifetime;
        foreach (var pair in _punchWaits)
        {
            if (pair.Value.TouchedAt < cutoff) _punchWaits.TryRemove(pair.Key, out _);
        }
    }

    private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
        var data = reader.GetRemainingBytes();
        if (data.Length == 0) return;

        // 信令连接：首个包声明设备码后不再承载业务数据
        if (_signalByPeer.ContainsKey(peer)) return;

        if (UdpControl.TryParse(data) is not { } message)
        {
            ForwardRelay(peer, data);
            return;
        }

        switch (message.Kind)
        {
            case UdpControlKind.SignalHello:
                BindSignalPeer(peer, message.Text);
                break;
            case UdpControlKind.RelayJoin:
                BindRelayPeer(peer, message.Text);
                break;
            default:
                ForwardRelay(peer, data);
                break;
        }
    }

    private void BindSignalPeer(NetPeer peer, string deviceCode)
    {
        if (string.IsNullOrWhiteSpace(deviceCode)) return;
        _signalByPeer[peer] = deviceCode;
        var online = _registry.Find(deviceCode);
        if (online is null) return;
        online.Net = peer;
        online.PublicEndpoint = new IPEndPoint(peer.Address, peer.Port);
    }

    private void BindRelayPeer(NetPeer peer, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var slot = _relay.GetOrAdd(sessionId, _ => new RelaySlot());
        lock (slot)
        {
            if (slot.First is null) slot.First = peer;
            else if (slot.Second is null) slot.Second = peer;
            else return;
        }
        _relaySessionByPeer[peer] = sessionId;
    }

    private void ForwardRelay(NetPeer from, byte[] data)
    {
        if (!_relaySessionByPeer.TryGetValue(from, out var sessionId)) return;
        if (!_relay.TryGetValue(sessionId, out var slot)) return;

        NetPeer? target;
        lock (slot)
        {
            target = ReferenceEquals(slot.First, from) ? slot.Second : slot.First;
        }
        if (target is null) return;
        target.Send(data, 0, data.Length, DeliveryMethod.ReliableOrdered);
    }

    private void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        if (_signalByPeer.TryRemove(peer, out var deviceCode))
        {
            var online = _registry.Find(deviceCode);
            if (online?.Net is not null && ReferenceEquals(online.Net, peer))
            {
                online.Net = null;
                online.PublicEndpoint = null;
            }
        }

        if (_relaySessionByPeer.TryRemove(peer, out var sessionId) && _relay.TryRemove(sessionId, out var slot))
        {
            NetPeer? other;
            lock (slot)
            {
                other = ReferenceEquals(slot.First, peer) ? slot.Second : slot.First;
            }
            if (other is not null)
            {
                _relaySessionByPeer.TryRemove(other, out _);
                other.Disconnect();
            }
        }
    }

    public void Stop()
    {
        if (_manager.IsRunning) _manager.Stop();
    }

    public void Dispose()
    {
        Stop();
        _manager.Stop();
    }

    private sealed class RelaySlot
    {
        public NetPeer? First;
        public NetPeer? Second;
    }

    private sealed class PunchWait
    {
        public IPEndPoint? First;
        public IPEndPoint? Second;
        public bool Notified;
        public DateTimeOffset TouchedAt = DateTimeOffset.UtcNow;
    }
}
