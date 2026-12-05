using System;
using System.IO;
using System.Runtime.InteropServices;
using RemoteDesk.App.Services;

namespace RemoteDesk.App.Media;

/// <summary>
/// 被控端会话期间隐藏系统光标（v1.2.53）。
///
/// 为什么：控制端已经用本地预测合成光标（零延迟、跟手），被控端桌面里再出现一只
/// 真实光标就会「双鼠标」——当被控端环境存在软件光标合成（指针轨迹、某些显示驱动、
/// 远程会话）时，DXGI 桌面图像会把这只真实光标一起采进画面：控制端用户看到
/// 「跟手的合成光标 + 滞后的画面内光标」，观感就是“被控端的鼠标有延迟”。
/// 隐藏被控端系统光标是远控软件的标准做法（画面里只剩控制端合成的唯一一只）。
///
/// 实现：SetSystemCursor 把系统全套光标换成一张透明 .cur（运行时生成），
/// 会话结束 SystemParametersInfo(SPI_SETCURSORS) 一次性恢复用户原光标方案。
/// 注意三点：
///   1. SetSystemCursor 会吃掉传入的句柄，每个槽位都要重新加载；
///   2. 替换后系统里全是透明光标——控制端要显示的光标图标必须在替换**之前**
///      就编码成 PNG 字节缓存（见 <see cref="ArrowIconPng"/>）。v1.2.53 曾用
///      CopyIcon 副本在替换后编码，WPF 的 HIcon 转换对副本的 AND 掩码平面
///      处理异常，把掩码画成箭头下方的一条黑线（现场截图实锤）；
///   3. 进程崩溃会留下「无光标」的桌面：启动时若发现标记文件立即恢复。
/// </summary>
public static class HostCursorSuppressor
{
    private static readonly object Gate = new();
    private static bool _active;
    private static byte[]? _arrowIconPng;
    private static string? _markerPath;

    /// <summary>当前是否处于隐藏状态。</summary>
    public static bool Active { get { lock (Gate) return _active; } }

    /// <summary>替换前用活体系统箭头编码好的 PNG（隐藏期间发给控制端画精灵用）。
    /// null 表示编码失败，调用方应退回普通编码路径。</summary>
    public static byte[]? ArrowIconPng
    {
        get { lock (Gate) return _arrowIconPng; }
    }

    /// <summary>开始隐藏（幂等）。失败只记日志，不影响会话。</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_active) return;
            try
            {
                var curPath = EnsureTransparentCursorFile();
                if (curPath is null) return;

                // 替换前先把系统箭头编码成 PNG（走与未隐藏时完全相同的活体句柄路径，
                // 渲染结果和过去一年一致）。SetSystemCursor 之后系统里就没有箭头可编了。
                _arrowIconPng = GdiScreenSource.EncodeIconPng(LoadCursor(IntPtr.Zero, 32512 /* OCR_NORMAL */));
                if (_arrowIconPng is null)
                    AppLog.Warn("预编码箭头图标失败：隐藏期间控制端将沿用旧图标外观");

                int failed = 0;
                foreach (var id in CursorIds)
                {
                    var h = LoadCursorFromFile(curPath);
                    if (h == IntPtr.Zero || !SetSystemCursor(h, (uint)id)) failed++;
                }
                if (failed >= CursorIds.Length)
                {
                    AppLog.Warn("隐藏系统光标失败（所有槽位替换均未成功），保持原光标");
                    RestoreNow();
                    return;
                }

                _markerPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RemoteDesk", "cursor-suppressed.flag");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_markerPath)!);
                    File.WriteAllText(_markerPath, "1");
                }
                catch { /* 标记失败只影响崩溃恢复 */ }

                _active = true;
                AppLog.Info("已隐藏被控端系统光标（会话期间，画面由控制端合成光标）");
            }
            catch (Exception ex)
            {
                AppLog.Warn("隐藏系统光标异常：" + ex.Message);
            }
        }
    }

    /// <summary>恢复用户光标方案（幂等）。</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            if (!_active) return;
            RestoreNow();
        }
    }

    /// <summary>进程崩溃后遗留的隐藏状态：启动时检测标记文件并恢复。</summary>
    public static void RecoverIfNeeded()
    {
        try
        {
            var marker = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RemoteDesk", "cursor-suppressed.flag");
            if (File.Exists(marker))
            {
                RestoreNow();
                AppLog.Info("检测到上次异常退出的光标隐藏状态，已恢复系统光标");
            }
        }
        catch { /* 恢复失败不影响启动 */ }
    }

    private static void RestoreNow()
    {
        _active = false;
        try
        {
            _arrowIconPng = null;
            // SPI_SETCURSORS：从注册表重载当前用户的光标方案，一次恢复全部槽位
            SystemParametersInfo(0x0057 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0);
            if (_markerPath != null)
            {
                try { File.Delete(_markerPath); } catch { }
                _markerPath = null;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("恢复系统光标异常：" + ex.Message);
        }
    }

    /// <summary>生成 32×32 全透明 .cur（CUR 格式：XOR 全 0 + AND 掩码全 1 = 完全透明）。</summary>
    private static string? EnsureTransparentCursorFile()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RemoteDesk", "cache");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "transparent.cur");
            if (File.Exists(path) && new FileInfo(path).Length == 22 + 40 + 32 * 32 * 4 + 32 * 4)
                return path;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            using var w = new BinaryWriter(fs);
            // ICONDIR（type=2 表示 cursor）
            w.Write((ushort)0); w.Write((ushort)2); w.Write((ushort)1);
            // ICONDIRENTRY
            w.Write((byte)32); w.Write((byte)32); w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)0); w.Write((ushort)0);            // 热点
            w.Write((uint)(40 + 32 * 32 * 4 + 32 * 4));        // bytesInRes
            w.Write((uint)22);                                 // imageOffset
            // BITMAPINFOHEADER（高度 = XOR+AND 两倍）
            w.Write(40); w.Write(32); w.Write(64); w.Write((ushort)1); w.Write((ushort)32);
            w.Write(0L); w.Write(0L); w.Write(0L); w.Write(0L);
            // XOR：全 0（透明黑）
            for (var i = 0; i < 32 * 32; i++) w.Write(0u);
            // AND 掩码：全 1（完全透明）
            for (var i = 0; i < 32 * 4; i++) w.Write((byte)0xFF);
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Warn("生成透明光标文件失败：" + ex.Message);
            return null;
        }
    }

    private static readonly int[] CursorIds =
    [
        32512, // OCR_NORMAL   箭头
        32513, // OCR_IBEAM    工字梁
        32514, // OCR_WAIT     等待（沙漏/圈）
        32515, // OCR_CROSS    十字
        32516, // OCR_UP       上箭头
        32642, // OCR_SIZENWSE ↘↖
        32643, // OCR_SIZENESW ↙↗
        32644, // OCR_SIZEWE   ↔
        32645, // OCR_SIZENS   ↕
        32646, // OCR_SIZEALL  移动
        32648, // OCR_NO       禁止
        32649, // OCR_HAND     手型
        32650, // OCR_APPSTARTING 箭头+后台运行
        32651, // OCR_HELP     箭头+问号
    ];

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadCursorFromFile(string lpFileName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
