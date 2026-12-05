using System.IO;
using System.Windows;
using System.Windows.Media;

namespace RemoteDesk.App.Services;

public enum AppTheme
{
    FollowSystem,
    Light,
    Dark,
}

/// <summary>
/// 主题切换。只替换 Light.xaml / Dark.xaml 这一个字典，
/// Tokens / Controls 不动，所以切换是瞬时的，不需要重建任何控件。
/// </summary>
public static class ThemeManager
{
    private static readonly Uri LightUri = new("Themes/Light.xaml", UriKind.Relative);
    private static readonly Uri DarkUri = new("Themes/Dark.xaml", UriKind.Relative);

    public static AppTheme CurrentTheme { get; private set; } = AppTheme.FollowSystem;
    public static bool IsDark { get; private set; }

    /// <summary>主题变化（用于让自绘控件重绘，例如远程画面外的边框颜色）。</summary>
    public static event Action? Changed;

    public static void Apply(AppTheme theme)
    {
        CurrentTheme = theme;
        var dark = theme == AppTheme.Dark ||
                   (theme == AppTheme.FollowSystem && IsSystemDark());
        IsDark = dark;

        var app = Application.Current;
        if (app is null) return;

        var dicts = app.Resources.MergedDictionaries;
        var uri = dark ? DarkUri : LightUri;

        // 先移除旧的配色字典，再插入新的：顺序决定覆盖关系，
        // 必须插在 Tokens 之后、Controls 之前的位置，否则 Controls 里的
        // StaticResource 已经解析成旧颜色，切换后会出现「一半新一半旧」。
        for (var i = dicts.Count - 1; i >= 0; i--)
        {
            var src = dicts[i].Source?.OriginalString;
            if (src is not null && (src.EndsWith("Light.xaml") || src.EndsWith("Dark.xaml")))
                dicts.RemoveAt(i);
        }
        // 位置 1 = 紧跟 Tokens 之后。索引必须写死，不能 Insert(0)：
        // 排在 Tokens 前面会导致 Tokens 里的 StaticResource 找不到颜色键。
        dicts.Insert(1, new ResourceDictionary { Source = uri });

        Changed?.Invoke();
    }

    /// <summary>
    /// 读系统的应用主题偏好（Windows 10 1809+ 的颜色模式）。
    /// 读不到就当浅色，不做抛异常处理 —— 主题猜错不影响功能。
    /// </summary>
    public static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int i && i == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static Color AccentColor => IsDark
        ? Color.FromRgb(0x4C, 0x9B, 0xFF)
        : Color.FromRgb(0x0A, 0x63, 0xD6);
}
