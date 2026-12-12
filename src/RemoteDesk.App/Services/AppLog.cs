using System.IO;
using System.Text;
using System.Threading.Channels;

namespace RemoteDesk.App.Services;

/// <summary>
/// 极简文件日志。不引日志框架：远程控制软件的日志量很小，
/// 但出问题时用户能不能把日志发出来，直接决定能不能定位。
/// 按天滚，只保留 7 天，单文件上限 4MB。
///
/// v1.2.68 重写为**异步日志**——这是「窗口一块块消失」系列卡顿的最后一块拼图：
/// 旧实现每行日志都 File.AppendAllText（完整走一遍打开→写→关），而 UDP 接收循环、
/// 帧解析等关键路径**每个包都同步写一行调试日志**。Debug 日志开启时，画面流的
/// 上千数据报/秒把接收循环的时间全部耗在文件 I/O 上，内核 4MB 接收缓冲几秒灌满，
/// 于是内核开始成批丢包——这就是「ping 0% 丢包但应用大量丢包」的原因（ICMP 走
/// 内核，不经这个被日志阻塞的应用接收循环）。
///
/// 现在写入方只做一次无锁入队（百纳秒级），专职线程批量写盘。
/// 即使 Debug 日志全开，关键路径也不再被日志拖累。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static string _dir = "";
    private static bool _ready;

    // v1.2.68：异步写盘队列与专职写线程。无界队列 + 内存上限兜底：
    // 磁盘卡死时最多积压 8 万行（约 10MB），超限丢最旧的保命而不是无限膨胀。
    private static readonly Channel<string> Queue =
        Channel.CreateBounded<string>(new BoundedChannelOptions(80_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

    static AppLog()
    {
        // 专职写盘线程：批量取行、批量写、批量 flush，把文件 I/O 摊薄到最小。
        _ = Task.Run(async () =>
        {
            var writer = default(StreamWriter);
            var writerDate = "";
            try
            {
                while (await Queue.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (Queue.Reader.TryRead(out var line))
                    {
                        var date = DateTime.Now.ToString("yyyyMMdd");
                        if (writer is null || date != writerDate)
                        {
                            writer?.Dispose();
                            EnsureReady();
                            writerDate = date;
                            writer = new StreamWriter(
                                new FileStream(Path.Combine(_dir, $"app-{date}.log"),
                                    FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024),
                                Encoding.UTF8);
                        }
                        await writer.WriteLineAsync(line).ConfigureAwait(false);

                        // v1.2.68：单文件上限改为按已写字节估算（旧逻辑每次写前 stat 文件，
                        // 又是一次文件系统调用）。超限换 .1 备份继续。
                        if (writer.BaseStream.Length > 4 * 1024 * 1024)
                        {
                            writer.Dispose();
                            var file = Path.Combine(_dir, $"app-{writerDate}.log");
                            try { File.Move(file, file + ".1", overwrite: true); } catch { /* 忽略 */ }
                            writer = new StreamWriter(
                                new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024),
                                Encoding.UTF8);
                        }
                    }
                    if (writer is not null)
                        await writer.FlushAsync().ConfigureAwait(false);
                }
            }
            catch { /* 写盘线程死了不能影响主流程 */ }
            finally { writer?.Dispose(); }
        });
    }

    public static string Directory_ => _dir;

    public static void Initialize()
    {
        EnsureReady();
        Prune();
        Info("启动 v" + AppInfo.Version);
    }

    private static void EnsureReady()
    {
        if (_ready) return;
        _dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk", "logs");
        Directory.CreateDirectory(_dir);
        _ready = true;
    }

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public static void Error(string message, Exception? ex = null) => Write("ERR ", message, ex);

    /// <summary>协议/网络层的关键路径跟踪。默认关闭，排障时在设置里打开。</summary>
    public static void Debug(string message)
    {
        if (!Settings.Current.DebugLogging) return;
        Write("DBG ", message, null);
    }

    private static void Write(string level, string message, Exception? ex)
    {
        if (!_ready) return;
        var line = new StringBuilder(64)
            .Append(DateTime.Now.ToString("HH:mm:ss.fff"))
            .Append(' ').Append(level).Append(' ')
            .Append(message);
        if (ex is not null)
            line.Append(Environment.NewLine).Append(ex);

        // v1.2.68：只入队，不碰文件系统。队列满时 DropOldest 自动保命。
        Queue.Writer.TryWrite(line.ToString());
    }

    private static void Prune()
    {
        try
        {
            foreach (var f in Directory.GetFiles(_dir, "app-*.log*"))
            {
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7))
                    File.Delete(f);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

public static class AppInfo
{
    public const string ProductName = "纸伐远程";
    public const string Version = "1.2.68";
}
