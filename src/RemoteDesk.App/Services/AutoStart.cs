using System.Diagnostics;
using Microsoft.Win32;

namespace RemoteDesk.App.Services;

/// <summary>
/// 开机自启。
///
/// v1.2.56 起改用「最高权限计划任务」而不是 HKCU Run 键：manifest 已改为
/// requireAdministrator（启动即弹 UAC），Run 键在登录时无法静默完成 UAC
/// 提权，会静默失败；计划任务由系统拉起、自带最高权限令牌，既不弹 UAC
/// 也不需要用户在场。任务名 RemoteDesk，在任务计划程序里可见可删，开关权
/// 仍在用户手上。
/// </summary>
public static class AutoStart
{
    private const string TaskName = "RemoteDesk";
    private const string LegacyRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyValueName = "RemoteDesk";

    /// <summary>当前是否已注册自启（计划任务存在即视为开启）。</summary>
    public static bool IsEnabled()
    {
        return RunSchtasks($"/query /tn \"{TaskName}\" /fo csv /nh") == 0;
    }

    /// <summary>
    /// 应用设置。<paramref name="enable"/> = false 时删除计划任务。
    /// 失败不抛：把开关回滚交给调用方按返回值处理，避免 UI 显示「已开启」但实际没生效。
    /// </summary>
    public static bool Apply(bool enable)
    {
        var ok = enable
            ? Enable()
            : RunSchtasks($"/delete /f /tn \"{TaskName}\"") == 0;
        RemoveLegacyRunKey();
        AppLog.Info("开机自启 " + (ok ? (enable ? "已开启" : "已关闭") : "设置失败"));
        return ok;
    }

    private static bool Enable()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;
        // /tr 里要嵌套引号（路径可能带空格 + 带 --minimized 参数）：
        // schtasks 按 CommandLineToArgvW 规则解析，\" 即字面引号。
        var args = $"/create /f /tn \"{TaskName}\" /tr \"\\\"{exe}\\\" --minimized\" "
                   + "/sc onlogon /rl highest /it";
        return RunSchtasks(args) == 0;
    }

    /// <summary>
    /// 启动时对账：计划任务的存在与否才是真相。
    /// 用户在任务计划程序里删掉过任务，settings.json 里仍然是 true，
    /// 不修正的话设置页会一直显示「已开启」。
    /// </summary>
    public static void Reconcile()
    {
        var actual = IsEnabled();
        RemoveLegacyRunKey();
        if (actual == Settings.Current.StartWithWindows) return;
        AppLog.Info($"自启状态与设置不一致（计划任务={actual}），以计划任务为准");
        Settings.Current.StartWithWindows = actual;
        Settings.Current.Save();
    }

    /// <summary>清理 v1.2.55 及之前写在 HKCU Run 键的旧自启项（requireAdministrator 后它会失效）。</summary>
    private static void RemoveLegacyRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKey, writable: true);
            if (key?.GetValue(LegacyValueName) is not null)
            {
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
                AppLog.Info("已清理旧的 Run 键自启项");
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug("清理旧 Run 键自启项失败：" + ex.Message);
        }
    }

    private static int RunSchtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return -1;
            p.WaitForExit(5000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch (Exception ex)
        {
            AppLog.Warn("schtasks 执行失败：" + args, ex);
            return -1;
        }
    }
}
