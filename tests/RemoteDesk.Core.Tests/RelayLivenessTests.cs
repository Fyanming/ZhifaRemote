using System.Net.WebSockets;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;
using Xunit;

namespace RemoteDesk.Core.Tests;

/// <summary>
/// v1.2.51：中继链路假死检测。
///
/// 现场实测（frp 内网穿透隧道闪断）：frp 隧道假死时 TCP 半开——ClientWebSocket
/// 保持 Open、发送不报错、数据全进黑洞。旧实现没有任何存活探测，控制端永远
/// 停在「正在等待对方画面」。需要两层防御：
///   1. WS 协议层 Ping（KeepAliveInterval=15s）：让 frp/中间设备不回收空闲连接，
///      并把部分假死转为真实断开；
///   2. 会话层双向应用心跳 + 看门狗（LinkWatchdog）：两端每 10 秒互发会话
///      KeepAlive 帧（服务端本就转发数据帧），35 秒无任何入站即判死并报错退出。
/// </summary>
public class RelayLivenessTests
{
    [Fact]
    public void ConfigureLiveness_SetsShortKeepAliveInterval()
    {
        using var ws = new ClientWebSocket();

        RelayClient.ConfigureLiveness(ws.Options);

        Assert.Equal(TimeSpan.FromSeconds(15), ws.Options.KeepAliveInterval);
    }

    [Fact]
    public void Watchdog_FreshStart_NotStale()
    {
        var wd = new LinkWatchdog(startMs: 1000);
        Assert.False(wd.IsStale(nowMs: 35_999, timeoutMs: 35_000));
    }

    [Fact]
    public void Watchdog_NoInbound_BeyondTimeout_IsStale()
    {
        var wd = new LinkWatchdog(startMs: 1000);
        Assert.True(wd.IsStale(nowMs: 36_001, timeoutMs: 35_000));
    }

    [Fact]
    public void Watchdog_InboundResetsClock()
    {
        var wd = new LinkWatchdog(startMs: 1000);
        wd.RecordInbound(nowMs: 30_000);
        Assert.False(wd.IsStale(nowMs: 64_999, timeoutMs: 35_000));
        Assert.True(wd.IsStale(nowMs: 65_001, timeoutMs: 35_000));
    }
}
