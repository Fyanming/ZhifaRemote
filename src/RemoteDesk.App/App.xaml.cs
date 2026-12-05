using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.App.Views;

namespace RemoteDesk.App;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 必须最先设置：媒体与动画系统在第一次创建窗口时就会读这些开关，
        // 之后再改只会影响新窗口，已经建好的控件仍然按旧设置走。
        RenderOptions.ProcessRenderMode = RenderMode.Default;
        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata(60));

        base.OnStartup(e);

        // 上次异常退出可能遗留「系统光标被隐藏」的状态（被控端隐藏光标是会话级行为，
        // 崩溃时来不及恢复）：启动第一时间查标记文件并恢复，避免用户桌面没光标。
        Media.HostCursorSuppressor.RecoverIfNeeded();

        // 单实例：两个实例同时登录同一台设备，服务端上会互相把对方挤成离线，
        // 表现为「设备列表里本机一会儿在线一会儿离线」，极难排查。
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\ZhifaRemote.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            // 带上版本号：升级时最容易踩的坑就是「旧进程还在托盘里，双击新 exe 被这里挡住」，
            // 用户以为已经换了版本，实际跑的还是旧代码，问题自然「修了也没用」。
            MessageBox.Show(
                $"纸伐远程已经在运行，本次启动的版本是 {AppInfo.Version}。\n\n" +
                "如果要换成新版本，请先从任务栏托盘右键退出旧版本，再双击新的 exe。",
                "纸伐远程", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // 全局异常兜底必须在任何初始化之前挂上：初始化本身就是最容易抛异常的地方
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) AppLog.Error("未处理的后台异常", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Warn("未观察的任务异常（已吞掉，不影响运行）", args.Exception);
            args.SetObserved();
        };

        var startMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-m", StringComparison.OrdinalIgnoreCase));

        try
        {
            AppServices.Initialize();

            // 会话自检必须在窗口起来之前：被控端如果跑在「不是用户正在看的那个桌面」的会话里，
            // 画面会黑屏、鼠标键盘注入全部无效，而界面看上去一切正常。
            // 这种情况九成是进程被 SSH/服务/计划任务以别的身份拉起来的，日志必须写死这件事。
            SessionGuard.VerifyAndLog();

            // 防火墙对齐：管理员权限下静默放行自己（被控端计划任务即管理员权限，开机就修好）；
            // 普通权限下会失败，只记日志——设置页的「局域网直连」卡片有一键放行出口。
            _ = Task.Run(() =>
            {
                try
                {
                    if (!FirewallHelper.IsElevated)
                    {
                        AppLog.Info("防火墙：当前非管理员权限，跳过静默放行（LAN 直连需要放行入站）");
                        return;
                    }
                    AppLog.Info(FirewallHelper.TryAddSelfRules()
                        ? "防火墙：已放行本程序 UDP/TCP 入站（LAN 直连可用）"
                        : "防火墙：放行规则写入失败，LAN 直连可能被拦截");
                }
                catch { /* 增强项，失败不影响启动 */ }
            });

            ThemeManager.Apply(Settings.Current.Theme);
            AutoStart.Reconcile();

            var window = new MainWindow(startMinimized);
            MainWindow = window;
            // 托盘常驻，所以不能靠「最后一个窗口关闭」来退出
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.Show();
        }
        catch (Exception ex)
        {
            AppLog.Error("启动失败", ex);
            MessageBox.Show(
                "RemoteDesk 启动失败：\n\n" + ex.Message +
                "\n\n日志目录：\n" + AppLog.Directory_,
                "纸伐远程", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// UI 线程异常。分两类处理：
    ///   1. 网络与 IO 异常：远程软件里这些是常态（对方断网、服务器重启），
    ///      一律吞掉并记日志，绝不让一个 HttpResponseException 把整个程序带走
    ///   2. 其他异常：记日志后仍然放行，让用户看到崩溃而不是「悄悄不再响应」
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;
        AppLog.Error("UI 线程异常：" + ex.Message, ex);

        if (ex is OperationCanceledException or TaskCanceledException)
        {
            e.Handled = true;
            return;
        }

        if (ex is System.Net.Http.HttpRequestException or System.IO.IOException or TimeoutException)
        {
            e.Handled = true;
            return;
        }

        MessageBox.Show(
            "出现了一个未预期的错误：\n\n" + ex.Message +
            "\n\n程序会继续运行。如果反复出现，请把日志发给我们：\n" + AppLog.Directory_,
            "纸伐远程", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 隐私屏兜底：无论因为什么退出（用户关闭、崩溃、被任务管理器结束），
        // 只要是本应用关掉的物理显示器，都必须点亮回来。否则用户回到电脑前
        // 只能面对一块黑屏，长按电源键硬重启——这是最不能接受的失败方式。
        try { VirtualDisplayService.TurnOnDisplays(); } catch { }
        try { AppServices.Api?.Dispose(); } catch { }
        try { _singleInstance?.ReleaseMutex(); } catch { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
