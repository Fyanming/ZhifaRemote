using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RemoteDesk.App.Media;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 终端面板。两端共用：
///   · 控制端：把按键转发给对端（对端 shell 在本机跑）
///   · 被控端：本地跑 ConPTY，把输出转发给对端
///
/// 「控制端本地渲染 + 对端执行」是刻意的：如果让对端渲染成图片再传，
/// 就没有选中复制、没有 Ctrl+F、也没有系统缩放了。
/// </summary>
public partial class TerminalPanel : UserControl
{
    private readonly VtParser _parser = new();
    private readonly StringBuilder _buffer = new();
    private RemoteSession? _session;
    private ushort _streamId = 1;

    private ConPtySession? _localPty;
    private readonly DispatcherTimer _flushTimer;

    private bool _isHost;
    private const int MaxBufferChars = 200_000;

    public TerminalPanel()
    {
        InitializeComponent();

        // 输出合并刷新：ConPTY 可能每几毫秒吐一次，逐次改 TextBox 会卡住 UI。
        // 16ms 一批，肉眼等同于实时。
        _flushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _flushTimer.Tick += (_, _) => Flush();

        _parser.TextEmitted += OnParsedText;
        _parser.ScreenCleared += () => { _buffer.Clear(); Screen.Text = ""; };

        Loaded += (_, _) => Screen.Focus();
        SizeChanged += (_, _) => PushResize();
    }

    public void SetSession(RemoteSession session, bool isHost)
    {
        // 重复调用要先把上一次的订阅摘掉：这个面板会被「关掉再打开」，
        // 不清的话一次输出会被处理两遍，表现为终端里每行都重复
        if (_session is not null && !ReferenceEquals(_session, session))
        {
            _session.TerminalReceived -= OnTerminalReceived;
            _localPty?.Dispose();
            _localPty = null;
        }

        _session = session;
        _isHost = isHost;

        _session.TerminalReceived += OnTerminalReceived;

        if (isHost)
        {
            // 被控端：本地起 shell，把输出发过去
            _localPty = new ConPtySession();
            _localPty.Output += bytes =>
            {
                _ = _session.SendTerminalAsync(_streamId, TerminalCodec.BuildData(bytes));
            };
            _localPty.Exited += code =>
            {
                _ = _session.SendTerminalAsync(_streamId, TerminalCodec.BuildExit(code));
            };

            if (_localPty.Start(100, 28, TerminalCodec.ShellKind.PowerShell)) return;

            Append("[本地终端启动失败]\r\n");
        }
    }

    /// <summary>控制端在会话建立后调用：请求对端开一个 shell。</summary>
    public void RequestRemoteShell()
    {
        if (_session is null) return;
        _ = _session.SendTerminalAsync(_streamId,
            TerminalCodec.BuildOpen(100, 28, TerminalCodec.ShellKind.PowerShell));
    }

    private void OnTerminalReceived(ushort streamId, byte[] payload)
    {
        if (streamId != _streamId) return;
        if (!TerminalCodec.TryParse(payload, out var kind, out var body, out var cols, out var rows)) return;

        // body 是 ReadOnlySpan，不能跨 await/lambda 捕获，先拷成数组
        var data = body.ToArray();

        Dispatcher.InvokeAsync(() =>
        {
            switch (kind)
            {
                case TerminalCodec.Open:
                    if (_isHost && _localPty is null)
                        _localPty = new ConPtySession();
                    break;

                case TerminalCodec.Data:
                    // 对端输出：走解析器去掉转义再显示
                    _parser.Feed(data);
                    break;

                case TerminalCodec.Exit:
                    Append("\r\n[进程已退出]\r\n");
                    break;

                case TerminalCodec.Resize:
                    _localPty?.Resize(cols, rows);
                    break;
            }
        });
    }

    private void OnParsedText(string s)
    {
        _buffer.Append(s);

        // 环形丢弃：终端日志可以无限长，但 UI 只保留最后 20 万字符，
        // 否则 TextBox 的渲染会越来越慢，最后连滚动都卡
        if (_buffer.Length > MaxBufferChars)
            _buffer.Remove(0, _buffer.Length - MaxBufferChars);

        if (!_flushTimer.IsEnabled) _flushTimer.Start();
    }

    private void Append(string s)
    {
        _buffer.Append(s);
        if (!_flushTimer.IsEnabled) _flushTimer.Start();
    }

    private void Flush()
    {
        _flushTimer.Stop();
        Screen.Text = _buffer.ToString();
        Screen.CaretIndex = Screen.Text.Length;
        Screen.ScrollToEnd();
    }

    // ===================== 输入 =====================

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_session is null) return;

        var bytes = MapKey(e);
        if (bytes is null) return;

        e.Handled = true;

        if (_isHost)
        {
            _localPty?.Write(bytes);
        }
        else
        {
            // 控制端：本地不回显，等对端输出回来再显示 —— 保证两边看到的是同一份内容
            _ = _session.SendTerminalAsync(_streamId, TerminalCodec.BuildData(bytes));
        }
    }

    /// <summary>
    /// 把 WPF 按键映射成终端需要的字节序列。
    /// 这里只映射控制键与常用编辑键：可打印字符交给 TextComposition 处理，
    /// 否则中文输入法会被绕过（IME 上屏的是组合结果，不是 Key）。
    /// </summary>
    private static byte[]? MapKey(KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        switch (e.Key)
        {
            case Key.Enter: return new byte[] { 0x0D };
            case Key.Back: return new byte[] { 0x7F };
            case Key.Tab: return new byte[] { 0x09 };
            case Key.Escape: return new byte[] { 0x1B };
            case Key.Up: return Encoding.ASCII.GetBytes("\x1b[A");
            case Key.Down: return Encoding.ASCII.GetBytes("\x1b[B");
            case Key.Right: return Encoding.ASCII.GetBytes("\x1b[C");
            case Key.Left: return Encoding.ASCII.GetBytes("\x1b[D");
            case Key.Home: return Encoding.ASCII.GetBytes("\x1b[H");
            case Key.End: return Encoding.ASCII.GetBytes("\x1b[F");
            case Key.Delete: return Encoding.ASCII.GetBytes("\x1b[3~");
            case Key.PageUp: return Encoding.ASCII.GetBytes("\x1b[5~");
            case Key.PageDown: return Encoding.ASCII.GetBytes("\x1b[6~");
            case Key.Insert: return Encoding.ASCII.GetBytes("\x1b[2~");
        }

        if (!ctrl) return null;

        // Ctrl+C 是中断：必须有，否则远程 shell 里跑飞的命令停不下来
        if (e.Key == Key.C) return new byte[] { 0x03 };
        if (e.Key == Key.D) return new byte[] { 0x04 };
        if (e.Key == Key.Z) return new byte[] { 0x1A };
        if (e.Key == Key.L) return new byte[] { 0x0C };
        if (e.Key == Key.A) return new byte[] { 0x01 };
        if (e.Key == Key.E) return new byte[] { 0x05 };
        if (e.Key == Key.U) return new byte[] { 0x15 };
        if (e.Key == Key.K) return new byte[] { 0x0B };
        if (e.Key == Key.W) return new byte[] { 0x17 };
        return null;
    }

    /// <summary>
    /// 可打印字符与中文输入。用 PreviewTextInput 而不是 KeyDown：
    /// 后者拿不到 IME 上屏的结果，中文用户会发现自己一个字都打不进去。
    /// </summary>
    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_session is null || string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;

        var bytes = Encoding.UTF8.GetBytes(e.Text);
        if (_isHost) _localPty?.Write(bytes);
        else _ = _session.SendTerminalAsync(_streamId, TerminalCodec.BuildData(bytes));
    }

    private void PushResize()
    {
        if (_localPty is null && !_isHost) return;

        // 用字符宽度反算列数：等宽 13px，行高 18px
        var cols = (ushort)Math.Clamp((int)(Screen.ActualWidth / 7.8), 20, 300);
        var rows = (ushort)Math.Clamp((int)(Screen.ActualHeight / 18), 5, 100);

        if (_isHost)
        {
            _localPty?.Resize(cols, rows);
        }
        else if (_session is not null)
        {
            _ = _session.SendTerminalAsync(_streamId, TerminalCodec.BuildResize(cols, rows));
        }
    }

    public void Close()
    {
        _flushTimer.Stop();
        if (_session is not null) _session.TerminalReceived -= OnTerminalReceived;
        _localPty?.Dispose();
        _localPty = null;
        _session = null;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(Screen.SelectedText)) return;
        try { Clipboard.SetText(Screen.SelectedText); Motion.Pulse(CopyButton); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _buffer.Clear();
        Screen.Text = "";
        Screen.Focus();
    }
}
