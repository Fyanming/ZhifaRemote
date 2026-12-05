namespace RemoteDesk.Core.Protocol;

/// <summary>
/// 帧类型。数值会写进线协议，一旦发布不可更改（新增只能往后加）。
/// </summary>
public enum FrameType : byte
{
    /// <summary>握手（明文，尚未派生密钥）。</summary>
    Handshake = 1,

    /// <summary>控制指令：鼠标、键盘、剪贴板、能力协商、P2P 信令。</summary>
    Control = 2,

    /// <summary>屏幕画面（一组脏块的 JPEG）。</summary>
    Media = 3,

    /// <summary>保活。中继 120 秒无消息会断开，靠它维持。</summary>
    KeepAlive = 4,

    /// <summary>终端字节流（streamId 区分会话）。</summary>
    Terminal = 5,

    /// <summary>文件传输（streamId 区分传输实例）。</summary>
    File = 6,

    /// <summary>剪贴板独立通道（大文本走这里，避免和鼠标抢顺序）。</summary>
    Clipboard = 7,

    /// <summary>
    /// 端口映射字节流（v1.2.46，streamId = 一条本地连接）。
    /// 控制端在本机监听一个端口，把连接经会话加密通道转给被控端，
    /// 由被控端连到它本机的目标端口（只允许配置白名单里的端口）。
    /// payload 首字节是操作码，见 <c>PortForwardCodec</c>。
    /// </summary>
    PortForward = 8,

    /// <summary>
    /// 视频编码帧（v1.2.48，H.264/HEVC）。payload 是 <c>VideoPacket</c> 分片，
    /// 一个编码帧可能拆成多条消息；控制端重组后交给解码器。
    /// </summary>
    Video = 9,
}

/// <summary>控制通道内的子类型（type=Control 时 payload 首字节）。</summary>
public enum ControlCode : byte
{
    MouseMove = 0x01,
    MouseButton = 0x02,
    MouseWheel = 0x03,
    KeyEvent = 0x04,
    ClipboardText = 0x05,

    Capabilities = 0x10,
    QualityHint = 0x11,
    P2POffer = 0x12,
    P2PAnswer = 0x13,
    P2PFailed = 0x14,
    ViewerMode = 0x15,
    ViewerNotice = 0x16,

    /// <summary>控制端报告"我本地还有哪些鼠标键按着"（位掩码），用于行内纠偏。</summary>
    MouseState = 0x17,

    /// <summary>输入诊断开关：payload[1]=1 打开，被控端开始回传本机真实按键状态。</summary>
    InputProbe = 0x18,

    /// <summary>
    /// 光标位置（被控端 → 控制端）。 payload: flags(1) + x(4) + y(4) + w(2) + h(2)
    /// [+ iconLen(4) + PNG]。光标走独立控制帧而不是画面块，才能不受画面帧率约束。
    /// </summary>
    Cursor = 0x19,

    /// <summary>
    /// 延迟探测（ping/pong）。payload: kind(1，0=ping 1=pong) + token(8)。
    /// 与光标帧走同一条路由（P2P 优先、否则中继），量出来的就是画面链路的真实往返延迟。
    /// </summary>
    LatencyProbe = 0x1A,

    /// <summary>
    /// 被控端 → 控制端的输入状态通知（0x1B）。payload: reason(1) + UTF-8 文本。
    /// reason：0=正常可操控，1=前台是管理员权限窗口（注入被系统拦截），
    /// 2=锁屏 / UAC 安全桌面。控制端据此把「为什么点不动」直接告诉用户，
    /// 而不是让人对着一个有画面却没反应的窗口反复重连。
    /// </summary>
    HostNotice = 0x1B,

    /// <summary>
    /// 光标同步请求（控制端 → 被控端，v1.2.46）。payload 只有 1 字节 code。
    ///
    /// 为什么需要：控制端的本地预测在停手 120ms 后要把光标位置交还给被控端回报。
    /// 如果此时手里最新的回报还是停手前的（UDP 丢包 / 采样滞后），就会「校正到旧位置」，
    /// 肉眼看到的是停手后光标突然一跳。收到请求后被控端立刻回一帧当前真实位置，
    /// 控制端在收到这一帧之前保持预测位置不动，于是校正永远是精确的、看不到跳变。
    /// 老端不认这个 code 会走默认分支当输入事件丢弃，天然兼容。
    /// </summary>
    CursorQuery = 0x1C,

    /// <summary>
    /// 请求一个视频关键帧（v1.2.48，控制端 → 被控端）。payload 只有 1 字节 code。
    /// 控制端在丢帧、解码失败、窗口尺寸变化后发送；被控端下一帧强制 IDR。
    /// 老端不认识这个 code 会当输入事件丢弃，天然兼容。
    /// </summary>
    VideoKeyframeRequest = 0x1D,

    /// <summary>请求被控端重发 JPEG 全量画面（v4.0.0，丢包自愈）。</summary>
    MediaFullRefreshRequest = 0x1E,

    /// <summary>H.264 无法恢复，请求回退 JPEG 全量（v4.0.0）。</summary>
    VideoFallbackRequest = 0x1F,

    SessionBye = 0x20,
}

[Flags]
public enum Capability : uint
{
    None = 0,
    Screen = 1u << 0,
    Terminal = 1u << 1,
    Files = 1u << 2,
    Clipboard = 1u << 3,

    /// <summary>被控端愿意接受端口映射（v1.2.46；仍需在设置里配置白名单端口）。</summary>
    PortForward = 1u << 4,

    /// <summary>
    /// 本端能解 H.264 视频（v1.2.48）。控制端总是带这一位（内置 OpenH264 软解）；
    /// 被控端只有确认对端支持时才切到视频通道，否则继续发 JPEG 脏块。
    /// </summary>
    VideoH264 = 1u << 5,

    /// <summary>本端能解 HEVC（v1.2.48 预留：当前两台设备都没有 HEVC 解码 MFT，不会置位）。</summary>
    VideoHevc = 1u << 6,
}

public enum CloseReason : byte
{
    Normal = 0,
    UserClosed = 1,
    PeerGone = 2,
    ProtocolError = 3,
    AuthFailed = 4,
}
