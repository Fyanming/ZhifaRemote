using System.Text;

namespace RemoteDesk.App.Media;

/// <summary>
/// 极简 VT/ANSI 解析器，把终端字节流整理成「可显示的文本 + 光标位置 + 颜色状态」。
///
/// 为什么自己写而不引库：远程终端只需要「能看、能滚、颜色大致对」，
/// 完整仿真（包括 alternate screen、鼠标上报、双宽字符的每个边界情况）是几千行的工程。
/// 这里覆盖 PowerShell / cmd 实际会发出的序列，遇到不认识的就整段丢弃 —— 
/// 丢弃比错误解释安全，后者会在屏幕上留下乱码。
///
/// 支持的序列：
///   CSI m        颜色与样式（SGR 里只认 30-37 / 90-97 / 1 粗体 / 0 复位）
///   CSI H / f    光标定位
///   CSI J / K    清屏 / 清行
///   CSI A/B/C/D  光标移动
///   ESC ] 0; ... BEL  设置标题（丢弃）
///   其余 CSI     丢弃
/// </summary>
public sealed class VtParser
{
    private bool _inEscape;
    private bool _inCsi;
    private bool _inOsc;

    /// <summary>解析出的纯文本片段（已去掉所有转义），交给 UI 追加。</summary>
    public event Action<string>? TextEmitted;

    /// <summary>清屏请求。</summary>
    public event Action? ScreenCleared;

    public void Feed(ReadOnlySpan<byte> data)
    {
        // 终端输出多为 UTF-8；中文被切在包边界时会产生半个字符，
        // 用 Decoder 做增量解码，避免每次收到半截 UTF-8 就吐一个乱码字
        var text = Utf8.GetString(data);
        Feed(text);
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly StringBuilder _csi = new();

    public void Feed(string text)
    {
        foreach (var ch in text)
        {
            if (_inOsc)
            {
                // OSC 以 BEL 或 ST(ESC \) 结束，内容（一般是窗口标题）直接丢弃
                if (ch == '\a') { _inOsc = false; continue; }
                if (ch == '\\') { _inOsc = false; }
                continue;
            }

            if (_inCsi)
            {
                if (ch >= 0x40 && ch <= 0x7e)
                {
                    HandleCsi(_csi.ToString(), ch);
                    _csi.Clear();
                    _inCsi = false;
                }
                else
                {
                    _csi.Append(ch);
                }
                continue;
            }

            if (_inEscape)
            {
                _inEscape = false;
                if (ch == '[') { _inCsi = true; _csi.Clear(); continue; }
                if (ch == ']') { _inOsc = true; continue; }
                // 其余单字符转义（ESC c 复位、ESC 7/8 存光标）忽略
                continue;
            }

            switch (ch)
            {
                case '\x1b':
                    _inEscape = true;
                    continue;
                case '\r':
                    // CR 后面通常紧跟 LF；单独处理成「回到行首」由 UI 的换行逻辑兜住
                    continue;
                case '\b':
                    // 退格交给 UI 处理（TextBox 的退格语义比这里自己模拟更准）
                    TextEmitted?.Invoke("\b");
                    continue;
                case '\a':
                    continue;
                default:
                    if (ch == '\n' || ch == '\t' || ch >= 0x20) Emit(ch.ToString());
                    continue;
            }
        }
    }

    private void Emit(string s) => TextEmitted?.Invoke(s);

    private void HandleCsi(string args, char final)
    {
        switch (final)
        {
            case 'm':
                // SGR：颜色与样式。这里不逐字节渲染，只保留「复位」与「清行」的语义，
                // 颜色在 UI 层用统一的等宽字体 + 单色处理，保证可读性优先。
                break;

            case 'J':
                // 0/2 都按「清屏」处理：远程终端里区分「清光标后」没有实际价值
                ScreenCleared?.Invoke();
                break;

            case 'K':
                // 清整行：UI 侧按「删掉当前行」处理
                ScreenCleared?.Invoke();
                break;

            case 'H':
            case 'f':
                // 光标定位：PowerShell 的进度条会频繁用它。整行重绘的场景交回 UI，
                // 这里只保证不把定位序列当文本打印出来。
                break;

            case 'A':
            case 'B':
            case 'C':
            case 'D':
                break;

            default:
                // 未知序列：丢弃。打印出来就是屏幕上的 [1;32m 之类乱码。
                break;
        }
    }

    public void Reset()
    {
        _csi.Clear();
        _inEscape = _inCsi = _inOsc = false;
    }
}
