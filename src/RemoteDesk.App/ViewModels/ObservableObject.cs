using System.ComponentModel;
using System.Runtime.CompilerServices;
using RemoteDesk.Core.Api;

namespace RemoteDesk.App.ViewModels;

/// <summary>
/// 最小 MVVM 基类。不引 CommunityToolkit：这里总共十几个属性，
/// 引入一个源生成器依赖反而增加发布体积与编译不确定性。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>侧边栏一行。</summary>
public sealed class DeviceRowViewModel : ObservableObject
{
    private string _name = "";
    private string _subtitle = "";
    private bool _online;

    public required string DeviceId { get; init; }
    public string SignPub { get; init; } = "";
    public bool AllowView { get; init; }
    public bool AllowTerminal { get; init; }
    public bool AllowFile { get; init; }
    public bool IsSelf { get; init; }

    public string Name { get => _name; set => Set(ref _name, value); }
    public string Subtitle { get => _subtitle; set => Set(ref _subtitle, value); }
    public bool Online { get => _online; set => Set(ref _online, value); }

    public static DeviceRowViewModel From(DeviceDto d) => new()
    {
        DeviceId = d.DeviceId,
        SignPub = d.SignPub ?? "",
        AllowView = d.AllowView,
        AllowTerminal = d.AllowTerminal,
        AllowFile = d.AllowFile,
        IsSelf = d.IsSelf,
        Name = d.Name,
        Online = d.Online,
        Subtitle = d.Online ? RelativeTime(d.LastSeenAt) ?? "在线" : "离线",
    };

    /// <summary>把最后在线时间转成人话。超过一天就给日期，不再算小时。</summary>
    public static string? RelativeTime(long? epochMs)
    {
        if (epochMs is null or 0) return null;
        var t = DateTimeOffset.FromUnixTimeMilliseconds(epochMs.Value).ToLocalTime();
        var span = DateTimeOffset.Now - t;
        if (span.TotalSeconds < 60) return "刚刚在线";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays} 天前";
        return t.ToString("M月d日");
    }
}
