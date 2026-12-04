using System.Runtime.InteropServices;

namespace RemoteDesk.App.Services;

/// <summary>
/// 「我是不是那个真正坐在电脑前面的人」。
///
/// 这一层之所以存在，是因为远程桌面类软件有一条不成文的前提：
/// **被控端进程必须和「用户正在看的那个桌面」在同一个会话（session）里。**
/// GDI 的 BitBlt 截不到别的会话的桌面（拿到的是黑屏），SendInput 也只会注入到
/// 自己所在会话的输入队列里——别的会话里的鼠标一动不动。
///
/// 踩过的坑：用 SSH/远程 shell 起进程时，进程落在服务会话（session 0）或者
/// 当前没有交互桌面的用户会话里。程序一切正常、日志干净、能连上、画面也有（黑屏），
/// 但"鼠标移出窗口再回来就拖不动"这种诡异现象就是这么来的——注入根本没送达。
///
/// 这里只做一件事：比对 WTSGetActiveConsoleSessionId（物理控制台/当前活动会话）
/// 与本进程会话号，不等就明确告警，而不是让用户对着一个"连上了但干什么都没反应"的画面猜。
/// </summary>
public static class SessionGuard
{
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    private const int WTSUserName = 5;
    private const int WTSConnectState = 8;
    private const int WTSActive = 0;

    /// <summary>本进程所在的会话号。</summary>
    public static uint CurrentSessionId
    {
        get
        {
            return ProcessIdToSessionId((uint)Environment.ProcessId, out var sid) ? sid : 0;
        }
    }

    /// <summary>当前活动控制台会话号（0xFFFFFFFF 表示没有已登录的交互会话）。</summary>
    public static uint ActiveConsoleSessionId => WTSGetActiveConsoleSessionId();

    /// <summary>进程是否运行在「用户正在看的那个桌面」上。</summary>
    public static bool IsOnActiveDesktop
    {
        get
        {
            var active = ActiveConsoleSessionId;
            return active != 0xFFFFFFFF && CurrentSessionId == active;
        }
    }

    /// <summary>
    /// 启动时自检 + 记一条明确的日志。
    /// 返回 false 表示本进程不在活动桌面上：此时被控端应当告警（但不退出——
    /// 用户可能只是暂时切到了锁屏，锁屏恢复后同一会话仍可继续）。
    /// </summary>
    public static bool VerifyAndLog()
    {
        uint sid = 0;
        try
        {
            sid = CurrentSessionId;
            var active = ActiveConsoleSessionId;
            var ok = active != 0xFFFFFFFF && sid == active;

            if (ok)
            {
                AppLog.Info($"运行会话自检通过：session={sid}");
            }
            else
            {
                AppLog.Warn(
                    $"运行会话不自检：本进程 session={sid}，当前活动桌面 session={active}。"
                    + "若此程序是被控端，画面会是黑屏且鼠标/键盘注入无效——"
                    + "请以已登录用户的身份在交互桌面里启动它（不要用 SSH/服务方式拉起）。");
            }
            return ok;
        }
        catch (Exception ex)
        {
            AppLog.Debug("运行会话自检失败：" + ex.Message);
            return true; // 查不出来就别吓用户
        }
    }

    /// <summary>某个会话当前是否处于 Active（有登录用户并且桌面已解锁）。</summary>
    public static bool IsSessionActive(int sessionId)
    {
        IntPtr buf = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTSConnectState, out buf, out var n) || n < 4)
                return false;
            return Marshal.ReadInt32(buf) == WTSActive;
        }
        catch { return false; }
        finally { if (buf != IntPtr.Zero) WTSFreeMemory(buf); }
    }

    /// <summary>会话对应的登录用户名（取不到返回空串）。</summary>
    public static string SessionUserName(int sessionId)
    {
        IntPtr buf = IntPtr.Zero;
        try
        {
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTSUserName, out buf, out var n) && n > 1)
                return Marshal.PtrToStringUni(buf) ?? "";
            return "";
        }
        catch { return ""; }
        finally { if (buf != IntPtr.Zero) WTSFreeMemory(buf); }
    }
}
