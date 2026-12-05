using System.Net.WebSockets;
using RemoteDesk.Core.Relay;
using Xunit;

namespace RemoteDesk.Core.Tests;

/// <summary>
/// v1.2.51：中继 WS 存活探测必须显式收紧。
///
/// 现场实测（frp 内网穿透隧道闪断）：ClientWebSocket 默认 KeepAliveInterval 是
/// 2 分钟，且保活帧只发不查的旧实现让半开连接（TCP 还在、对端早已不可达）
/// 保持 Open 状态——会话看起来正常，媒体却永远到不了，控制端一直「等待画面」。
/// 显式 15s Ping / 30s Pong 超时后，半开连接最迟 45 秒转为断开并触发会话失败，
/// UI 才有机会给出可操作的错误，而不是无限等待。
/// </summary>
public class RelayLivenessTests
{
    [Fact]
    public void ConfigureLiveness_SetsShortPingAndPongTimeout()
    {
        using var ws = new ClientWebSocket();

        RelayClient.ConfigureLiveness(ws.Options);

        Assert.Equal(TimeSpan.FromSeconds(15), ws.Options.KeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), ws.Options.KeepAliveTimeout);
    }
}
