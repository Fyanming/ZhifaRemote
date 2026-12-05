namespace RemoteDesk.Core.Session;

/// <summary>
/// 链路存活看门狗（v1.2.51）：记录最近一次入站时刻，超时未收到任何入站即判死。
///
/// 背景：frp 内网穿透隧道闪断时 TCP 半开——WS 仍是 Open 状态、发送不报错、
/// 数据全进黑洞，旧实现没有任何存活探测，控制端永远停在「正在等待对方画面」。
///
/// 判死依据是「任何入站字节」而不是「合法业务帧」：会话两端各有一个 ≤700ms
/// 节拍的必然入站源（host→viewer 的光标流、viewer→host 的输入/光标流），
/// 外加每 10 秒一次的会话 KeepAlive（见 RemoteSession.LinkKeepAliveLoopAsync）。
/// 健康链路入站间隔远小于超时，不会误杀；真死了就尽快报错给 UI。
/// </summary>
public sealed class LinkWatchdog
{
    private long _lastInboundMs;

    public LinkWatchdog(long startMs) => _lastInboundMs = startMs;

    /// <summary>收到任何入站字节（不要求是合法帧）时调用。</summary>
    public void RecordInbound(long nowMs) => Interlocked.Exchange(ref _lastInboundMs, nowMs);

    /// <summary>距最近一次入站是否已超过 <paramref name="timeoutMs"/>。</summary>
    public bool IsStale(long nowMs, long timeoutMs)
        => nowMs - Interlocked.Read(ref _lastInboundMs) > timeoutMs;
}
