using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RemoteDesk.Core.Relay;

/// <summary>
/// 局域网发现报文。定长 49 字节二进制：
///   magic(8) | type(1) | deviceId(32 ASCII, 右补 0) | mediaPort(4 大端) | nonce(4)
/// 抽成公开类型是为了单测能锁住「deviceId 定长 / nonce 回填 / 大端端口」这些
/// 一旦写错就表现为「同网段死活发现不了」的细节。
/// </summary>
public readonly record struct LanMessage(byte Type, string DeviceId, int MediaPort, byte[] Nonce);

public static class LanProtocol
{
    public const int PacketSize = 49;
    public const byte TypeProbe = (byte)'P';
    public const byte TypeReply = (byte)'R';

    // 与媒体通道的 Magic 不同，避免发现包被误当成业务探针
    public static readonly byte[] Magic =
        { 0xD1, 0x5A, 0x3C, 0x7E, 0xC0, 0x4A, 0x1F, 0x93 };

    private const int DeviceIdLen = 32;

    public static byte[] Build(byte type, string deviceId, int mediaPort, ReadOnlySpan<byte> nonce)
    {
        var p = new byte[PacketSize];
        Magic.CopyTo(p, 0);
        p[8] = type;
        IdBytes(deviceId).CopyTo(p.AsSpan(9, DeviceIdLen));
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(41, 4), mediaPort);
        nonce[..4].CopyTo(p.AsSpan(45, 4));
        return p;
    }

    public static bool TryParse(ReadOnlySpan<byte> packet, out LanMessage msg)
    {
        msg = default;
        if (packet.Length != PacketSize) return false;
        if (!packet[..8].SequenceEqual(Magic)) return false;
        var type = packet[8];
        if (type != TypeProbe && type != TypeReply) return false;

        var id = System.Text.Encoding.ASCII.GetString(packet.Slice(9, DeviceIdLen)).TrimEnd('\0');
        var port = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(41, 4));
        if (port <= 0 || port > 65535) return false;
        var nonce = packet.Slice(45, 4).ToArray();
        msg = new LanMessage(type, id, port, nonce);
        return true;
    }

    private static byte[] IdBytes(string id)
    {
        var b = new byte[DeviceIdLen];
        var src = System.Text.Encoding.ASCII.GetBytes(id ?? "");
        src.AsSpan(0, Math.Min(src.Length, DeviceIdLen)).CopyTo(b);
        return b;
    }
}

/// <summary>
/// 局域网 UDP 广播发现：在同一网段内找到对端的内网 IP + 媒体端口，
/// 从而绕开公网 STUN / 信令 / 中继，直接建立 LAN UDP 通道。
///
/// 角色：
///   host  —— StartResponder：在固定端口监听 Probe，校验 deviceId 是自己后回 Reply，
///            并把 guest 的媒体 endpoint 回调给上层（上层据此发探针）。
///   guest —— DiscoverAsync：向所有网卡广播 Probe（带自己的媒体端口），收 Reply，
///            校验 deviceId + nonce 后返回 host 的媒体 endpoint。
///
/// 为什么用 UDP 广播而不是组播：组播在很多家用路由器上被禁用，广播普遍可用；
/// 发现包丢了可重发，且一旦发现成功，后续媒体走的是独立的已连通 UDP socket。
/// </summary>
public sealed class LanDiscovery : IAsyncDisposable
{
    public const int DiscoveryPort = 29876;

    private Socket? _responder;
    private CancellationTokenSource? _responderCts;
    private Task? _responderLoop;

    /// <summary>
    /// host：启动应答器。收到匹配本机的 Probe 时回 Reply，并回调对端媒体 endpoint（只处理一次）。
    /// 端口被占用会抛 SocketException，上层据此放弃 LAN 回落。
    /// </summary>
    public void StartResponder(string localDeviceId, int localMediaPort, Action<IPEndPoint> onPeer)
    {
        StopResponder();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.EnableBroadcast = true;
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        _responder = socket;
        _responderCts = new CancellationTokenSource();
        var token = _responderCts.Token;
        var id = localDeviceId;
        var mediaPort = localMediaPort;

        _responderLoop = Task.Run(async () =>
        {
            var buf = new byte[256];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    EndPoint any = new IPEndPoint(IPAddress.Any, 0);
                    var r = await socket.ReceiveFromAsync(buf.AsMemory(), SocketFlags.None, any, token)
                        .ConfigureAwait(false);
                    if (!LanProtocol.TryParse(buf.AsSpan(0, r.ReceivedBytes), out var msg)) continue;
                    if (msg.Type != LanProtocol.TypeProbe) continue;
                    if (!string.Equals(msg.DeviceId, id, StringComparison.OrdinalIgnoreCase)) continue;

                    var peer = (IPEndPoint)r.RemoteEndPoint;
                    var reply = LanProtocol.Build(LanProtocol.TypeReply, id, mediaPort, msg.Nonce);
                    try { await socket.SendToAsync(reply, SocketFlags.None, peer, token).ConfigureAwait(false); }
                    catch (SocketException) { }

                    // 通知上层向 guest 媒体端口发探针（双方互发，收到即连通）
                    onPeer(new IPEndPoint(peer.Address, msg.MediaPort));
                    return; // 单连接：处理第一个有效 Probe 后结束
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
        }, token);
    }

    /// <summary>
    /// guest：广播探测，返回 host 的媒体 endpoint；超时或没找到返回 null。
    /// </summary>
    public async Task<IPEndPoint?> DiscoverAsync(
        string targetDeviceId, int localMediaPort, TimeSpan timeout, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.EnableBroadcast = true;
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));

        var nonce = new byte[4];
        Random.Shared.NextBytes(nonce);
        var probe = LanProtocol.Build(LanProtocol.TypeProbe, targetDeviceId, localMediaPort, nonce);
        var targets = BroadcastEndpoints().ToArray();
        var buf = new byte[256];
        var deadline = DateTime.UtcNow + timeout;
        var lastSend = DateTime.MinValue;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (!linked.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                if (DateTime.UtcNow - lastSend > TimeSpan.FromMilliseconds(400))
                {
                    lastSend = DateTime.UtcNow;
                    foreach (var t in targets)
                    {
                        try { await socket.SendToAsync(probe, SocketFlags.None, t, linked.Token).ConfigureAwait(false); }
                        catch (SocketException) { }
                    }
                }

                // 每轮一次带超时的接收，避免多个 ReceiveFromAsync 抢同一个 socket
                using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                recvCts.CancelAfter(300);
                EndPoint any = new IPEndPoint(IPAddress.Any, 0);
                try
                {
                    var r = await socket.ReceiveFromAsync(buf.AsMemory(), SocketFlags.None, any, recvCts.Token)
                        .ConfigureAwait(false);
                    if (!LanProtocol.TryParse(buf.AsSpan(0, r.ReceivedBytes), out var msg)) continue;
                    if (msg.Type != LanProtocol.TypeReply) continue;
                    if (!string.Equals(msg.DeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!msg.Nonce.AsSpan().SequenceEqual(nonce)) continue;
                    var host = (IPEndPoint)r.RemoteEndPoint;
                    return new IPEndPoint(host.Address, msg.MediaPort);
                }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                {
                    continue; // 本轮没收到，继续广播
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        return null;
    }

    private static IEnumerable<IPEndPoint> BroadcastEndpoints()
    {
        var list = new List<IPEndPoint> { new(IPAddress.Broadcast, DiscoveryPort) };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    if (ip.Length != 4 || mask.Length != 4) continue;
                    var bc = new byte[4];
                    for (var i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    var ep = new IPEndPoint(new IPAddress(bc), DiscoveryPort);
                    if (!list.Contains(ep)) list.Add(ep);
                }
            }
        }
        catch { /* 网卡枚举失败就用全局广播兜底 */ }
        return list;
    }

    private void StopResponder()
    {
        try { _responderCts?.Cancel(); } catch { }
        try { _responder?.Dispose(); } catch { }
        _responderCts?.Dispose();
        _responder = null;
        _responderCts = null;
        _responderLoop = null;
    }

    public ValueTask DisposeAsync()
    {
        StopResponder();
        return ValueTask.CompletedTask;
    }
}
