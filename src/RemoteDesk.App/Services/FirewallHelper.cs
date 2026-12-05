using System.Diagnostics;
using System.Security.Principal;

namespace RemoteDesk.App.Services;

/// <summary>
/// 防火墙自愈。局域网直连（UDP 广播发现 + P2P 打洞）要求本进程能收到入站 UDP；
/// Windows 防火墙默认拦掉所有未知程序的入站，于是出现典型「单向通」：
/// 出站探针能发出去，对端的应答/媒体帧进不来——广播发现失败、打洞超时、画面走中继。
/// 同类产品的安装器都会在装机时放行自己，我们是单文件绿色运行，规则得自己补。
/// </summary>
public static class FirewallHelper
{
    private const string RuleUdp = "RemoteDesk Media (UDP In)";
    private const string RuleTcp = "RemoteDesk Media (TCP In)";

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 为当前 exe 添加 UDP/TCP 入站放行规则。需要管理员权限；普通权限下会失败并返回 false，
    /// 上层用 <see cref="AddRulesElevated"/> 走 UAC 弹窗补规则。
    /// 规则按 exe 全路径匹配：用户换目录/换版本号后路径变了，所以每次启动都重新对齐。
    /// </summary>
    public static bool TryAddSelfRules()
    {
        var exe = ExePath;
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            Run("advfirewall firewall delete rule", $"name=\"{RuleUdp}\"");   // 旧规则可能指向旧路径，先清
            Run("advfirewall firewall delete rule", $"name=\"{RuleTcp}\"");
            var ok = Run("advfirewall firewall add rule",
                        $"name=\"{RuleUdp}\" dir=in action=allow program=\"{exe}\" protocol=udp profile=any enable=yes");
            Run("advfirewall firewall add rule",
                $"name=\"{RuleTcp}\" dir=in action=allow program=\"{exe}\" protocol=tcp profile=any enable=yes");
            return ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>普通权限下触发一次 UAC 弹窗，由 netsh 提权执行同样的放行。用户拒绝返回 false。</summary>
    public static bool AddRulesElevated()
    {
        var exe = ExePath;
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            // 三条命令塞进同一次 UAC：runas 的 cmd 里用 & 串联，netsh 不认 & 必须由 cmd 解析。
            var del = $"netsh advfirewall firewall delete rule name=\"{RuleUdp}\" >nul & " +
                      $"netsh advfirewall firewall delete rule name=\"{RuleTcp}\" >nul";
            var add = $"netsh advfirewall firewall add rule name=\"{RuleUdp}\" dir=in action=allow " +
                      $"program=\"{exe}\" protocol=udp profile=any enable=yes & " +
                      $"netsh advfirewall firewall add rule name=\"{RuleTcp}\" dir=in action=allow " +
                      $"program=\"{exe}\" protocol=tcp profile=any enable=yes";
            Process.Start(new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                // 命令行不以引号开头，避免 cmd /c 对「引号开头」参数剥首尾引号切碎路径。
                Arguments = $"/c {del} & {add}",
            });
            return true;
        }
        catch { return false; }
    }

    private static string? ExePath =>
        Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;

    private static bool Run(string action, string args)
    {
        var psi = new ProcessStartInfo("netsh")
        {
            Arguments = $"{action} {args}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(10_000);
        return p is null || (p.HasExited && p.ExitCode == 0);
    }
}
