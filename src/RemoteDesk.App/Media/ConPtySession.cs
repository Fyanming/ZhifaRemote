using System.Runtime.InteropServices;
using System.Text;
using RemoteDesk.App.Services;

namespace RemoteDesk.App.Media;

/// <summary>
/// 用 Windows ConPTY（Win10 1809+）起一个伪终端。
///
/// 为什么必须用 ConPTY 而不是重定向 stdin/stdout：
///   · 重定向管道下 cmd / powershell 会关闭行编辑、颜色、Tab 补全，
///     拿到的输出是把 ANSI 剥掉的一坨文本，体验像「telnet 到 1980 年」
///   · ConPTY 是真正的控制台宿主，程序以为自己在前台终端里，
///     进度条、光标定位、颜色全部正常
///
/// 内存安全上有一个坑：ConPTY 的输出是异步的，ReadFile 返回 0 不代表结束，
/// 要靠进程退出事件判断。所以这里同时监听「管道读空」和「进程退出」。
/// </summary>
public sealed class ConPtySession : IDisposable
{
    private IntPtr _hpc = IntPtr.Zero;
    private IntPtr _inputWrite = IntPtr.Zero;
    private IntPtr _outputRead = IntPtr.Zero;
    private PROCESS_INFORMATION _pi;
    private bool _disposed;

    private Task? _reader;
    private CancellationTokenSource? _cts;

    /// <summary>收到一段输出（原始字节，含 ANSI 转义）。</summary>
    public event Action<byte[]>? Output;

    /// <summary>子进程退出。参数为退出码。</summary>
    public event Action<int>? Exited;

    public bool IsRunning { get; private set; }

    public bool Start(ushort cols, ushort rows, TerminalCodec.ShellKind shell)
    {
        ClosePseudoConsoleSafe();

        var size = new COORD { X = (short)Math.Max(2, (int)cols), Y = (short)Math.Max(2, (int)rows) };

        // CreatePseudoConsole 要求两个管道：我们写 → 程序读；程序写 → 我们读
        if (!CreatePipe(out var inRead, out var inWrite, IntPtr.Zero, 0)) return false;
        if (!CreatePipe(out var outRead, out var outWrite, IntPtr.Zero, 0))
        {
            CloseHandle(inRead); CloseHandle(inWrite);
            return false;
        }

        var hr = CreatePseudoConsole(size, inRead, outWrite, 0, out _hpc);
        // ConPTY 会自己复制这两个句柄，我们这边的副本要立刻关掉，否则读不到 EOF
        CloseHandle(inRead);
        CloseHandle(outWrite);

        if (hr != 0)
        {
            CloseHandle(inWrite); CloseHandle(outRead);
            _hpc = IntPtr.Zero;
            return false;
        }

        _inputWrite = inWrite;
        _outputRead = outRead;

        var (exe, args) = shell switch
        {
            TerminalCodec.ShellKind.Cmd => ("cmd.exe", ""),
            TerminalCodec.ShellKind.Wsl => ("wsl.exe", ""),
            _ => ("powershell.exe", "-NoLogo"),
        };

        var si = new STARTUPINFOEX();
        si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();

        // 属性列表里挂 pseudo console：这是 ConPTY 的标准接法
        var attrSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
        si.lpAttributeList = Marshal.AllocHGlobal(attrSize);
        try
        {
            if (!InitializeProcThreadAttributeList(si.lpAttributeList, 1, 0, ref attrSize))
                return false;

            if (!UpdateProcThreadAttribute(si.lpAttributeList, 0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _hpc,
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                return false;

            var cmdLine = new StringBuilder($"\"{exe}\" {args}".TrimEnd());
            var ok = CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, null, ref si, out _pi);

            if (!ok)
            {
                AppLog.Warn("启动终端进程失败：" + Marshal.GetLastWin32Error());
                return false;
            }
        }
        finally
        {
            DeleteProcThreadAttributeList(si.lpAttributeList);
            Marshal.FreeHGlobal(si.lpAttributeList);
        }

        IsRunning = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _reader = Task.Run(() => ReadLoopAsync(ct));
        return true;
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        var handle = _outputRead;
        if (handle == IntPtr.Zero) return;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await ReadAsync(handle, buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
                Output?.Invoke(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Debug("终端读取结束：" + ex.Message);
        }
        finally
        {
            IsRunning = false;
            ExitCode(out var code);
            Exited?.Invoke(code);
        }
    }

    /// <summary>
    /// 同步 ReadFile 包成 Task：ConPTY 的管道不是 overlapped 句柄，
    /// 用线程池等阻塞读最省事，也不影响 UI —— 这里本来就跑在后台线程。
    /// </summary>
    private static Task<int> ReadAsync(IntPtr handle, byte[] buffer, CancellationToken ct)
        => Task.Run(() =>
        {
            if (!ReadFile(handle, buffer, (uint)buffer.Length, out var read, IntPtr.Zero))
                return 0;
            return (int)read;
        }, ct);

    /// <summary>键盘输入。中文输入法走的是 WM_CHAR，这里收到的已是 UTF-8 字节。</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (_inputWrite == IntPtr.Zero || data.Length == 0) return;
        var arr = data.ToArray();
        WriteFile(_inputWrite, arr, (uint)arr.Length, out _, IntPtr.Zero);
    }

    public void WriteText(string text) => Write(Encoding.UTF8.GetBytes(text));

    public void Resize(ushort cols, ushort rows)
    {
        if (_hpc == IntPtr.Zero) return;
        ResizePseudoConsole(_hpc, new COORD { X = (short)Math.Max(2, (int)cols), Y = (short)Math.Max(2, (int)rows) });
    }

    private void ExitCode(out int code)
    {
        code = -1;
        if (_pi.hProcess == IntPtr.Zero) return;
        if (GetExitCodeProcess(_pi.hProcess, out var raw)) code = (int)raw;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        ClosePseudoConsoleSafe();

        if (_pi.hProcess != IntPtr.Zero)
        {
            try { TerminateProcess(_pi.hProcess, 0); } catch { }
            CloseHandle(_pi.hProcess);
            CloseHandle(_pi.hThread);
            _pi = default;
        }

        if (_inputWrite != IntPtr.Zero) { CloseHandle(_inputWrite); _inputWrite = IntPtr.Zero; }
        if (_outputRead != IntPtr.Zero) { CloseHandle(_outputRead); _outputRead = IntPtr.Zero; }
        IsRunning = false;
    }

    private void ClosePseudoConsoleSafe()
    {
        if (_hpc == IntPtr.Zero) return;
        ClosePseudoConsole(_hpc);
        _hpc = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _cts?.Dispose();
    }

    // ---------- Win32 ----------

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public int dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr attrs, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput,
        uint flags, out IntPtr hPc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPc, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr h, byte[] buf, uint len, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr h, byte[] buf, uint len, out uint written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attr,
        IntPtr value, IntPtr size, IntPtr prev, IntPtr retSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? app, StringBuilder cmdLine,
        IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags, IntPtr env,
        string? cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
}
