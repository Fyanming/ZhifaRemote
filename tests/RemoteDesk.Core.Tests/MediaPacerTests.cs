using System.Net;
using System.Net.Sockets;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Crypto;
using RemoteDesk.Core.Net;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;
using Xunit;

namespace RemoteDesk.Core.Tests;

/// <summary>
/// MediaPacer：UDP 媒体通道的拥塞控制器（v1.2.50）。
///
/// 背景（现场实测）：P2P 直连后画面发送速率（最高 125fps × 60KB ≈ 7.5MB/s）超过
/// 链路上行容量时，OS 发送缓冲持续积压数秒——远端光标回报、操作的画面反馈、
/// RTT 探针回包全部排在队尾，表现为「输入延迟好几秒、RTT 1000ms+」。
/// 修复：令牌桶限速 + 基于排队延迟的自适应（LEDBAT 思路）。
/// 时间全部由调用方注入（nowMs），测试用虚拟时钟，不依赖真实节拍。
/// </summary>
public class MediaPacerTests
{
    [Fact]
    public void InitialBudget_CapacityAllowsBurst_NotMore()
    {
        var pacer = new MediaPacer();
        // 初始速率 1.5MB/s，突发容量 = 100ms × 速率 = 150KB
        Assert.True(pacer.TryConsume(100_000, nowMs: 0));
        Assert.False(pacer.TryConsume(60_000, nowMs: 0));
    }

    [Fact]
    public void Budget_RefillsOverTime_AtCurrentRate()
    {
        var pacer = new MediaPacer();
        Assert.True(pacer.TryConsume(100_000, nowMs: 0));
        // 100ms 后回填 150KB（封顶 150KB 容量）
        Assert.True(pacer.TryConsume(150_000, nowMs: 100));
        Assert.False(pacer.TryConsume(1, nowMs: 100));
    }

    [Fact]
    public void ClearRtt_RateGrows_UpToCap()
    {
        var pacer = new MediaPacer();
        for (var i = 0; i < 10; i++)
            pacer.OnRttSample(30, nowMs: i * 250);
        Assert.Equal(MediaPacer.MaxRateBps, pacer.RateBytesPerSec);
    }

    [Fact]
    public void SingleRttSpike_DoesNotDropRate()
    {
        var pacer = new MediaPacer();
        // 建立基础 RTT（该样本同时触发升速 ×1.25）
        pacer.OnRttSample(30, nowMs: 0);
        // 单次尖峰（WiFi/家宽抖动常态）：queue=270 > 250，但只有 1 个坏样本 → 不降速
        pacer.OnRttSample(300, nowMs: 250);
        Assert.Equal((long)(MediaPacer.InitialRateBps * 1.25), pacer.RateBytesPerSec);
    }

    [Fact]
    public void QueueDelay_TwoConsecutiveBadSamples_Drops()
    {
        var pacer = new MediaPacer();
        pacer.OnRttSample(30, nowMs: 0);
        // 第一个坏样本只记 streak
        pacer.OnRttSample(300, nowMs: 250);
        // 第二个连续坏样本才真正降速 ×0.75
        pacer.OnRttSample(300, nowMs: 500);
        Assert.Equal((long)(MediaPacer.InitialRateBps * 1.25 * 0.75), pacer.RateBytesPerSec);
    }

    [Fact]
    public void Rate_NeverBelowFloor_NeverAboveCap()
    {
        var pacer = new MediaPacer();
        pacer.OnRttSample(30, nowMs: 0);
        for (var i = 0; i < 20; i++)
            pacer.OnRttSample(1000, nowMs: 250 + i * 250); // 持续严重排队（5 秒内，不触发重锚定）
        Assert.Equal(MediaPacer.MinRateBps, pacer.RateBytesPerSec);
    }

    [Fact]
    public void FullBucket_AllowsBigFrame_WhenFrameExceedsCapacity()
    {
        // v1.2.53 死锁回归测试：低速率（桶 50KB）+ 大变化帧（128KB）时，
        // 旧逻辑 TryConsume 永远失败 → 画面永久冻结（现场 35 秒零帧）。
        var pacer = new MediaPacer();
        pacer.OnRttSample(30, nowMs: 0);
        for (var i = 0; i < 20; i++)
            pacer.OnRttSample(1000, nowMs: 250 + i * 250); // 打到下限 500KB/s，桶容量 50KB
        // 桶已攒满（50KB）时，128KB 的大帧必须允许透支发出
        Assert.True(pacer.TryConsume(128 * 1024, nowMs: 10_000),
            "满桶 + 大帧：必须允许透支，否则画面死锁");
        // 透支后桶为负，立刻再取小额也要等回填
        Assert.False(pacer.TryConsume(64 * 1024, nowMs: 10_000));
    }

    [Fact]
    public void PartiallyDrained_BigFrame_Waits()
    {
        // 桶未满时维持正常限流：大帧不许透支
        var pacer = new MediaPacer();
        Assert.True(pacer.TryConsume(100 * 1024, nowMs: 0)); // 150K 桶消耗 100K → 剩 50K，不满
        Assert.False(pacer.TryConsume(800 * 1024, nowMs: 0));
    }

    [Fact]
    public void FloorStuckTenSeconds_ReanchorsBaseRtt()
    {
        // v1.2.53 重锚定回归：base 钉死过低时速率永久贴下限（配合大帧即死锁）。
        // 贴底 10 秒后 base 必须重锚定，速率能重新爬升。
        var pacer = new MediaPacer();
        pacer.OnRttSample(30, nowMs: 0);
        for (var i = 0; i < 80; i++)
            pacer.OnRttSample(1000, nowMs: 250 + i * 250); // 持续 20 秒"排队"
        // 重锚定后 base≈1000，queue=0 → 速率开始爬升
        Assert.True(pacer.RateBytesPerSec > MediaPacer.MinRateBps,
            $"重锚定后速率应高于下限，实际 {pacer.RateBytesPerSec}");
        Assert.True(pacer.Rtt.Base > 100, $"base 应重锚定到高值，实际 {pacer.Rtt.Base}");
    }

    [Fact]
    public void InteractiveBudget_AllowsOverdraft_ButNotUnbounded()
    {
        var pacer = new MediaPacer();
        // 交互旁路允许透支（下限 -max(96KB, 速率×150ms) = -225KB）
        Assert.True(pacer.TryConsumeInteractive(300_000, nowMs: 0));
        // 透支也有底：超过 -225KB 就拒绝
        Assert.False(pacer.TryConsumeInteractive(200_000, nowMs: 0));
    }
}

/// <summary>
/// RemoteSession 的媒体预算闸门：只有「UDP 稳定激活」时限速；中继（TCP 自带
/// 拥塞控制）与未挂 UDP 时直接放行。预算不足时返回 false，画面管线跳过本帧
/// （不采集不差分，块基准不推进，不会产生黑块）。
/// </summary>
public class MediaBudgetGateTests
{
    private sealed class StableUdp : IUdpDataChannel
    {
        public bool IsActive => true;
        public bool IsStableActive => true;
        public event Action<byte[]>? FrameReceived;
        public event Action<bool>? StateChanged;
        public Task SendFrameAsync(byte[] frame, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static RemoteSession NewSession(IUdpDataChannel? udp = null)
    {
        var relay = new RelayClient(new CertificateTrust("/nonexistent-pin-for-pacer-test"),
            _ => throw new NotSupportedException("本测试不会连接中继"));
        var session = new RemoteSession(relay, new SessionOptions
        {
            IsHost = true,
            Identity = DeviceIdentity.Create(),
            LocalCapabilities = Capability.Screen,
        });
        if (udp is not null) session.AttachUdpChannel(udp);
        return session;
    }

    [Fact]
    public async Task RelayOrNoUdp_AlwaysAllows()
    {
        await using var noUdp = NewSession(); // 不挂 UDP → 走中继
        Assert.True(noUdp.TryConsumeMediaBudget(long.MaxValue));
    }

    [Fact]
    public async Task StableUdp_BudgetExceeded_Denies()
    {
        await using var session = NewSession(new StableUdp());
        // 先消耗掉一部分，让桶不满——不满桶时不允许大帧透支
        Assert.True(session.TryConsumeMediaBudget(100_000));
        // 1MB > 剩余突发容量 → 拒绝（画面管线跳过本帧，8ms 后重试）
        Assert.False(session.TryConsumeMediaBudget(1_000_000));
        // 小块在剩余预算内 → 放行
        Assert.True(session.TryConsumeMediaBudget(1_000));
    }

    [Fact]
    public async Task StableUdp_FullBucket_BigFrame_AllowsDebtBurst()
    {
        // v1.2.53 死锁回归：满桶 + 大变化帧（128KB）必须放行——v1.2.52 在
        // 「低速率 × 大帧」时预算永远不满足，画面冻结 35 秒（现场日志复现）。
        await using var session = NewSession(new StableUdp());
        Assert.True(session.TryConsumeMediaBudget(128 * 1024));
    }
}

/// <summary>
/// UdpHoleChannel 的 RTT 探针（v1.2.50）：回环验证「探测→原样回带 tick 的应答→
/// 触发 RttMeasured」整条链路。拥塞控制的数据来源，必须端到端可用。
/// </summary>
public class UdpRttProbeTests
{
    [Fact]
    public async Task RttProbe_IsEchoed_AndMeasured()
    {
        var ch = new UdpHoleChannel();
        await ch.PrepareLanAsync();

        var measured = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        ch.RttMeasured += ms => measured.TrySetResult(ms);

        // 裸 socket 当对端：回 ACK 让通道激活；激活后把 RTT 探测原样应答回去。
        // 循环必须在 PunchAsync 之前启动——通道要靠对端的 ACK 才能激活。
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var peerEp = (IPEndPoint)peer.LocalEndPoint!;

        var echoTask = Task.Run(async () =>
        {
            var buf = new byte[64];
            while (!measured.Task.IsCompleted)
            {
                var n = await peer.ReceiveAsync(buf, SocketFlags.None, CancellationToken.None);
                if (n < 8 || !buf.AsSpan(0, 8).SequenceEqual(UdpHoleChannel.Magic)) continue;

                if (n == 8)
                {
                    // 裸探针 → 回 ACK 让通道激活
                    await peer.SendToAsync(UdpHoleChannel.MagicAckBytes, SocketFlags.None,
                        new IPEndPoint(IPAddress.Loopback, ch.LocalPort));
                }
                else if (n >= UdpHoleChannel.RttProbeSize && buf[8] == 0x02)
                {
                    buf[8] = 0x03; // 原样回带 tick 的应答
                    await peer.SendToAsync(buf.AsMemory(0, n), SocketFlags.None,
                        new IPEndPoint(IPAddress.Loopback, ch.LocalPort));
                }
            }
        });

        var punch = ch.PunchAsync(new[] { new IceCandidate("127.0.0.1", peerEp.Port, "host") });
        Assert.True(await ch.WaitForActiveAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await punch); // 激活后 PunchAsync 返回 true，保活/RTT 循环启动

        var rtt = await measured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(rtt >= 0);
        Assert.True(rtt < 1000, $"回环 RTT 不应超过 1 秒，实际 {rtt}ms");

        await ch.DisposeAsync();
        try { peer.Close(); } catch { }
    }
}
