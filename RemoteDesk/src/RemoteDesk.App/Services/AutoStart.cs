using System.IO;
using Microsoft.Win32;

namespace RemoteDesk.App.Services;

/// <summary>
/// 开机自启。
///
/// 用 HKCU 的 Run 键而不是任务计划：Run 键不需要管理员权限，
/// 而且用户在「任务管理器 → 启动」里能自己关掉——把开关权留在用户手上，
/// 比装一个隐藏的计划任务更让人放心。
/// </summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RemoteDesk";

    /// <summary>当前是否已注册自启。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            AppLog.Warn("读取自启项失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 应用设置。<paramref name="enable"/> = false 时删除键值。
    /// 失败不抛：用户可能没有注册表写权限（受控办公机），
    /// 这时把开关回滚到真实状态，避免 UI 显示「已开启」但实际没生效。
    /// </summary>
    public static bool Apply(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null) return false;

            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                // --minimized 让自启时直接进托盘，不要开机就弹一个窗口在脸上
                key.SetValue(ValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
            }
            else if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            AppLog.Info("开机自启 " + (enable ? "已开启" : "已关闭"));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            AppLog.Warn("设置开机自启失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 启动时对账：注册表里的状态才是真相。
    /// 用户在任务管理器里关掉过自启，settings.json 里仍然是 true，
    /// 不修正的话设置页会一直显示「已开启」。
    /// </summary>
    public static void Reconcile()
    {
        var actual = IsEnabled();
        if (actual == Settings.Current.StartWithWindows) return;
        AppLog.Info($"自启状态与设置不一致（注册表={actual}），以注册表为准");
        Settings.Current.StartWithWindows = actual;
        Settings.Current.Save();
    }
}
