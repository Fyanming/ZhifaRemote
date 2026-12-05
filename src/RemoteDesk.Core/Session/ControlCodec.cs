using System.Buffers.Binary;
using RemoteDesk.Core.Protocol;

namespace RemoteDesk.Core.Session;

public enum MouseButtonKind : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

public enum InputEventKind
{
    MouseMove,
    MouseButtonDown,
    MouseButtonUp,
    MouseWheel,
    KeyDown,
    KeyUp,
}

/// <summary>
/// 一条输入事件。坐标一律是「归一化到 0..65535 的虚拟桌面坐标」，
/// 这样对端是多显示器、不同 DPI 时也能正确落点，不需要传分辨率。
/// </summary>
public readonly struct InputEvent
{
    public InputEventKind Kind { get; init; }
    public ushort X { get; init; }
    public ushort Y { get; init; }
    public MouseButtonKind Button { get; init; }
    public short WheelDelta { get; init; }
    public ushort VirtualKey { get; init; }
    public ushort ScanCode { get; init; }
    public byte Modifiers { get; init; }
}

/// <summary>
/// 控制帧编解码。用紧凑二进制而不是 JSON：
/// 鼠标移动 60 Hz，一条 JSON 约 80 字节，二进制只要 5 字节，
/// 差 16 倍；而且 JSON 序列化在 60 Hz 下的 GC 压力不可忽视。
/// </summary>
public static class ControlCodec
{
    /// <summary>归一化坐标：把像素坐标映射到 0..65535（MOUSEEVENTF_ABSOLUTE 的取值空间）。</summary>
    public static ushort Normalize(int pixel, int extent)
    {
        if (extent <= 1) return 0;
        var v = (long)pixel * 65535 / (extent - 1);
        return (ushort)Math.Clamp(v, 0, 65535);
    }

    public static int Denormalize(ushort norm, int extent)
    {
        if (extent <= 1) return 0;
        var v = (long)norm * (extent - 1) / 65535;
        return (int)Math.Clamp(v, 0, extent - 1);
    }

    public static byte[] Encode(InputEvent e)
    {
        switch (e.Kind)
        {
            case InputEventKind.MouseMove:
            {
                var buf = new byte[5];
                buf[0] = (byte)ControlCode.MouseMove;
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1), e.X);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3), e.Y);
                return buf;
            }
            case InputEventKind.MouseButtonDown:
            case InputEventKind.MouseButtonUp:
            {
                var buf = new byte[7];
                buf[0] = (byte)ControlCode.MouseButton;
                buf[1] = (byte)e.Button;
                buf[2] = (byte)(e.Kind == InputEventKind.MouseButtonDown ? 1 : 0);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3), e.X);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(5), e.Y);
                return buf;
            }
            case InputEventKind.MouseWheel:
            {
                var buf = new byte[7];
                buf[0] = (byte)ControlCode.MouseWheel;
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(1), e.WheelDelta);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3), e.X);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(5), e.Y);
                return buf;
            }
            case InputEventKind.KeyDown:
            case InputEventKind.KeyUp:
            {
                var buf = new byte[8];
                buf[0] = (byte)ControlCode.KeyEvent;
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1), e.VirtualKey);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3), e.ScanCode);
                buf[5] = e.Modifiers;
                buf[6] = (byte)(e.Kind == InputEventKind.KeyDown ? 1 : 0);
                buf[7] = 0; // 保留
                return buf;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(e), "未知输入事件类型");
        }
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out InputEvent ev, out ControlCode code)
    {
        ev = default;
        code = ControlCode.MouseMove;
        if (payload.Length < 1) return false;
        code = (ControlCode)payload[0];

        switch (code)
        {
            case ControlCode.MouseMove:
                if (payload.Length < 5) return false;
                ev = new InputEvent
                {
                    Kind = InputEventKind.MouseMove,
                    X = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]),
                    Y = BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]),
                };
                return true;

            case ControlCode.MouseButton:
                if (payload.Length < 7) return false;
                ev = new InputEvent
                {
                    Kind = payload[2] == 1 ? InputEventKind.MouseButtonDown : InputEventKind.MouseButtonUp,
                    Button = (MouseButtonKind)payload[1],
                    X = BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]),
                    Y = BinaryPrimitives.ReadUInt16LittleEndian(payload[5..]),
                };
                return true;

            case ControlCode.MouseWheel:
                if (payload.Length < 7) return false;
                ev = new InputEvent
                {
                    Kind = InputEventKind.MouseWheel,
                    WheelDelta = BinaryPrimitives.ReadInt16LittleEndian(payload[1..]),
                    X = BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]),
                    Y = BinaryPrimitives.ReadUInt16LittleEndian(payload[5..]),
                };
                return true;

            case ControlCode.KeyEvent:
                if (payload.Length < 8) return false;
                ev = new InputEvent
                {
                    Kind = payload[6] == 1 ? InputEventKind.KeyDown : InputEventKind.KeyUp,
                    VirtualKey = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]),
                    ScanCode = BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]),
                    Modifiers = payload[5],
                };
                return true;

            default:
                return false;
        }
    }

    public static byte[] Capabilities(Capability flags)
    {
        var buf = new byte[5];
        buf[0] = (byte)ControlCode.Capabilities;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), (uint)flags);
        return buf;
    }

    public static byte[] QualityHint(byte level) => new[] { (byte)ControlCode.QualityHint, level };

    public static byte[] ViewerMode(bool on) => new[] { (byte)ControlCode.ViewerMode, (byte)(on ? 1 : 0) };

    public static byte[] ViewerNotice(byte reason) => new[] { (byte)ControlCode.ViewerNotice, reason };

    /// <summary>
    /// 鼠标按键位掩码：bit0 左 / bit1 右 / bit2 中 / bit3 X1 / bit4 X2。
    /// 控制端每 500ms 报一次"本地真实按着的键"；被控端发现自己按着的比它多，
    /// 就主动补一次抬起。这是拖拽卡死的兜底——正常路径靠单击抬起，这条线只负责纠偏。
    /// </summary>
    public static byte[] MouseState(byte mask) => new[] { (byte)ControlCode.MouseState, mask };

    /// <summary>输入诊断开关：被控端据此开始/停止回传本机真实按键状态。</summary>
    public static byte[] InputProbe(bool on) => new[] { (byte)ControlCode.InputProbe, (byte)(on ? 1 : 0) };

    /// <summary>
    /// 光标帧。位置走帧内坐标（相对虚拟桌面左上角），图标是可选 PNG。
    ///
    /// 布局：code(1) + flags(1) + x(4) + y(4) + w(2) + h(2) [+ iconLen(4) + PNG] [+ hotX(1) + hotY(1)]
    /// flags: bit0=visible，bit1=带图标，bit2=带热点。
    ///
    /// 图标只在"刚出现"和低频兜底时带，位置帧只有十几个字节——
    /// 高频满屏飞也才 1.2KB/s，不会像以前那样把带宽和编码预算全吃光。
    ///
    /// 热点（v1.2.37）：x,y 是精灵**左上角**（已扣掉热点），控制端做本地光标预测时
    /// 需要知道箭头尖端在精灵内的位置，才能把精灵画在本机指针正下方。
    /// 老端发来的帧没有这 2 字节，解析后 HotX/HotY 为 -1，控制端按 0,0 兜底；老控制端
    /// 收到新帧时尾部多出的 2 字节被忽略——双向兼容。
    /// </summary>
    public static byte[] Cursor(int x, int y, ushort w, ushort h, bool visible, byte[]? icon, int hotX = -1, int hotY = -1)
    {
        var hasIcon = icon is { Length: > 0 };
        var hasHot = hotX >= 0 && hotY >= 0;
        var buf = new byte[14 + (hasIcon ? 4 + icon!.Length : 0) + (hasHot ? 2 : 0)];
        buf[0] = (byte)ControlCode.Cursor;
        buf[1] = (byte)((visible ? 1 : 0) | (hasIcon ? 2 : 0) | (hasHot ? 4 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(2), x);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(6), y);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10), w);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12), h);
        if (hasIcon)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(14), icon!.Length);
            icon.CopyTo(buf, 18);
        }
        if (hasHot)
        {
            buf[^2] = (byte)Math.Clamp(hotX, 0, 255);
            buf[^1] = (byte)Math.Clamp(hotY, 0, 255);
        }
        return buf;
    }

    /// <summary>
    /// 请求被控端立刻回报一帧当前光标位置（v1.2.46）。
    /// 控制端停手、结束本地预测前发一次，用精确的最终位置校正，避免「跳一下」。
    /// </summary>
    public static byte[] CursorQuery() => new[] { (byte)ControlCode.CursorQuery };

    /// <summary>判断是不是光标同步请求。</summary>
    public static bool IsCursorQuery(ReadOnlySpan<byte> payload)
        => payload.Length >= 1 && payload[0] == (byte)ControlCode.CursorQuery;

    /// <summary>
    /// 虚拟屏配置帧（v1.2.60）：13 字节。w/h 为目标分辨率（0=跟随当前，不改动），
    /// scale 为 DPI 缩放百分比（0=跟随当前）。控制端「控制」菜单下发，被控端
    /// 持久化并即时重建画面管线。
    /// </summary>
    public static byte[] VdConfig(int width, int height, int scalePercent)
    {
        var buf = new byte[13];
        buf[0] = (byte)ControlCode.VdConfig;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(5), height);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(9), scalePercent);
        return buf;
    }

    public static bool TryDecodeVdConfig(ReadOnlySpan<byte> payload, out int width, out int height, out int scalePercent)
    {
        width = height = scalePercent = 0;
        if (payload.Length < 13 || payload[0] != (byte)ControlCode.VdConfig) return false;
        width = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(1, 4));
        height = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(5, 4));
        scalePercent = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(9, 4));
        return width >= 0 && height >= 0 && scalePercent >= 0 && scalePercent <= 400;
    }

    /// <summary>延迟探测帧：10 字节。pong 原样带回 token，发送端据此配对算 RTT。</summary>
    public static byte[] LatencyProbe(bool pong, ulong token)
    {
        var buf = new byte[10];
        buf[0] = (byte)ControlCode.LatencyProbe;
        buf[1] = (byte)(pong ? 1 : 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(2), token);
        return buf;
    }

    /// <summary>
    /// 被控端的输入状态通知。reason 取值见 <see cref="HostNoticeReason"/>，
    /// text 是给用户看的一句话（被控端已按自己的语言生成，控制端原样显示）。
    /// </summary>
    public static byte[] HostNotice(byte reason, string text)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(text ?? "");
        // 按字符数截断而不是按字节硬切：硬切会把一个汉字切成半个，解码后末尾出现乱码
        if (text is { Length: > 200 }) body = System.Text.Encoding.UTF8.GetBytes(text[..200]);
        var buf = new byte[2 + body.Length];
        buf[0] = (byte)ControlCode.HostNotice;
        buf[1] = reason;
        body.CopyTo(buf, 2);
        return buf;
    }

    public static bool TryDecodeHostNotice(ReadOnlySpan<byte> payload, out byte reason, out string text)
    {
        reason = 0;
        text = "";
        if (payload.Length < 2 || payload[0] != (byte)ControlCode.HostNotice) return false;
        reason = payload[1];
        text = System.Text.Encoding.UTF8.GetString(payload[2..]);
        return true;
    }

    /// <summary>被控端输入通知的原因码。</summary>
    public static class HostNoticeReason
    {
        /// <summary>注入恢复正常。</summary>
        public const byte Ok = 0;
        /// <summary>前台窗口属于管理员权限进程，本进程未提权，注入被 UIPI 静默丢弃。</summary>
        public const byte ForegroundElevated = 1;
        /// <summary>锁屏或 UAC 确认界面（安全桌面），任何用户态注入都进不去。</summary>
        public const byte SecureDesktop = 2;
        /// <summary>
        /// 被控端进程自身是普通权限。注入普通窗口可用，但管理员窗口一律被 UIPI 拦截，
        /// 且控制端一些系统级操作无法正常落地。需要以管理员身份重启被控端。
        /// </summary>
        public const byte HostNotElevated = 3;
    }

    public static bool TryDecodeLatencyProbe(ReadOnlySpan<byte> payload, out bool pong, out ulong token)
    {
        pong = false;
        token = 0;
        if (payload.Length < 10 || payload[0] != (byte)ControlCode.LatencyProbe) return false;
        pong = payload[1] == 1;
        token = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(2, 8));
        return true;
    }

    /// <summary>解析光标帧。老端不认这个 code，走不到这里，天然兼容。</summary>
    public static bool TryDecodeCursor(ReadOnlySpan<byte> payload, out CursorFrame frame)
    {
        frame = default;
        if (payload.Length < 14 || payload[0] != (byte)ControlCode.Cursor) return false;
        var flags = payload[1];
        var visible = (flags & 1) != 0;
        var hasIcon = (flags & 2) != 0;
        var hasHot = (flags & 4) != 0;
        var x = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(2, 4));
        var y = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(6, 4));
        var w = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(10, 2));
        var h = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(12, 2));

        // 热点跟在图标后面；图标区被截断时位置到不了尾部，热点按"没有"处理（兜底 0,0）
        var tail = 14;
        byte[]? icon = null;
        if (hasIcon && payload.Length >= 18)
        {
            var iconLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(14, 4));
            if (iconLen > 0 && payload.Length >= 18 + iconLen)
            {
                icon = payload.Slice(18, iconLen).ToArray();
                tail = 18 + iconLen;
            }
            else
            {
                tail = payload.Length;
            }
        }

        var hotX = -1;
        var hotY = -1;
        if (hasHot && payload.Length >= tail + 2)
        {
            hotX = payload[tail];
            hotY = payload[tail + 1];
        }

        frame = new CursorFrame(x, y, w, h, visible, icon, hotX, hotY);
        return true;
    }

    /// <summary>一条光标消息：屏幕坐标 + 尺寸 + 可见性 + 可选图标 + 热点（老端为 -1）。</summary>
    public readonly record struct CursorFrame(
        int X, int Y, ushort Width, ushort Height, bool Visible, byte[]? IconPng, int HotX = -1, int HotY = -1);

    public static byte ButtonBit(MouseButtonKind kind) => kind switch
    {
        MouseButtonKind.Left => 1,
        MouseButtonKind.Right => 2,
        MouseButtonKind.Middle => 4,
        MouseButtonKind.X1 => 8,
        _ => 16,
    };

    public static byte[] Bye(CloseReason reason) => new[] { (byte)ControlCode.SessionBye, (byte)reason };

    public static byte[] ClipboardText(string text)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(text ?? "");
        var buf = new byte[1 + body.Length];
        buf[0] = (byte)ControlCode.ClipboardText;
        body.CopyTo(buf, 1);
        return buf;
    }
}
