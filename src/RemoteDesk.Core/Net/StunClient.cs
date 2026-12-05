using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace RemoteDesk.Core.Net;

/// <summary>
/// 极简 STUN 客户端（RFC 5389 Binding）。
///
/// 只做一件事：往 STUN 服务器发 Binding Request，从响应里读 XOR-MAPPED-ADDRESS，
/// 得到「本 socket 在公网上的 IP:端口」。打洞双方把这个地址通过信令交换，
/// 然后各自向对方同时发 UDP 包，在 NAT 上开出映射。
///
/// 关键约束：**探测用的 socket 必须就是后面打洞用的那个 socket**。
/// NAT 的映射是 (本地端口 → 公网端口)，换一个 socket 就等于换了端口，
/// 交换来的公网地址就失效了。因此这里不创建 socket，而是接收调用方传入的。
/// </summary>
public static class StunClient
{
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingSuccess = 0x0101;
    private const uint MagicCookie = 0x2112A442;
    private const ushort AttrXorMappedAddress = 0x0020;
    private const ushort AttrMappedAddress = 0x0001;

    /// <summary>
    /// 在给定 socket 上做一次 Binding 探测，返回反射出的公网端点。
    /// socket 必须已 Bind（未绑定时 SendTo 会自动绑定，但那样端口不可控）。
    /// </summary>
    public static async Task<IPEndPoint?> QueryAsync(
        Socket socket, string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        var server = await ResolveAsync(host, port, ct).ConfigureAwait(false);

        var txid = new byte[12];
        RandomNumberGeneratorFill(txid);

        var request = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(0, 2), BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2, 2), 0); // 无属性
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4, 4), MagicCookie);
        txid.CopyTo(request, 8);

        var buffer = new byte[512];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        for (var attempt = 0; attempt < 3 && !cts.IsCancellationRequested; attempt++)
        {
            try
            {
                await socket.SendToAsync(request, SocketFlags.None, server, cts.Token).ConfigureAwait(false);
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token)
                    .ConfigureAwait(false);
                return Parse(buffer.AsSpan(0, result.ReceivedBytes), server.Address);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 单次超时：重试（STUN 无状态，重发同 txid 是允许的）
            }
            catch (SocketException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>解析 Binding Success Response，优先 XOR-MAPPED-ADDRESS。</summary>
    internal static IPEndPoint? Parse(ReadOnlySpan<byte> msg, IPAddress serverAddress)
    {
        if (msg.Length < 20) return null;
        var type = BinaryPrimitives.ReadUInt16BigEndian(msg[..2]);
        if (type != BindingSuccess) return null;
        var cookie = BinaryPrimitives.ReadUInt32BigEndian(msg.Slice(4, 4));
        if (cookie != MagicCookie) return null;

        var magicBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(magicBytes, MagicCookie);

        var offset = 20;
        IPEndPoint? fallback = null;
        while (offset + 4 <= msg.Length)
        {
            var attr = BinaryPrimitives.ReadUInt16BigEndian(msg.Slice(offset, 2));
            var len = BinaryPrimitives.ReadUInt16BigEndian(msg.Slice(offset + 2, 2));
            var value = msg.Slice(offset + 4, len);
            offset += 4 + ((len + 3) / 4) * 4; // 属性按 4 字节对齐

            if (attr == AttrXorMappedAddress && value.Length >= 8)
            {
                // RFC 5389 §15.2：值 = 保留(1B，恒为 0) + 族(1B) + 端口(2B) + 地址(4B)。
                // 历史 bug：这里读的是 value[0]（保留位），永远不等于 0x01，于是每个真实
                // 服务器的回应都被判成「没有可用地址」——STUN 自第一版起从未成功过。
                var family = value[1];
                var port = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(value[2..4]) ^
                                    (ushort)(MagicCookie >> 16));
                if (family == 0x01) // IPv4
                {
                    var ip = new byte[4];
                    for (var i = 0; i < 4; i++) ip[i] = (byte)(value[4 + i] ^ magicBytes[i]);
                    return new IPEndPoint(new IPAddress(ip), port);
                }
            }
            else if (attr == AttrMappedAddress && value.Length >= 8 && value[1] == 0x01) // 同上：族在第二字节
            {
                var port = BinaryPrimitives.ReadUInt16BigEndian(value[2..4]);
                var ip = new IPAddress(value.Slice(4, 4));
                fallback = new IPEndPoint(ip, port);
            }
        }
        return fallback;
    }

    private static async Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var v4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                 ?? throw new SocketException((int)SocketError.HostNotFound);
        return new IPEndPoint(v4, port);
    }

    private static void RandomNumberGeneratorFill(byte[] data)
    {
        using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
        rng.GetBytes(data);
    }
}

/// <summary>候选地址：host（本机私网）或 srflx（STUN 反射公网）。</summary>
public sealed record IceCandidate(string Ip, int Port, string Kind)
{
    public string Endpoint => $"{Ip}:{Port}";
}
