using System.Runtime.InteropServices;

namespace RemoteDesk.App.Services;

/// <summary>
/// 低级键盘钩子：拦截 Windows 系统保留热键（Win+D / Win+E / Win+R / Alt+Tab / Ctrl+Esc 等）。
///
/// 为什么必须用 WH_KEYBOARD_LL：Win+D、Alt+Tab 这类组合键由 Windows 在窗口过程之前
/// 就直接消费掉，WPF 的 PreviewKeyDown/PreviewKeyUp  tunnel 事件根本收不到。
/// 表现就是「在远控窗口按 Win+D，控制端自己回到了桌面」——本机响应了，远端没收到。
/// 低级钩子在事件送达任何窗口之前拿到它，返回 1 即可吞掉，再转成输入事件发往远端。
///
/// 只在远控窗口激活、且 ShouldIntercept() 为真时拦截，避免影响用户本机其它程序。
/// 钩子回调运行在安装它的线程（UI 线程）的消息循环上，转发输入是安全的。
/// </summary>
public sealed class SystemKeyHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    private const int VkLwin = 0x5B;
    private const int VkRwin = 0x5C;
    private const int VkTab = 0x09;
    private const int VkEscape = 0x1B;
    private const int VkLmenu = 0xA4; // 左 Alt
    private const int VkRmenu = 0xA5; // 右 Alt
    private const int VkControl = 0x11;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly HookProc _proc;
    private IntPtr _hook;
    private bool _winDown;
    private bool _disposed;

    /// <summary>是否处于「远控输入捕获」状态。false 时钩子完全放行。</summary>
    public Func<bool>? ShouldIntercept { get; set; }

    /// <summary>拦截到的按键。vk=虚拟键码，down=true 表示按下。</summary>
    public Action<int, bool>? KeyIntercepted { get; set; }

    public SystemKeyHook() => _proc = Callback;

    public void Install()
    {
        if (_hook != IntPtr.Zero || _disposed) return;
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            AppLog.Warn("低级键盘钩子安装失败：Win+D 等系统热键将无法转发到远端");
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && ShouldIntercept?.Invoke() == true)
        {
            var vk = Marshal.ReadInt32(lParam);
            var msg = wParam.ToInt32();
            var down = msg is WmKeyDown or WmSysKeyDown;
            var up = msg is WmKeyUp or WmSysKeyUp;

            if (down || up)
            {
                var altDown = (GetAsyncKeyState(VkLmenu) & 0x8000) != 0 ||
                              (GetAsyncKeyState(VkRmenu) & 0x8000) != 0;
                var ctrlDown = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
                var isWin = vk is VkLwin or VkRwin;

                if (isWin) _winDown = down;

                // 需要吞掉并转发的系统热键：
                //  · Win 键本身（含 Win+D/E/R/L/M… 组合）——Win 按下期间的所有键都拦
                //  · Alt+Tab（系统任务切换）
                //  · Ctrl+Esc（打开开始菜单，等价 Win）
                var swallow = isWin || _winDown ||
                              (vk == VkTab && altDown) ||
                              (vk == VkEscape && ctrlDown);

                if (swallow)
                {
                    try { KeyIntercepted?.Invoke(vk, down); }
                    catch { /* 转发失败也不能影响本机输入链 */ }
                    return new IntPtr(1); // 吞掉：不传给任何窗口/系统
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }
}
