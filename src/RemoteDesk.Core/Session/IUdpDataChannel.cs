namespace RemoteDesk.Core.Session;

/// <summary>
/// P2P 数据通道的抽象（由 UdpHoleChannel 实现）。
/// 放在 Session 层是为了让 RemoteSession 不直接依赖 Relay 命名空间的具体实现，
/// 也方便单元测试用一个假通道验证「媒体优先走 P2P、失败回落中继」的分支。
/// 传的是「已加密的整帧字节」，与中继帧完全一致。
/// </summary>
public interface IUdpDataChannel : IAsyncDisposable
{
    bool IsActive { get; }

    /// <summary>
    /// 媒体是否可以走 UDP：Active 且已稳定运行过稳定期。
    /// 打洞刚通的头几秒可能是单向链路（对端入站 UDP 被拦），此时媒体仍应走中继，
    /// 否则首帧全量会发进 UDP 黑洞，控制端要等打洞回落才看到画面。
    /// 默认实现等同 IsActive，兼容尚无稳定期概念的实现。
    /// </summary>
    bool IsStableActive => IsActive;

    /// <summary>当前锁定的对端地址（诊断单向链路/0fps 用；未知返回 null）。</summary>
    string? RemoteEndpoint => null;

    /// <summary>重组层统计（诊断用）：丢弃的整帧数 / 完成的整帧数。默认 0，兼容无重组概念的实现。</summary>
    (long Dropped, long Completed) ReassemblyStats => (0, 0);

    event Action<byte[]>? FrameReceived;
    event Action<bool>? StateChanged;
    Task SendFrameAsync(byte[] frame, CancellationToken ct = default);
}

