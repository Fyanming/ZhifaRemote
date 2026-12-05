namespace RemoteDesk.Core.Api;

/// <summary>
/// 控制端建连（取票 + 中继握手）阶段的瞬时错误重试判定。
///
/// 只重试「过几秒就会自己好」的错误，绝不重试确定性失败：
///   · relay_rejected：房间刚拆/重建的窗口期（房主还没回来），1~3 秒后通常就能进；
///   · network_error：frp 隧道闪断、DNS 抖动等瞬时网络失败（v1.2.49 纳入）。
/// 密码错、设备离线、账号锁定这类确定性失败不在此列——重试只会放大问题。
/// </summary>
public static class ConnectRetryPolicy
{
    /// <summary>总尝试次数上限（含首次；attempt 从 1 计，达到上限不再重试）。</summary>
    public const int MaxAttempts = 4;

    /// <summary>
    /// 是否应该重试。<paramref name="code"/> 为 ApiException.Code，
    /// <paramref name="attempt"/> 为本次失败的尝试序号（1 起）。
    /// </summary>
    public static bool ShouldRetry(string code, int attempt)
        => attempt < MaxAttempts && code is "relay_rejected" or "network_error";
}
