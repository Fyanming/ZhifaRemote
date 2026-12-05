using RemoteDesk.Core.Api;

namespace RemoteDesk.App.Services;

/// <summary>
/// 设备注册与心跳。
///
/// 心跳不是可选项：服务端用 last_seen_at 判断在线，别人看到你「在线」才敢点连接。
/// 心跳停了的表现是「设备列表里我一直灰着」，用户会以为软件坏了，而不是「心跳没发」。
///
/// 心跳间隔**跟随服务端下发值**（heartbeatSec）而不是写死：服务端调紧灵敏度时
/// 客户端自动跟上，不必重新发版。服务端未下发时才用 30 秒兜底。
/// </summary>
public sealed class PresenceService : IDisposable
{
    private readonly DeviceClient _devices;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private bool _registered;

    /// <summary>服务端下发的心跳间隔；为 0 表示尚未拿到，用兜底值。</summary>
    private int _heartbeatSec;

    /// <summary>服务端下发的离线阈值，用于判断本机是否被认为在线。</summary>
    private int _offlineAfterSec = 90;

    private const int FallbackHeartbeatSec = 30;

    /// <summary>心跳成功（参数为本次往返耗时）。</summary>
    public event Action<TimeSpan>? HeartbeatOk;

    /// <summary>心跳连续失败（网络断了 / 被踢）。</summary>
    public event Action<string>? HeartbeatFailed;

    public DateTime LastOkAt { get; private set; } = DateTime.MinValue;
    public bool IsOnline => _registered && DateTime.Now - LastOkAt < TimeSpan.FromSeconds(_offlineAfterSec);

    public PresenceService(DeviceClient devices) => _devices = devices;

    /// <summary>
    /// 应用服务端下发的心跳/离线上限。设备列表接口也会带这两个值，
    /// 外部拿到后调这里即可让本机上报节奏同步调整（无需等下一次心跳）。
    /// </summary>
    public void ApplyServerTiming(int heartbeatSec, int offlineAfterSec)
    {
        if (heartbeatSec > 0 && heartbeatSec != _heartbeatSec) _heartbeatSec = heartbeatSec;
        if (offlineAfterSec > 0) _offlineAfterSec = offlineAfterSec;
    }

    /// <summary>
    /// 登录成功后调用：切到当前账号专属的设备身份，注册（或幂等更新）本机设备，随后开始心跳。
    ///
    /// 服务端把 deviceId 绑定到账号，一个 deviceId 只能属于一个账号。若多个账号共用
    /// 同一个 identity.dat，换账号后拿旧 deviceId 注册就会被 403 拒绝（"已绑定到其他账号"）。
    /// 这里按账号切换身份，并在归属仍不一致时自愈重建一次。
    /// </summary>
    public async Task RegisterAsync(CancellationToken ct = default)
    {
        var accountId = AppServices.Api.Tokens.User?.Id;
        AppServices.UseIdentityForAccount(accountId);

        try
        {
            await RegisterOnceAsync(ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.IsDeviceOwnershipConflict && !string.IsNullOrWhiteSpace(accountId))
        {
            // 兜底：老身份与服务端归属记录不一致（如服务端换库、设备被别的账号占用）。
            // 为当前账号强制换一个新 deviceId 再试一次，用户无感。
            AppLog.Warn("设备身份归属冲突，重建后重试", ex);
            AppServices.RegenerateIdentityForAccount(accountId);
            await RegisterOnceAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RegisterOnceAsync(CancellationToken ct)
    {
        var id = AppServices.Identity;
        var s = Settings.Current;
        var r = await _devices.RegisterAsync(id.DeviceId, s.DeviceName, "windows", id.SignPublicB64, id.EcdhPublicB64, ct)
            .ConfigureAwait(false);
        // 注册是幂等的，但设备码可能因旁路操作（换码、服务端重置）变化，一律以最后一次响应为准
        AppServices.LastSelfCode = r.Code ?? r.Device.Code;
        if (r.Device.HasPassword) Settings.Current.HasDevicePassword = true;

        // 注册响应已带心跳参数：立刻应用，避免首轮按兜底值空等
        if (r.HeartbeatSec > 0) _heartbeatSec = r.HeartbeatSec;
        if (r.OfflineAfterSec > 0) _offlineAfterSec = r.OfflineAfterSec;

        _registered = true;
        LastOkAt = DateTime.Now;
        AppLog.Info("设备已注册 " + id.DeviceId);

        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // 不用 PeriodicTimer：它的间隔构造后不可变，而我们要跟随服务端下发的
        // heartbeatSec 动态调整（登录后第一次心跳就可能把间隔从 30s 降到 10s）。
        // Task.Delay 每轮重新读取间隔，改动立即生效。
        var fails = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var sec = _heartbeatSec > 0 ? _heartbeatSec : FallbackHeartbeatSec;
                // 至少 3 秒，避免服务端异常配置把客户端打成心跳风暴
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(3, sec)), ct).ConfigureAwait(false);
                if (!_registered) continue;

                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var r = await _devices.HeartbeatAsync(AppServices.Identity.DeviceId, ct).ConfigureAwait(false);
                    sw.Stop();

                    // 跟随服务端下发值：调紧/放宽灵敏度都无需重发客户端
                    if (r.HeartbeatSec > 0) _heartbeatSec = r.HeartbeatSec;
                    if (r.OfflineAfterSec > 0) _offlineAfterSec = r.OfflineAfterSec;

                    LastOkAt = DateTime.Now;
                    fails = 0;
                    HeartbeatOk?.Invoke(sw.Elapsed);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    fails++;
                    AppLog.Warn($"心跳失败（第 {fails} 次）", ex);
                    // 单次失败不打扰用户；连续 3 次才提示，否则地铁里过隧道就弹一次
                    if (fails >= 3)
                        HeartbeatFailed?.Invoke(ex is ApiException ae ? ae.FriendlyMessage : ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>登出或退出时调用，避免设备在列表里挂着「在线」直到超时。</summary>
    public void Stop()
    {
        _registered = false;
        try { _cts.Cancel(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }
}
