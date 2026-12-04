using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace RemoteDesk.App.Services;

/// <summary>
/// 托盘图标。
///
/// 没有引 WinForms 的 NotifyIcon：那会把一整块 Framework 拖进依赖里，
/// 而且 WinForms 的菜单在深色模式下是白的。这里直接用 Shell_NotifyIcon + WPF 自绘菜单，
/// 外观和主界面一致，体积也不涨。
/// </summary>
public sealed class TrayService : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    private const int NIM_ADD = 0;
    private const int NIM_MODIFY = 1;
    private const int NIM_DELETE = 2;

    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;
    private const int NIF_INFO = 0x10;

    private readonly HwndSource _source;
    private readonly IntPtr _icon;
    private bool _added;

    /// <summary>双击图标 / 点「打开主界面」。</summary>
    public event Action? OpenRequested;

    /// <summary>菜单里的动作。</summary>
    public event Action? SettingsRequested;
    public event Action? QuitRequested;

    /// <summary>托盘提示里是否显示「本机可被连接」。</summary>
    private string _tip = "RemoteDesk";

    public TrayService(string tooltip, IntPtr? icon = null)
    {
        _tip = Trim(tooltip);

        // 消息窗口：隐藏的、只有 1x1 大，专门收托盘回调
        var p = new HwndSourceParameters("RemoteDeskTray")
        {
            Width = 1,
            Height = 1,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0,
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);

        if (icon is { } provided)
        {
            _icon = provided;
            _ownedIcon = false;
        }
        else
        {
            _icon = LoadDefaultIcon();
            _ownedIcon = _icon != IntPtr.Zero;
        }

        Add();
    }

    /// <summary>
    /// 图标句柄是不是我们自己创建的。ExtractIcon / SHGetFileInfo 返回的 HICON
    /// 必须由调用方 DestroyIcon，否则每开关一次托盘就漏一个句柄；
    /// 而外部传进来的图标不归我们管，销毁它会让对方后续使用直接崩溃。
    /// </summary>
    private bool _ownedIcon;

    private static IntPtr LoadDefaultIcon()
    {
        // 用程序自身的图标，避免额外资源文件
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
        {
            var n = ExtractIcon(IntPtr.Zero, exe, 0);
            if (n != IntPtr.Zero) return n;
        }
        var sfi = new SHFILEINFO();
        return SHGetFileInfo(exe ?? ".", 0, ref sfi, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x000000100)
            ? sfi.hIcon
            : IntPtr.Zero;
    }

    private void Add()
    {
        if (_icon == IntPtr.Zero) { AppLog.Warn("托盘图标资源缺失，跳过托盘"); return; }

        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _source.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _icon,
        };
        data.szTip = _tip;
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (!_added) AppLog.Warn("托盘图标注册失败（可能是资源管理器未就绪）");
    }

    public void UpdateTip(string tooltip)
    {
        _tip = Trim(tooltip);
        if (!_added) return;
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _source.Handle,
            uID = 1,
            uFlags = NIF_TIP,
        };
        data.szTip = _tip;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>气泡提示。只用于「有人连进来了」这种需要用户立刻知道的事。</summary>
    public void Notify(string title, string message)
    {
        if (!_added) return;
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _source.Handle,
            uID = 1,
            uFlags = NIF_INFO,
        };
        data.szInfoTitle = Trim(title, 63);
        data.szInfo = Trim(message, 255);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_TRAYICON) return IntPtr.Zero;

        switch ((int)lParam & 0xFFFF)
        {
            case WM_LBUTTONDBLCLK:
                OpenRequested?.Invoke();
                handled = true;
                break;
            case WM_LBUTTONUP:
                OpenRequested?.Invoke();
                handled = true;
                break;
            case WM_RBUTTONUP:
                ShowMenu();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            // 用主窗口的资源，深色模式下菜单不会突然变白
            Style = Application.Current.TryFindResource("TrayMenu") as Style,
        };

        var open = new MenuItem { Header = "打开主界面" };
        open.Click += (_, _) => OpenRequested?.Invoke();
        menu.Items.Add(open);

        var settings = new MenuItem { Header = "设置" };
        settings.Click += (_, _) => SettingsRequested?.Invoke();
        menu.Items.Add(settings);

        menu.Items.Add(new Separator());

        var quit = new MenuItem { Header = "退出 RemoteDesk" };
        quit.Click += (_, _) => QuitRequested?.Invoke();
        menu.Items.Add(quit);

        menu.IsOpen = true;
    }

    private static string Trim(string s) => Trim(s, 127);

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        if (_added)
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _source.Handle,
                uID = 1,
            };
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        _source.RemoveHook(WndProc);
        _source.Dispose();
        if (_ownedIcon && _icon != IntPtr.Zero) DestroyIcon(_icon);
    }

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public int dwState;
        public int dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public int uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string exeFileName, int iconIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetFileInfo(string path, uint attr, ref SHFILEINFO info, uint cb, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
