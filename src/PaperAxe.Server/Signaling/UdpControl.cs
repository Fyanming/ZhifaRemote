using System.Text;

namespace PaperAxe.Server.Signaling;

public enum UdpControlKind
{
    /// <summary>业务数据（需中继转发）。</summary>
    Data = 0,
    /// <summary>信令连接注册：携带设备码。</summary>
    SignalHello = 1,
    /// <summary>中继连接加入：携带会话 ID。</summary>
    RelayJoin = 2,
    /// <summary>打洞请求：携带会话令牌，服务端记录来源公网端点。</summary>
    PunchRequest = 3,
    /// <summary>打洞应答：携带对端公网端点。</summary>
    PunchResponse = 4
}

/// <summary>UDP 层控制消息编解码（0x50 0x41 | kind | utf8 文本）。</summary>
public readonly record struct UdpControl(UdpControlKind Kind, string Text)
{
    private const byte Magic0 = 0x50; // 'P'
    private const byte Magic1 = 0x41; // 'A'

    public static byte[] Encode(UdpControlKind kind, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var buffer = new byte[3 + payload.Length];
        buffer[0] = Magic0;
        buffer[1] = Magic1;
        buffer[2] = (byte)kind;
        payload.CopyTo(buffer, 3);
        return buffer;
    }

    public static UdpControl? TryParse(byte[] data)
    {
        if (data.Length < 3 || data[0] != Magic0 || data[1] != Magic1) return null;
        var kind = data[2] switch
        {
            1 => UdpControlKind.SignalHello,
            2 => UdpControlKind.RelayJoin,
            3 => UdpControlKind.PunchRequest,
            4 => UdpControlKind.PunchResponse,
            _ => UdpControlKind.Data
        };
        if (kind == UdpControlKind.Data) return null;
        var text = Encoding.UTF8.GetString(data, 3, data.Length - 3);
        return new UdpControl(kind, text);
    }
}
