using System.Collections.Concurrent;
using System.Net;
using LiteNetLib;

namespace ZhifaRemote.Services.Udp;

/// <summary>
/// LiteNetLib 传输层封装：统一管理本机 UDP 端口、连接建立、收发与打洞探测。
/// 一条 <see cref="UdpConnection"/> 代表一个 UDP 对端（可能是 P2P 直连，也可能是中继）。
/// </summary>
public sealed class UdpTransport : IDisposable
{
    private readonly EventBasedNetListener _listener = new();
    private readonly NetManager _manager;
    private readonly ConcurrentDictionary<NetPeer, UdpConnection> _connections = new();
    private readonly ConcurrentDictionary<string, byte> _outgoing = new();
    private CancellationTokenSource? _pollCts;

    /// <summary>被动接入（被控端接受远控端的打洞连接）。</summary>
    public event Action<UdpConnection>? IncomingConnection;

    /// <summary>主动连接成功（远控端打洞成功或连上中继）。</summary>
    public event Action<UdpConnection>? OutgoingConnected;

    /// <summary>连接断开。</summary>
    public event Action<UdpConnection>? Disconnected;

    /// <summary>未连接消息（打洞协调使用）。</summary>
    public event Action<IPEndPoint, byte[]>? UnconnectedReceived;

    public UdpTransport()
    {
        _listener.ConnectionRequestEvent += OnConnectionRequest;
        _listener.PeerConnectedEvent += OnPeerConnected;
        _listener.NetworkReceiveEvent += OnNetworkReceive;
        _listener.NetworkReceiveUnconnectedEvent += OnUnconnectedReceive;
        _listener.PeerDisconnectedEvent += OnPeerDisconnected;
        _manager = new NetManager(_listener)
        {
            AutoRecycle = true,
            UpdateTime = 15,
            ChannelsCount = 2,
            UnconnectedMessagesEnabled = true,
            EnableStatistics = false
        };
    }

    public int LocalPort { get; private set; }
    public bool IsRunning => _manager.IsRunning;

    public void Start(int port)
    {
        if (_manager.IsRunning) return;
        _manager.Start(port);
        LocalPort = _manager.LocalPort;
        _pollCts = new CancellationTokenSource();
        _ = Task.Run(() => PollLoopAsync(_pollCts.Token));
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _manager.PollEvents();
                await Task.Delay(15, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        // 打洞与中继统一放行，身份在应用层握手时确认
        var key = request.Data?.GetString() ?? "";
        if (key is ConnectionKeys.Peer or ConnectionKeys.Relay or ConnectionKeys.Signal) request.Accept();
        else request.Reject();
    }

    private void OnPeerConnected(NetPeer peer)
    {
        var connection = new UdpConnection(peer);
        _connections[peer] = connection;

        // 主动/被动不能靠 ConnectionState 判断：LiteNetLib 在主动方连接成功时该值并非 Outgoing。
        // 以「本端是否曾向该端点发起过连接」为准。
        var endpoint = new IPEndPoint(peer.Address, peer.Port).ToString();
        if (_outgoing.TryRemove(endpoint, out _))
        {
            OutgoingConnected?.Invoke(connection);
        }
        else
        {
            IncomingConnection?.Invoke(connection);
        }
    }

    private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
        if (!_connections.TryGetValue(peer, out var connection)) return;
        connection.RaiseReceived(reader.GetRemainingBytes());
    }

    private void OnUnconnectedReceive(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
    {
        UnconnectedReceived?.Invoke(remoteEndPoint, reader.GetRemainingBytes());
    }

    private void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        if (_connections.TryRemove(peer, out var connection))
        {
            connection.RaiseClosed();
            Disconnected?.Invoke(connection);
        }
    }

    /// <summary>发起连接（打洞或中继）。结果通过 OutgoingConnected 事件返回。</summary>
    public void Connect(IPEndPoint endpoint, string key)
    {
        _outgoing[endpoint.ToString()] = 0;
        _manager.Connect(endpoint, key);
    }

    public void SendUnconnected(byte[] data, IPEndPoint target)
        => _manager.SendUnconnectedMessage(data, target);

    public void Stop()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
        if (_manager.IsRunning) _manager.Stop();
    }

    public void Dispose()
    {
        Stop();
        _manager.Stop();
    }
}

/// <summary>UDP 连接使用的握手 key，用于区分通道用途。</summary>
public static class ConnectionKeys
{
    public const string Peer = "pa-peer";
    public const string Relay = "pa-relay";
    public const string Signal = "pa-signal";
}

/// <summary>单个 UDP 对端的收发通道。</summary>
public sealed class UdpConnection
{
    private readonly NetPeer _peer;

    internal UdpConnection(NetPeer peer) => _peer = peer;

    public IPEndPoint RemoteEndPoint => new(_peer.Address, _peer.Port);

    public event Action<byte[]>? Received;
    public event Action? Closed;

    /// <summary>可靠发送（LiteNetLib 自动分片，适合屏幕帧 / 文件）。</summary>
    public void Send(byte[] data)
        => _peer.Send(data, 0, data.Length, DeliveryMethod.ReliableOrdered);

    /// <summary>不可靠发送（适合鼠标移动、音频等可丢数据）。</summary>
    public void SendUnreliable(byte[] data)
        => _peer.Send(data, 0, data.Length, DeliveryMethod.Sequenced);

    internal void RaiseReceived(byte[] data)
    {
        if (data.Length > 0) Received?.Invoke(data);
    }

    internal void RaiseClosed() => Closed?.Invoke();

    public void Close()
    {
        try
        {
            _peer.Disconnect();
        }
        catch
        {
            // 已断开
        }
    }
}
