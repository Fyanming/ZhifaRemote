using System.Buffers.Binary;
using System.Text;

namespace RemoteDesk.Core.Session;

/// <summary>端口映射消息类型。</summary>
public enum PortForwardOp : byte
{
    /// <summary>控制端 → 被控端：请连接本机 targetPort，streamId 即这条连接。</summary>
    Open = 1,

    /// <summary>被控端 → 控制端：连接已建立，可以发数据了。</summary>
    OpenOk = 2,

    /// <summary>被控端 → 控制端：连接失败（reason + 可读文案）。</summary>
    OpenFail = 3,

    /// <summary>双向：TCP 字节流。</summary>
    Data = 4,

    /// <summary>双向：这一条连接结束（正常关闭或对端关闭）。</summary>
    Close = 5,
}

/// <summary>端口映射失败原因码（写入 OpenFail，控制端据此给用户提示）。</summary>
public static class PortForwardFailure
{
    public const byte HostDisabled = 1;   // 被控端没有开启端口映射
    public const byte PortNotAllowed = 2; // 目标端口不在被控端白名单
    public const byte ConnectFailed = 3;  // 被控端本机该端口没人监听/拒绝连接
    public const byte TooMany = 4;        // 并发连接数超限
    public const byte BadRequest = 5;     // 请求格式不正确
    public const byte Internal = 6;       // 被控端内部错误
}

/// <summary>
/// 端口映射消息编解码。
///
/// 设计原则（协议自定义）：
///   · 复用会话帧头的 streamId 作为连接标识，payload 只放「操作 + 必要参数」，
///     一条 TCP 连接一条 streamId，天然支持并发，且不需要额外 ID 字节；
///   · 数据帧就是「opcode + 原始字节」，不打包长度——外层帧头已经有长度；
///   · 所有帧都在会话加密层之内，端口映射不会引入任何明文出口；
///   · OpenFail 带可读 UTF-8 文案，被控端说什么控制端就显示什么（同 HostNotice 的思路）。
///
/// 布局：
///   Open     : op(1) + targetPort(2, LE)
///   OpenOk   : op(1)
///   OpenFail : op(1) + reason(1) + UTF-8 文案
///   Data     : op(1) + bytes
///   Close    : op(1)
/// </summary>
public static class PortForwardCodec
{
    public static byte[] Open(ushort targetPort)
    {
        var buf = new byte[3];
        buf[0] = (byte)PortForwardOp.Open;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1), targetPort);
        return buf;
    }

    public static byte[] OpenOk() => new[] { (byte)PortForwardOp.OpenOk };

    public static byte[] OpenFail(byte reason, string message)
    {
        var body = Encoding.UTF8.GetBytes((message ?? "").Length > 300 ? message![..300] : (message ?? ""));
        var buf = new byte[2 + body.Length];
        buf[0] = (byte)PortForwardOp.OpenFail;
        buf[1] = reason;
        body.CopyTo(buf, 2);
        return buf;
    }

    public static byte[] Data(ReadOnlySpan<byte> payload)
    {
        var buf = new byte[1 + payload.Length];
        buf[0] = (byte)PortForwardOp.Data;
        payload.CopyTo(buf.AsSpan(1));
        return buf;
    }

    public static byte[] Close() => new[] { (byte)PortForwardOp.Close };

    /// <summary>解析一条端口映射消息。失败（空、未知 op、Open 缺端口）返回 false。</summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, out PortForwardMessage message)
    {
        message = default;
        if (payload.Length < 1) return false;
        var op = (PortForwardOp)payload[0];
        switch (op)
        {
            case PortForwardOp.Open:
                if (payload.Length < 3) return false;
                message = new PortForwardMessage
                {
                    Op = op,
                    TargetPort = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(1, 2)),
                };
                return true;

            case PortForwardOp.OpenOk:
                message = new PortForwardMessage { Op = op };
                return true;

            case PortForwardOp.OpenFail:
                if (payload.Length < 2) return false;
                message = new PortForwardMessage
                {
                    Op = op,
                    FailureReason = payload[1],
                    Message = payload.Length > 2 ? Encoding.UTF8.GetString(payload[2..]) : "",
                };
                return true;

            case PortForwardOp.Data:
                message = new PortForwardMessage
                {
                    Op = op,
                    // 复制一份：调用方可能在下一个数据报到来后仍持有它
                    Data = payload.Length > 1 ? payload[1..].ToArray() : Array.Empty<byte>(),
                };
                return true;

            case PortForwardOp.Close:
                message = new PortForwardMessage { Op = op };
                return true;

            default:
                return false;
        }
    }
}

/// <summary>一条端口映射消息。字段按 Op 使用：Open 用 TargetPort，OpenFail 用 FailureReason/Message，Data 用 Data。</summary>
public readonly struct PortForwardMessage
{
    public PortForwardOp Op { get; init; }
    public ushort TargetPort { get; init; }
    public byte FailureReason { get; init; }
    public string Message { get; init; }
    public byte[] Data { get; init; }
}
