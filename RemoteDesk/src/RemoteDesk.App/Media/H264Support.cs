using RemoteDesk.App.Services;

namespace RemoteDesk.App.Media;

/// <summary>
/// H.264 解码能力探测（v1.2.48）。
///
/// 控制端只有在「OpenH264 原生库真的能加载、解码器能初始化」时才声明
/// <see cref="RemoteDesk.Core.Protocol.Capability.VideoH264"/>；
/// 否则被控端会一直用 JPEG 脏块——绝不把「黑屏」当成视频通道的默认结果。
/// 探测结果缓存，一次进程只尝试一次。
/// </summary>
public static class H264Support
{
    private static readonly Lazy<bool> _available = new(Probe, isThreadSafe: true);

    public static bool IsAvailable => _available.Value;

    private static bool Probe()
    {
        try
        {
            using var decoder = new H264Sharp.H264Decoder();
            decoder.Initialize();
            AppLog.Info("H.264 软解码可用（OpenH264）");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("H.264 解码不可用，视频通道关闭：" + ex.Message);
            return false;
        }
    }
}
