using System.Collections.ObjectModel;
using System.Windows.Threading;
using RemoteDesk.App.Services;
using RemoteDesk.Core.Api;

namespace RemoteDesk.App.ViewModels;

/// <summary>
/// 主界面状态。
///
/// 这里刻意不做「命令」抽象（ICommand 全套）：按钮的点击逻辑都在 View 的 code-behind 里
/// 调这里的方法。远程控制软件的交互是「一步一动作」，不是表单式命令集合，
/// 套 ICommand 会让调用链变成 View → Command → VM → Service，多一层没有任何收益。
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    private DeviceRowViewModel? _selected;
    private string _statusText = "正在加载…";
    private bool _busy;
    private string? _errorText;
    private string? _selfCode;
    private string _selfCodeFormatted = "— — —";
    private string _selfName = "";
    private int _onlineCount;

    public ObservableCollection<DeviceRowViewModel> Devices { get; } = new();

    public DeviceRowViewModel? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value)) OnPropertyChanged(nameof(HasSelection));
        }
    }

    public bool HasSelection => _selected is not null;

    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    /// <summary>忙碌时只禁用「会重复触发网络请求」的入口，不禁用整个界面。</summary>
    public bool Busy
    {
        get => _busy;
        set { if (Set(ref _busy, value)) OnPropertyChanged(nameof(NotBusy)); }
    }

    public bool NotBusy => !_busy;

    public string? ErrorText
    {
        get => _errorText;
        set { if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorText);

    public string? SelfCode { get => _selfCode; private set => Set(ref _selfCode, value); }

    public string SelfCodeFormatted { get => _selfCodeFormatted; private set => Set(ref _selfCodeFormatted, value); }

    public string SelfName { get => _selfName; set => Set(ref _selfName, value); }

    public int OnlineCount { get => _onlineCount; set => Set(ref _onlineCount, value); }

    public string SelfDeviceId => AppServices.Identity.DeviceId;

    public string? Username => AppServices.Api.Tokens.User?.Username;

    public bool HasPassword { get; private set; }

    /// <summary>拉设备列表。失败不清空已有数据，避免「刷新一下全空了」。</summary>
    /// <param name="silent">
    /// 后台轮询用：若在线状态与当前完全一致，就不动 UI（跳过 Clear/重加），
    /// 把 5 秒一次的轮询成本压到接近零，也避免列表容器反复重建引起的细微闪烁。
    /// </param>
    public async Task RefreshAsync(CancellationToken ct = default, bool silent = false)
    {
        try
        {
            var list = await AppServices.Devices.ListAsync(SelfDeviceId, ct).ConfigureAwait(false);

            await OnUiAsync(() =>
            {
                var others = list.Devices.Where(d => d.DeviceId != SelfDeviceId && !d.IsSelf).ToList();

                // 静默轮询：在线集合没变就整段跳过，只更新「相对时间」这类弱变化
                if (silent && SameOnlineSet(others))
                {
                    foreach (var row in Devices)
                    {
                        var dto = others.FirstOrDefault(d => d.DeviceId == row.DeviceId);
                        if (dto is { Online: false })
                            row.Subtitle = DeviceRowViewModel.RelativeTime(dto.LastSeenAt) is { } t ? t : "离线";
                    }
                    return;
                }

                ErrorText = null; // 只有真要更新界面时才清错误，避免静默把错误提示抹掉
                var self = list.Devices.FirstOrDefault(d => d.DeviceId == SelfDeviceId || d.IsSelf);
                if (self is not null)
                {
                    SelfCode = self.Code;
                    SelfCodeFormatted = string.IsNullOrEmpty(self.Code)
                        ? "未设置"
                        : DeviceLinker.FormatCode(self.Code);
                    SelfName = self.Name;
                    HasPassword = self.HasPassword;
                    OnlineCount = 1;
                }

                OnlineCount = others.Count(d => d.Online) + (self is not null ? 1 : 0);

                MergeDeviceRows(others, keepSelection: Selected?.DeviceId);

                StatusText = others.Count == 0
                    ? "还没有其他设备"
                    : $"{others.Count} 台设备，{others.Count(d => d.Online)} 台在线";
            }).ConfigureAwait(false);

            // 服务端下发的心跳参数：交给 Presence 让本机上报节奏同步调整
            if (list.HeartbeatSec > 0) AppServices.Presence.ApplyServerTiming(list.HeartbeatSec, list.OfflineAfterSec);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ApiException ex)
        {
            // v1.2.65：列表还是空的时候，静默失败也要把错误亮出来——
            // 否则首次加载赶上服务器抖动，用户面对一块纯白区域（没有任何
            // 「为什么是空的」的说明），看起来就像窗口渲染坏了。
            if (silent && Devices.Count > 0) return; // 已有数据：后台轮询偶发失败不打扰，等下一轮自愈
            await OnUiAsync(() =>
            {
                ErrorText = ex.FriendlyMessage;
                StatusText = "加载失败";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Error("刷新设备列表失败", ex);
            if (silent && Devices.Count > 0) return;
            await OnUiAsync(() =>
            {
                ErrorText = "网络异常，请检查与服务器的连接";
                StatusText = "加载失败";
            }).ConfigureAwait(false);
        }
    }

    /// <summary>当前列表的在线集合是否与服务端返回完全一致（用于跳过无意义的 UI 重建）。</summary>
    private bool SameOnlineSet(List<DeviceDto> fresh)
    {
        if (fresh.Count != Devices.Count) return false;
        foreach (var row in Devices)
        {
            var dto = fresh.FirstOrDefault(d => d.DeviceId == row.DeviceId);
            if (dto is null || dto.Online != row.Online) return false;
        }
        return true;
    }

    /// <summary>
    /// 增量更新列表：按 deviceId 复用已有行对象。
    /// 直接换 ItemsSource 会让选中态丢失、列表滚动位置重置，
    /// 用户感知就是「刷新一下跳到第一个设备」，很恼人。
    /// </summary>
    private void MergeDeviceRows(List<DeviceDto> fresh, string? keepSelection)
    {
        var existing = Devices.ToDictionary(d => d.DeviceId, StringComparer.Ordinal);
        var ordered = new List<DeviceRowViewModel>();

        foreach (var dto in fresh.OrderByDescending(d => d.Online).ThenBy(d => d.Name))
        {
            if (existing.TryGetValue(dto.DeviceId, out var row))
            {
                row.Name = dto.Name;
                row.Online = dto.Online;
                row.Subtitle = dto.Online ? "在线" : DeviceRowViewModel.RelativeTime(dto.LastSeenAt) is { } t ? t : "离线";
                ordered.Add(row);
            }
            else
            {
                ordered.Add(DeviceRowViewModel.From(dto));
            }
        }

        Devices.Clear();
        foreach (var r in ordered) Devices.Add(r);

        if (keepSelection is not null)
            Selected = Devices.FirstOrDefault(d => d.DeviceId == keepSelection);
        if (Selected is null && Devices.Count > 0) Selected = Devices[0];
    }

    public void SetSelfCode(string? code)
    {
        SelfCode = code;
        SelfCodeFormatted = string.IsNullOrEmpty(code) ? "未设置" : DeviceLinker.FormatCode(code);
    }

    private static Task OnUiAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action, DispatcherPriority.DataBind).Task;
    }
}
