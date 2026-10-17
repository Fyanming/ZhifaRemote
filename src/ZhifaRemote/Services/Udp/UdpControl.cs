using System.Text;

namespace ZhifaRemote.Services.Udp;

public enum UdpControlKind
{
    Data = 0,
    SignalHello = 1,
    RelayJoin = 2,
    PunchRequest = 3,
    PunchResponse = 4
}

/// <summary>UDP 层控制消息编解码，与协调服务端保持一致（0x50 0x41 | kind | utf8）。</summary>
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
        return new UdpControl(kind, Encoding.UTF8.GetString(data, 3, data.Length - 3));
    }
}
