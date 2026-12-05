namespace RemoteDesk.Core.Session;

/// <summary>
/// UDP 媒体通道的拥塞控制器（v1.2.50）：令牌桶限速 + 基于排队延迟的速率自适应。
///
/// 背景（现场实测）：P2P 直连后，画面管线的发送速率最高可达 125fps × 60KB ≈ 7.5MB/s。
/// 一旦超过链路上行容量（家宽上行常见 2~4MB/s），OS 发送缓冲（1MB）被塞满并持续
/// 积压数秒，所有包都排到队尾：远端光标回报、操作的画面反馈、RTT 探针回包全部
/// 延迟数秒——正是「输入延迟好几秒、RTT 1000ms+」的根因。UDP 没有 TCP 那样的
/// 拥塞控制，必须自己在应用层做。
///
/// 算法（LEDBAT 思路，v1.2.52 调参）：
///   · 令牌桶按当前速率回填，突发容量 = 速率 × 100ms；预算不足时调用方跳过本帧
///    （画面管线跳过时不采集不差分，块基准不推进，不会丢块/黑块）；
///     用户正在操作时的反馈帧可走 TryConsumeInteractive 有限透支，保证不被饿死；
///   · 每 250ms 一次 RTT 探测（见 UdpHoleChannel），排队延迟 = RTT − 基础RTT：
///     连续 2 个样本高于目标（250ms）才降速 25%；低于目标一半 → 升速 25%；
///     速率贴下限 10 秒且持续排队 → 重锚定基础 RTT（防 base 钉死过低）。
///
/// 时间由调用方注入（nowMs），纯函数式推进，可离线单测。
/// 所有状态在锁内变更：调用方是画面循环与 UDP 收包线程，频率极低，锁无竞争。
/// </summary>
public sealed class MediaPacer
{
    /// <summary>速率下限：500KB/s（≈4Mbps，50KB 帧也能跑 10fps），保证交互可用。</summary>
    public const long MinRateBps = 500_000;

    /// <summary>速率上限：8MB/s（≈64Mbps），好链路（局域网/千兆）打满也不超过它。</summary>
    public const long MaxRateBps = 8_000_000;

    /// <summary>初始速率：1.5MB/s（≈12Mbps）。保守起步，链路好时 1 秒内升满。</summary>
    public const long InitialRateBps = 1_500_000;

    /// <summary>突发容量系数：桶容量 = 当前速率 × 100ms，允许一次整帧（≤60KB）突发。</summary>
    public const int BurstMs = 100;

    /// <summary>
    /// 排队延迟目标：RTT 超过基础值 250ms 即判定链路积压（v1.2.52 由 120ms 放宽）。
    /// 现场教训：家宽/WiFi 链路 RTT 抖动 50~150ms 是常态，120ms 阈值把正常波动
    /// 全部误判成拥塞——速率几个样本内被打到下限，画面只剩几 fps，操作反馈帧
    /// 也发不出（用户感知：「延迟低但很卡、鼠标不灵活」）。
    /// </summary>
    public const double QueueDelayTargetMs = 250;

    /// <summary>连续多少个坏样本才真正降速：单次 RTT 尖峰不该触发降速（迟滞）。</summary>
    public const int BadStreakToDrop = 2;

    private readonly object _gate = new();
    private long _rate = InitialRateBps;
    private double _tokens = InitialRateBps * BurstMs / 1000.0;
    private long _lastRefillMs;
    private double _baseRttMs;
    private double _lastRttMs;
    private int _badStreak;
    private long _floorSinceMs;

    /// <summary>当前发送速率（字节/秒）。诊断用。</summary>
    public long RateBytesPerSec { get { lock (_gate) return _rate; } }

    /// <summary>最近一次 RTT 样本与基础 RTT（诊断用）。</summary>
    public (double Last, double Base) Rtt { get { lock (_gate) return (_lastRttMs, _baseRttMs); } }

    /// <summary>
    /// 取预算：<paramref name="bytes"/> 能从桶里取出就 true 并扣减；否则 false（不扣减）。
    /// </summary>
    public bool TryConsume(long bytes, long nowMs)
    {
        lock (_gate)
        {
            Refill(nowMs);
            if (_tokens >= bytes)
            {
                _tokens -= bytes;
                return true;
            }
            // v1.2.53 死锁修复：桶已满（链路空闲攒满信用）时允许透支发整帧。
            // 否则「一帧大小 > 桶容量」时（低速率 × 大变化帧）永远满足不了预算，
            // 画面永久冻结——现场复现：拖动窗口触发 135 块大帧 → RTT 排队连环
            // 降速到下限 → 桶 50KB < 预支 128KB → 35 秒零帧。满桶透支的债务
            // 有硬上限（max(2×帧, 256KB)），透支后桶变负、回填变慢，不会连续超发。
            if (_tokens >= Burst() - 1 && bytes - _tokens <= Math.Max(bytes * 2, 256 * 1024))
            {
                _tokens -= bytes;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 交互帧（用户正在操作时的画面反馈）专用取预算（v1.2.52，v1.2.53 调整）。
    /// 允许有限透支：下限 -max(96KB, 速率×150ms)，保证操作反馈帧不被常规预算
    /// 饿死——「点了没反应」比画面晚一帧糟糕得多。透支上限随速率收缩，
    /// 链路真拥塞时（速率降）可透支量也同步变小，不会失控。
    /// </summary>
    public bool TryConsumeInteractive(long bytes, long nowMs)
    {
        lock (_gate)
        {
            Refill(nowMs);
            var floor = -Math.Max(96 * 1024, _rate * 150 / 1000.0);
            if (_tokens - bytes < floor) return false;
            _tokens -= bytes;
            return true;
        }
    }

    /// <summary>喂入一个 RTT 样本（毫秒），按排队延迟调整速率。</summary>
    public void OnRttSample(double rttMs, long nowMs)
    {
        lock (_gate)
        {
            _lastRttMs = rttMs;
            // 基础 RTT = 历史最小值（近似纯传播延迟）。不做重锚定：单次尖峰不该
            // 抬高基础值而漏判拥塞；若路径本身变化（RTT 长期抬高），速率会落到
            // 下限仍保持可用，重连后新会话自然重置。
            _baseRttMs = _baseRttMs <= 0 ? rttMs : Math.Min(_baseRttMs, rttMs);

            var queue = rttMs - _baseRttMs;
            if (queue > QueueDelayTargetMs)
            {
                // 迟滞（v1.2.52）：连续 2 个坏样本才降速。250ms 一个样本，
                // 单次 WiFi/家宽抖动不再把速率打下去；降幅 30%→25%。
                _badStreak++;
                if (_badStreak >= BadStreakToDrop)
                {
                    _rate = Math.Max(MinRateBps, (long)(_rate * 0.75));
                    _badStreak = 0;
                    // 积压时不给突发余量，立即收紧
                    _tokens = Math.Min(_tokens, Burst());
                }
            }
            else
            {
                _badStreak = 0;
                if (queue < QueueDelayTargetMs / 2)
                {
                    _rate = Math.Min(MaxRateBps, (long)(_rate * 1.25));
                }
            }

            // v1.2.53 基础 RTT 重锚定：速率贴在下限持续 10 秒且排队持续超标，
            // 说明 base 钉在了一个过低的值（会话早期链路极好的瞬间被锚定），
            // 此后这条链路的正常波动永远被判拥塞 → 速率永久下限 → 配合大帧
            // 死锁就是 35 秒零帧。重锚定到当前样本，让速率评估重新开始。
            if (_rate <= MinRateBps && queue > QueueDelayTargetMs)
            {
                if (_floorSinceMs == 0) _floorSinceMs = nowMs;
                else if (nowMs - _floorSinceMs >= 10_000)
                {
                    _baseRttMs = rttMs;
                    _floorSinceMs = 0;
                }
            }
            else
            {
                _floorSinceMs = 0;
            }
        }
    }

    private double Burst() => _rate * BurstMs / 1000.0;

    private void Refill(long nowMs)
    {
        var elapsed = nowMs - _lastRefillMs;
        if (elapsed <= 0) return;
        _lastRefillMs = nowMs;
        _tokens = Math.Min(Burst(), _tokens + _rate * elapsed / 1000.0);
    }
}
