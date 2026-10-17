using System.Collections.Concurrent;
using System.Net;
using LiteNetLib;

namespace PaperAxe.Server.Signaling;

/// <summary>一台在线设备在服务端的内存视图。</summary>
public sealed class OnlinePeer
{
    public string DeviceCode { get; set; } = "";
    public long UserId { get; set; }
    public string Name { get; set; } = "";
    public bool HasLinkPassword { get; set; }

    /// <summary>WebSocket 信令会话。</summary>
    public SignalSession? Session { get; set; }

    /// <summary>该设备在 UDP 层的连接（用于获取公网端点与中继）。</summary>
    public NetPeer? Net { get; set; }

    /// <summary>服务端观测到的公网 UDP 端点，打洞时提供给对端。</summary>
    public IPEndPoint? PublicEndpoint { get; set; }
}

/// <summary>在线设备注册表（线程安全），以设备码为主键。</summary>
public sealed class PeerRegistry
{
    private readonly ConcurrentDictionary<string, OnlinePeer> _peers = new();

    public OnlinePeer Register(OnlinePeer peer)
    {
        _peers[peer.DeviceCode] = peer;
        return peer;
    }

    public OnlinePeer? Find(string deviceCode)
        => _peers.TryGetValue(deviceCode, out var peer) ? peer : null;

    public void Unregister(string deviceCode, SignalSession? expected = null)
    {
        if (!_peers.TryGetValue(deviceCode, out var peer)) return;
        if (expected is not null && !ReferenceEquals(peer.Session, expected)) return;
        _peers.TryRemove(deviceCode, out _);
    }

    public IReadOnlyList<OnlinePeer> ByUser(long userId)
        => _peers.Values.Where(p => p.UserId == userId).ToArray();
}
