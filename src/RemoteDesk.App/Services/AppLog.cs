using System.IO;
using System.Text;

namespace RemoteDesk.App.Services;

/// <summary>
/// 极简文件日志。不引日志框架：远程控制软件的日志量很小，
/// 但出问题时用户能不能把日志发出来，直接决定能不能定位。
/// 按天滚，只保留 7 天，单文件上限 4MB。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static string _dir = "";
    private static bool _ready;

    public static string Directory_ => _dir;

    public static void Initialize()
    {
        if (_ready) return;
        _dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk", "logs");
        Directory.CreateDirectory(_dir);
        _ready = true;
        Prune();
        Info("启动 v" + AppInfo.Version);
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
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("HH:mm:ss.fff"))
            .Append(' ').Append(level).Append(' ')
            .Append(message);
        if (ex is not null)
            line.Append(Environment.NewLine).Append(ex);

        var file = Path.Combine(_dir, $"app-{DateTime.Now:yyyyMMdd}.log");
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 4 * 1024 * 1024)
                    File.Move(file, file + ".1", overwrite: true);
                File.AppendAllText(file, line.ToString() + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 日志写不进去不能影响主流程
        }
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
    public const string Version = "1.2.64";
}


