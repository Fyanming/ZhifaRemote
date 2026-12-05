using RemoteDesk.Core.Api;
using RemoteDesk.Core.Crypto;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;
using Xunit;

namespace RemoteDesk.Core.Tests;

/// <summary>
/// ConnectRetryPolicy：控制端建连（取票 + 中继握手）阶段的瞬时错误重试判定。
///
/// relay_rejected（房间刚拆/重建窗口）此前已纳入重试；v1.2.49 把 network_error
///（frp 隧道闪断、DNS 抖动等瞬时网络失败）也纳入同一循环——服务器本身健康时，
/// 偶发的瞬时网络失败不该直接把「连不上服务器，请检查网络或服务器地址」
/// 这种吓人文案抛给用户。
/// </summary>
public class ConnectRetryPolicyTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RelayRejected_BeforeLimit_ShouldRetry(int attempt)
        => Assert.True(ConnectRetryPolicy.ShouldRetry("relay_rejected", attempt));

    [Fact]
    public void RelayRejected_AtLimit_ShouldNotRetry()
        => Assert.False(ConnectRetryPolicy.ShouldRetry("relay_rejected", 4));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void NetworkError_BeforeLimit_ShouldRetry(int attempt)
        => Assert.True(ConnectRetryPolicy.ShouldRetry("network_error", attempt));

    [Fact]
    public void NetworkError_AtLimit_ShouldNotRetry()
        => Assert.False(ConnectRetryPolicy.ShouldRetry("network_error", 4));

    [Theory]
    [InlineData("device_offline")]
    [InlineData("password_not_set")]
    [InlineData("forbidden")]
    [InlineData("unauthorized")]
    [InlineData("too_many_requests")]
    public void FatalCodes_NeverRetry(string code)
        => Assert.False(ConnectRetryPolicy.ShouldRetry(code, 1));
}

/// <summary>
/// SendMediaAsync 的关键帧可靠路由（v1.2.49）：
/// 关键帧（全量重传帧，reliable: true）必须走中继（可靠 TCP），绝不进 UDP——
/// UDP 把 60KB 关键帧切成约 50 个分片，丢任一分片整帧作废，控制端就留下
/// 大片持续黑块（静止区域没人再重发）。差分增量包（默认）仍走稳定的 UDP 直连。
///
/// 观察方式：RelayClient 不建连（_ws 为 null），中继发送必然抛「中继连接未建立」；
/// 假 UDP 通道记录收到的帧，作为「走了 UDP」的证据。
/// </summary>
public class SendMediaReliabilityTests
{
    private static MediaPacket Packet()
    {
        var p = new MediaPacket { TimestampMs = 1, FrameWidth = 64, FrameHeight = 64 };
        p.Blocks.Add(new MediaBlock
        {
            X = 0, Y = 0, Width = 64, Height = 64, Quality = 70, Jpeg = new byte[64],
        });
        return p;
    }

    private static (RemoteSession Session, RecordingUdp Udp, RelayClient Relay) NewSession()
    {
        var relay = new RelayClient(new CertificateTrust("/nonexistent-pin-for-media-test"),
            _ => throw new NotSupportedException("本测试不会连接中继"));
        var session = new RemoteSession(relay, new SessionOptions
        {
            IsHost = true,
            Identity = DeviceIdentity.Create(),
            LocalCapabilities = Capability.Screen,
        });
        var udp = new RecordingUdp();
        session.AttachUdpChannel(udp);
        return (session, udp, relay);
    }

    [Fact]
    public async Task Default_IncrementalPacket_GoesToStableUdp()
    {
        var (session, udp, relay) = NewSession();
        await session.SendMediaAsync(Packet());
        Assert.Single(udp.Sent);
        await session.DisposeAsync();
        await udp.DisposeAsync();
        await relay.DisposeAsync();
    }

    [Fact]
    public async Task Reliable_Keyframe_BypassesUdp_GoesToRelay()
    {
        var (session, udp, relay) = NewSession();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendMediaAsync(Packet(), reliable: true));
        Assert.Contains("中继连接未建立", ex.Message);
        Assert.Empty(udp.Sent);
        await session.DisposeAsync();
        await udp.DisposeAsync();
        await relay.DisposeAsync();
    }

    private sealed class RecordingUdp : IUdpDataChannel
    {
        public List<byte[]> Sent { get; } = new();
        public bool IsActive => true;
        public bool IsStableActive => true;
        public string? RemoteEndpoint => "127.0.0.1:54321";
        public event Action<byte[]>? FrameReceived;
        public event Action<bool>? StateChanged;
        public Task SendFrameAsync(byte[] frame, CancellationToken ct = default)
        {
            Sent.Add(frame);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
