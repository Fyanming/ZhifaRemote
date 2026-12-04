using System.Buffers.Binary;
using System.Text;

namespace RemoteDesk.App.Media;

/// <summary>
/// 终端通道的线格式。
///
/// 不复用 Control 通道：终端是字节流（含大量不可打印字符），
/// 塞进 JSON 或控制帧会让「二进制透传」变得非常绕。
/// 直接用 FrameType.Terminal + streamId 区分「shell 通道 / 重定向通道」。
///
/// 载荷布局（首字节为子类型）：
///   0x01 Open      : u16 cols, u16 rows, u8 shellType(0=powershell,1=cmd,2=wsl)
///   0x02 Data      : bytes[]   —— 原始输出/输入，双向复用同一子类型
///   0x03 Resize    : u16 cols, u16 rows
///   0x04 Exit      : i32 exitCode
///   0x05 Ack       : u32 consumedBytes —— 流控确认，防被控端输出把内存打满
/// </summary>
public static class TerminalCodec
{
    public const byte Open = 0x01;
    public const byte Data = 0x02;
    public const byte Resize = 0x03;
    public const byte Exit = 0x04;
    public const byte Ack = 0x05;

    /// <summary>
    /// 会话级命令（不是终端内容）。目前只有「设置画质」：
    /// 首字节 0x10，第二字节为档位 0/1/2。
    ///
    /// 放在这个协议里而不是新开一种帧类型，是因为它同样跑在控制流上、
    /// 同样需要可靠有序；为一条两字节的命令扩协议不值得。
    /// 独立 streamId（0x03）保证不会和终端数据混在一起。
    /// </summary>
    public const byte SetQuality = 0x10;

    public enum ShellKind : byte
    {
        PowerShell = 0,
        Cmd = 1,
        Wsl = 2,
    }

    public static byte[] BuildOpen(ushort cols, ushort rows, ShellKind shell)
    {
        var buf = new byte[6];
        buf[0] = Open;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1), cols);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3), rows);
        buf[5] = (byte)shell;
        return buf;
    }

    public static byte[] BuildData(ReadOnlySpan<byte> chunk)
    {
        var buf = new byte[chunk.Length + 1];
        buf[0] = Data;
        chunk.CopyTo(buf.AsSpan(1));
        return buf;
    }

    public static byte[] BuildResize(ushort cols, ushort rows)
    {
        var buf = new byte[5];
        buf[0] = Resize;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1), cols);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3), rows);
        return buf;
    }

    public static byte[] BuildExit(int code)
    {
        var buf = new byte[5];
        buf[0] = Exit;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1), code);
        return buf;
    }

    public static byte[] BuildAck(uint consumed)
    {
        var buf = new byte[5];
        buf[0] = Ack;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), consumed);
        return buf;
    }

    public static bool TryParse(ReadOnlySpan<byte> payload, out byte kind, out ReadOnlySpan<byte> body,
        out ushort a, out ushort b)
    {
        kind = 0; body = default; a = 0; b = 0;
        if (payload.Length < 1) return false;

        kind = payload[0];
        body = payload[1..];

        switch (kind)
        {
            case Open:
                if (payload.Length < 6) return false;
                a = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]);
                b = BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]);
                return true;

            case Resize:
                if (payload.Length < 5) return false;
                a = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]);
                b = BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]);
                return true;

            case Data:
            case Ack:
            case Exit:
                return true;
        }
        return false;
    }
}
