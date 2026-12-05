using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using RemoteDesk.App.Services;
using RemoteDesk.Core;
using RemoteDesk.Core.Session;

namespace RDProbe;

/// <summary>
/// 无界面端到端探针（v1.2.46 引入，排障/验收用）。
///
/// 它复用真实客户端代码（AppServices + SessionCoordinator + PortForwardClient），
/// 只是不起 WPF 界面，因此可以在被控端/控制端任意一台机器上验证：
///   · 连接、握手、媒体到达、媒体路由（LAN / 公网 P2P / 中继）
///   · 连续多次连接（对应「二次连接超时」）
///   · 端口映射（本机监听 → 被控端白名单端口）
///   · 输入 → 光标回报的往返延迟（对应「不跟手」）
///
/// 用法：
///   RDProbe.exe connect [times]            连续连接，打印耗时/帧率/路由
///   RDProbe.exe forward <local> <remote>   建立会话并在本机监听 local 转发到远端 remote
///   RDProbe.exe full [local] [remote]      连接 + 测媒体 + 端口映射回环测试
///   RDProbe.exe cursor [--relay] [n]       光标跟随 + 单向延迟统计
///   RDProbe.exe capture                    本机采集源自检（需交互会话）
/// 环境变量 RD_USER/RD_PASS 提供测试账号；不要把真实口令写进源码。
/// 被控端名字用 RD_HOST_NAME 匹配（默认 DESKTOP-N24G7E3）。
/// </summary>
internal static class Program
{
    private static string User => Environment.GetEnvironmentVariable("RD_USER")
        ?? throw new InvalidOperationException("请先设置环境变量 RD_USER / RD_PASS");
    private static string Pass => Environment.GetEnvironmentVariable("RD_PASS")
        ?? throw new InvalidOperationException("请先设置环境变量 RD_USER / RD_PASS");
    private static string HostName => Environment.GetEnvironmentVariable("RD_HOST_NAME") ?? "DESKTOP-N24G7E3";

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        var cmd = args.FirstOrDefault() ?? "full";
        try
        {
            if (cmd == "capture") return CaptureTest();
            if (cmd == "decodebench") return DecodeBench();
            if (cmd == "timerbench") return await TimerBenchAsync();

            await EnsureLoginAsync();
            var target = await ResolveTargetAsync();

            switch (cmd)
            {
                case "connect":
                    return await ConnectOnlyAsync(int.TryParse(args.ElementAtOrDefault(1), out var n) ? n : 3);

                case "forward":
                {
                    var local = int.Parse(args.ElementAtOrDefault(1) ?? "18080");
                    var remote = int.Parse(args.ElementAtOrDefault(2) ?? "18000");
                    return await ForwardOnlyAsync(target, local, remote, 0);
                }

                case "cursor":
                    if (args.Contains("--relay")) Settings.Current.ForceRelay = true;
                    var count = int.TryParse(args.Skip(1).FirstOrDefault(a => !a.StartsWith("--")), out var c) ? c : 30;
                    return await CursorTestAsync(target, count);

                default:
                {
                    var local = int.TryParse(args.ElementAtOrDefault(1), out var l) ? l : 18080;
                    var remote = int.TryParse(args.ElementAtOrDefault(2), out var r) ? r : 18000;
                    return await FullAsync(target, local, remote);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL: " + ex);
            return 2;
        }
    }

    /// <summary>
    /// 本地采集自检（不连会话）：分别试 DXGI 与 GDI，报告打开结果、连续采集结果、
    /// DXGI HRESULT 与像素校验和。用于现场判断「0fps」是采集源问题还是会话问题。
    /// </summary>
    private static int CaptureTest()
    {
        AppServices.Initialize();
        var ok = false;

        Console.WriteLine("== DXGI Desktop Duplication ==");
        using (var dxgi = new RemoteDesk.App.Media.DxgiScreenSource())
        {
            if (!dxgi.Open())
            {
                Console.WriteLine("Open 失败（会用 GDI 回退）");
            }
            else
            {
                Console.WriteLine($"Open 成功 {dxgi.Width}×{dxgi.Height} @({dxgi.OriginX},{dxgi.OriginY})");
                for (var i = 0; i < 10; i++)
                {
                    var captured = dxgi.Capture(needsPixels: true);
                    var px = dxgi.Pixels;
                    long sum = 0;
                    for (var p = 0; p < px.Length; p += 4097) sum += px[p];
                    Console.WriteLine($"  #{i + 1} capture={captured} hr=0x{dxgi.LastAcquireHr:X8} "
                                      + $"fails={dxgi.ConsecutiveFailures} pixels={px.Length} sum={sum}");
                    Thread.Sleep(100);
                }
                ok = dxgi.ConsecutiveFailures == 0;
            }
        }

        Console.WriteLine("== GDI BitBlt ==");
        using (var gdi = new RemoteDesk.App.Media.GdiScreenSource())
        {
            if (!gdi.Open())
            {
                Console.WriteLine("Open 失败");
            }
            else
            {
                Console.WriteLine($"Open 成功 {gdi.Width}×{gdi.Height} @({gdi.OriginX},{gdi.OriginY})");
                for (var i = 0; i < 5; i++)
                {
                    var captured = gdi.Capture(needsPixels: true);
                    var px = gdi.Pixels;
                    long sum = 0;
                    for (var p = 0; p < px.Length; p += 4097) sum += px[p];
                    Console.WriteLine($"  #{i + 1} capture={captured} pixels={px.Length} sum={sum}");
                    Thread.Sleep(100);
                }
                ok = true;
            }
        }

        return ok ? 0 : 1;
    }

        /// <summary>测量一帧 2560×1600 画面在 UI 线程上解码+取像素的耗时（说明“不跟手”的 CPU 侧来源）。</summary>
        /// <summary>测本机 Sleep(1)/Task.Delay(1) 的真实代价，以及 1ms 高精度自旋的 CPU 代价。</summary>
    private static async Task<int> TimerBenchAsync()
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        static extern uint TimeBeginPeriod(uint ms);
        var r = TimeBeginPeriod(1);
        Console.WriteLine($"timeBeginPeriod(1) 返回 {r}");

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 300; i++) Thread.Sleep(1);
        sw.Stop();
        Console.WriteLine($"Thread.Sleep(1) 平均 {sw.Elapsed.TotalMilliseconds / 300:0.00} ms");

        sw.Restart();
        for (var i = 0; i < 300; i++) await Task.Delay(1);
        sw.Stop();
        Console.WriteLine($"Task.Delay(1) 平均 {sw.Elapsed.TotalMilliseconds / 300:0.00} ms");

        sw.Restart();
        for (var i = 0; i < 300; i++)
        {
            var target = sw.Elapsed.TotalMilliseconds + 1.0;
            while (sw.Elapsed.TotalMilliseconds < target) Thread.SpinWait(50);
        }
        sw.Stop();
        Console.WriteLine($"自旋 1ms 平均 {sw.Elapsed.TotalMilliseconds / 300:0.00} ms，CPU 空转约 100% 单核");

        var h = CreateWaitableTimerExW(IntPtr.Zero, null, 0x2, 0x1F0003);
        Console.WriteLine($"高精度定时器句柄 = 0x{h.ToInt64():X}");
        if (h != IntPtr.Zero)
        {
            sw.Restart();
            for (var i = 0; i < 300; i++)
            {
                long due = -10_000;
                SetWaitableTimer(h, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
                WaitForSingleObject(h, 50);
            }
            sw.Stop();
            Console.WriteLine($"高精度定时器 1ms 平均 {sw.Elapsed.TotalMilliseconds / 300:0.00} ms");
            CloseHandle(h);
        }

        // 退而求其次：Sleep(0) + Stopwatch 的 1ms 节拍
        sw.Restart();
        for (var i = 0; i < 300; i++)
        {
            var target = sw.Elapsed.TotalMilliseconds + 1.0;
            while (sw.Elapsed.TotalMilliseconds < target) Thread.Sleep(0);
        }
        sw.Stop();
        Console.WriteLine($"Sleep(0) 节拍 1ms 平均 {sw.Elapsed.TotalMilliseconds / 300:0.00} ms");
        return 0;
    }
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string? name, uint flags, uint access);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr handle, ref long dueTime, int period, IntPtr routine, IntPtr arg, bool resume);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    private static int DecodeBench()
    {
        // 优先用本机真实桌面做素材（比随机噪声更接近真实压缩率/解码量）；抓不到再用噪声。
        byte[]? screen = null;
        var sw0 = new RemoteDesk.App.Media.GdiScreenSource();
        try { if (sw0.Open() && sw0.Capture(true)) screen = sw0.Pixels.ToArray(); } catch { }
        finally { sw0.Dispose(); }

        var w = screen is not null && sw0.Width > 0 ? sw0.Width : 2560;
        var h = screen is not null && sw0.Height > 0 ? sw0.Height : 1600;
        Console.WriteLine($"素材：{(screen is not null ? "本机真实桌面" : "随机噪声")} {w}×{h}");
        var rnd = new Random(1234);
        var tiles = new List<(int X, int Y, int W, int H, byte[] Jpeg)>();
        for (var y = 0; y < h; y += 320)
        {
            var th = Math.Min(320, h - y);
            var px = new byte[w * th * 4];
            if (screen is not null)
                Array.Copy(screen, y * w * 4, px, 0, px.Length);
            else
                rnd.NextBytes(px);
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
                w, th, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, w * 4);
            var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 95 };
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            enc.Save(ms);
            tiles.Add((0, y, w, th, ms.ToArray()));
        }
        Console.WriteLine($"编码 {tiles.Count} 块，合计 {tiles.Sum(t => t.Jpeg.Length) / 1024} KB");

        // 预热
        DecodeOnce(tiles);
        var sw = Stopwatch.StartNew();
        const int rounds = 20;
        for (var i = 0; i < rounds; i++) DecodeOnce(tiles);
        sw.Stop();
        Console.WriteLine($"解码 + CopyPixels 平均 {sw.Elapsed.TotalMilliseconds / rounds:0.0} ms/帧（UI 线程同步执行时，鼠标事件要等这么久）");
        return 0;

        static void DecodeOnce(List<(int X, int Y, int W, int H, byte[] Jpeg)> tiles)
        {
            foreach (var t in tiles)
            {
                using var ms = new MemoryStream(t.Jpeg, writable: false);
                var dec = new System.Windows.Media.Imaging.JpegBitmapDecoder(
                    ms, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                var f = dec.Frames[0];
                var buf = new byte[t.W * t.H * 4];
                f.CopyPixels(buf, t.W * 4, 0);
            }
        }
    }
    private static async Task EnsureLoginAsync()
    {
        AppServices.Initialize();
        var tokens = AppServices.Api.Tokens;
        if (!tokens.IsLoggedIn)
        {
            Console.WriteLine($"登录 {User} …");
            var pair = await AppServices.Auth.LoginAsync(User, Pass);
            tokens.Apply(pair, AppServices.Api.BaseUrl);
            tokens.Save();
        }

        // 老会话文件里可能没有 user 字段；补一次 /me，才能选到账号专属设备身份
        var user = tokens.User;
        if (user is null)
        {
            user = await AppServices.Auth.MeAsync();
            tokens.User = user;
            tokens.Save();
        }

        AppServices.UseIdentityForAccount(user?.Id);
        await AppServices.Presence.RegisterAsync();
        Console.WriteLine($"已登录 {user?.Username}，本机 deviceId={AppServices.Identity.DeviceId}");
        await Task.Delay(500); // 给服务端一点时间刷新在线状态
    }

    private static async Task<ConnectTarget> ResolveTargetAsync()
    {
        var list = await AppServices.Devices.ListAsync(AppServices.Identity.DeviceId);
        Console.WriteLine("设备列表：" + string.Join(" | ", list.Devices.Select(d =>
            $"{d.Name}/{d.DeviceId[..8]}/online={d.Online}/self={d.IsSelf}/lastSeen={d.LastSeenAt}")));
        var host = list.Devices
            .Where(d => !d.IsSelf && d.Online && d.Name.Contains(HostName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.LastSeenAt ?? 0)
            .FirstOrDefault()
            ?? list.Devices.Where(d => !d.IsSelf && d.Online).OrderByDescending(d => d.LastSeenAt ?? 0).FirstOrDefault();
        if (host is null)
        {
            Console.WriteLine("可用设备：" + string.Join(", ",
                list.Devices.Select(d => $"{d.Name}({d.DeviceId[..8]}) online={d.Online}")));
            throw new InvalidOperationException("没有找到目标被控端（检查 RD_HOST_NAME / 对方是否在线）");
        }
        Console.WriteLine($"目标：{host.Name} {host.DeviceId} online={host.Online}");
        return await AppServices.Linker.FromDeviceListAsync(host);
    }

    private static async Task<RemoteSession> ConnectAsync(SessionCoordinator coordinator, ConnectTarget target, int index)
    {
        var sw = Stopwatch.StartNew();
        var session = await coordinator.ConnectAsync(target);
        sw.Stop();
        Console.WriteLine($"[{index}] 连接成功，耗时 {sw.ElapsedMilliseconds} ms，初始路由={session.MediaRoute}");
        return session;
    }

    private static async Task WaitRouteAsync(RemoteSession session, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            if (session.MediaRoute != last)
            {
                last = session.MediaRoute;
                Console.WriteLine($"  媒体路由 → {last}");
            }
            if (last == "P2P") return;
            await Task.Delay(300);
        }
    }

    private static async Task<(int frames, int cursors)> MeasureAsync(RemoteSession session, int seconds)
    {
        var frames = 0;
        var cursors = 0;
        var videoFrames = 0;
        long videoBytes = 0;
        void OnMedia(RemoteDesk.Core.Protocol.MediaPacket _) => Interlocked.Increment(ref frames);
        void OnCursor(ControlCodec.CursorFrame _) => Interlocked.Increment(ref cursors);
        void OnVideo(RemoteDesk.Core.Protocol.VideoFrame frame)
        {
            Interlocked.Increment(ref videoFrames);
            Interlocked.Add(ref videoBytes, frame.Data.Length);
        }
        session.MediaReceived += OnMedia;
        session.CursorReceived += OnCursor;
        session.VideoReceived += OnVideo;
        try
        {
            var sw = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            sw.Stop();
            var fps = (frames + videoFrames) / Math.Max(0.001, sw.Elapsed.TotalSeconds);
            Console.WriteLine($"  收到画面 {frames} 帧(JPEG) + {videoFrames} 帧(视频 {videoBytes / 1024.0:0}kB)，"
                              + $"≈{fps:0.0} fps，光标帧 {cursors} 条");
            // 视频模式下 Media 帧为 0 是正常的：两种通道任一到帧都算通过
            return (frames + videoFrames, cursors);
        }
        finally
        {
            session.MediaReceived -= OnMedia;
            session.CursorReceived -= OnCursor;
            session.VideoReceived -= OnVideo;
        }
    }

    private static async Task<int> ConnectOnlyAsync(int times)
    {
        var failures = 0;
        for (var i = 1; i <= times; i++)
        {
            var coordinator = new SessionCoordinator(AppServices.Trust);
            try
            {
                var session = await ConnectAsync(coordinator, await ResolveTargetAsync(), i);
                await WaitRouteAsync(session, 15);
                var (frames, _) = await MeasureAsync(session, 4);
                if (frames == 0) { Console.WriteLine("  FAIL: 没有收到任何画面帧"); failures++; }
                await session.CloseAsync();
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine($"[{i}] FAIL: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                await coordinator.DisposeAsync();
            }
            await Task.Delay(1500);
        }
        Console.WriteLine(failures == 0 ? $"全部 {times} 次连接成功" : $"失败 {failures}/{times} 次");
        return failures == 0 ? 0 : 1;
    }

    private static async Task<int> ForwardOnlyAsync(ConnectTarget target, int localPort, int remotePort, int index)
    {
        var coordinator = new SessionCoordinator(AppServices.Trust);
        try
        {
            var session = await ConnectAsync(coordinator, target, index);
            await WaitRouteAsync(session, 10);
            var ok = await ForwardTestAsync(session, localPort, remotePort);
            await session.CloseAsync();
            return ok ? 0 : 1;
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    private static async Task<bool> ForwardTestAsync(RemoteSession session, int localPort, int remotePort)
    {
        await using var pf = new PortForwardClient(session);
        pf.StatusChanged += s => Console.WriteLine("  端口映射状态：" + s);

        var rule = new PortForwardRule { LocalPort = localPort, RemotePort = remotePort, Enabled = true };
        if (!pf.Start(rule, out var error))
        {
            Console.WriteLine("  FAIL: 端口映射启动失败：" + error);
            return false;
        }

        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(9));
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, localPort, cts.Token);
            var stream = tcp.GetStream();
            var payload = Encoding.UTF8.GetBytes("RDProbe-HELLO-" + DateTime.Now.Ticks);
            await stream.WriteAsync(payload, cts.Token);
            Console.WriteLine($"  已向本机 {localPort} 发送 {payload.Length} 字节，等待被控端 {remotePort} 回显…");

            var buffer = new byte[4096];
            var read = await stream.ReadAsync(buffer, cts.Token);
            if (read <= 0)
            {
                Console.WriteLine("  FAIL: 映射连接没有返回数据");
                return false;
            }
            var reply = Encoding.UTF8.GetString(buffer, 0, read);
            Console.WriteLine($"  收到 {read} 字节：{reply}");
            var echoed = reply.Contains(Encoding.UTF8.GetString(payload), StringComparison.Ordinal)
                         || reply.Contains("RD-ECHO", StringComparison.Ordinal);
            Console.WriteLine(echoed ? "  PASS: 端口映射端到端可用" : "  FAIL: 返回内容不匹配");
            return echoed;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL: 端口映射异常：" + ex.Message);
            return false;
        }
        finally
        {
            pf.StopAll();
        }
    }

    /// <summary>
    /// 光标跟随 + 单向延迟测试（对应「鼠标乱跳 / 不跟手」）。
    ///
    /// 每个采样点：记录发送时刻，向被控端注入一个归一化坐标，然后等被控端回报的
    /// 光标帧落到该位置，统计「输入发出 → 光标帧回来」的耗时（RTT 的一半即单程感）。
    /// 同时对比回报位置与注入目标的偏差，判断是否「跟得上、落得准」。
    /// </summary>
    private static async Task<int> CursorTestAsync(ConnectTarget target, int sampleCount)
    {
        var coordinator = new SessionCoordinator(AppServices.Trust);
        try
        {
            var session = await ConnectAsync(coordinator, target, 0);
            await WaitRouteAsync(session, 20);

            var latest = new ControlCodec.CursorFrame?[1];
            var seq = 0;
            session.CursorReceived += frame =>
            {
                lock (latest) latest[0] = frame;
                Interlocked.Increment(ref seq);
            };

            // 先标定被控端真实桌面尺寸：把指针推到右下角，用回报坐标反推。
            // （被控端分辨率/缩放会变，写死 1920×1080 会把“位置对得上”误判成“对不上”。）
            async Task<ControlCodec.CursorFrame?> MoveAndWait(ushort nx, ushort ny, int timeoutMs = 500)
            {
                lock (latest) latest[0] = null;
                await session.SendInputAsync(new InputEvent { Kind = InputEventKind.MouseMove, X = nx, Y = ny });
                var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < until)
                {
                    ControlCodec.CursorFrame? f;
                    lock (latest) f = latest[0];
                    if (f is not null) return f;
                    await Task.Delay(1);
                }
                return null;
            }

            var corner0 = await MoveAndWait(0, 0);
            await Task.Delay(60);
            var corner1 = await MoveAndWait(65535, 65535);
            if (corner0 is null || corner1 is null)
            {
                Console.WriteLine("FAIL: 光标标定失败（被控端没有回报光标位置）");
                await session.CloseAsync();
                return 1;
            }
            var remoteW = corner1.Value.X + (corner1.Value.HotX >= 0 ? corner1.Value.HotX : 0) + 1;
            var remoteH = corner1.Value.Y + (corner1.Value.HotY >= 0 ? corner1.Value.HotY : 0) + 1;
            Console.WriteLine($"  被控端桌面标定：{remoteW}×{remoteH}（0,0 → {corner0.Value.X},{corner0.Value.Y}；"
                              + $"右下 → {corner1.Value.X},{corner1.Value.Y}，hot={corner1.Value.HotX},{corner1.Value.HotY}）");
            var errors = 0;
            var tested = 0;
            var latencies = new List<double>();

            // 一条覆盖四角与中心的轨迹，按 sampleCount 循环取点
            var points = new (ushort X, ushort Y)[]
            {
                ((ushort)5000, (ushort)5000), ((ushort)20000, (ushort)10000),
                ((ushort)35000, (ushort)20000), ((ushort)50000, (ushort)30000),
                ((ushort)60000, (ushort)45000), ((ushort)45000, (ushort)60000),
                ((ushort)30000, (ushort)50000), ((ushort)15000, (ushort)60000),
                ((ushort)10000, (ushort)55000), ((ushort)50000, (ushort)55000),
                ((ushort)60000, (ushort)60000), ((ushort)30000, (ushort)30000),
            };

            for (var n = 0; n < sampleCount; n++)
            {
                var (nx, ny) = points[n % points.Length];
                var hotX = latest[0]?.HotX ?? 0;
                var hotY = latest[0]?.HotY ?? 0;
                var expectedX = ControlCodec.Denormalize(nx, remoteW) - Math.Max(0, hotX);
                var expectedY = ControlCodec.Denormalize(ny, remoteH) - Math.Max(0, hotY);

                lock (latest) latest[0] = null;
                var sw = Stopwatch.StartNew();
                await session.SendInputAsync(new InputEvent
                {
                    Kind = InputEventKind.MouseMove,
                    X = nx,
                    Y = ny,
                });

                ControlCodec.CursorFrame? matched = null;
                var deadline = DateTime.UtcNow.AddMilliseconds(400);
                while (DateTime.UtcNow < deadline)
                {
                    ControlCodec.CursorFrame? f;
                    lock (latest) f = latest[0];
                    if (f is { } cur && Math.Abs(cur.X - expectedX) <= 12 && Math.Abs(cur.Y - expectedY) <= 12)
                    {
                        matched = cur;
                        break;
                    }
                    await Task.Delay(1);
                }
                sw.Stop();

                if (matched is null)
                {
                    ControlCodec.CursorFrame? lastFrame; lock (latest) lastFrame = latest[0];
                    Console.WriteLine($"  未匹配：目标({expectedX},{expectedY}) 最新回报={(lastFrame is { } lf ? $"({lf.X},{lf.Y}) hot=({lf.HotX},{lf.HotY})" : "无")}");
                    continue;
                }
                tested++;
                latencies.Add(sw.Elapsed.TotalMilliseconds);

                var dx = Math.Abs(matched.Value.X - expectedX);
                var dy = Math.Abs(matched.Value.Y - expectedY);
                if (dx > 12 || dy > 12)
                {
                    errors++;
                    Console.WriteLine($"  偏差过大 目标({expectedX},{expectedY}) 回报({matched.Value.X},{matched.Value.Y})");
                }

                // 采样间隔要大于一个往返，避免下一次发送与上一次回报混在一起
                await Task.Delay(15);
            }

            // 触发一次「停手后请求精确位置」，确认 0x1C 有回应
            var before = session.CursorFramesReceived;
            await session.SendCursorAsync(ControlCodec.CursorQuery());
            await Task.Delay(200);
            var queryAnswered = session.CursorFramesReceived > before;

            await session.CloseAsync();

            latencies.Sort();
            double p50 = latencies.Count > 0 ? latencies[latencies.Count / 2] : -1;
            double p90 = latencies.Count > 0 ? latencies[(int)(latencies.Count * 0.9)] : -1;
            Console.WriteLine($"光标帧 {seq} 条（收到 {session.CursorFramesReceived} / 乱序丢 {session.CursorFramesDropped}），"
                              + $"点位 {tested}/{sampleCount}，偏差>12px {errors} 个，route={session.MediaRoute}，"
                              + $"P2P对端={session.MediaPeerEndpoint}");
            Console.WriteLine(latencies.Count > 0
                ? $"输入→光标回报延迟：p50={p50:0.0}ms p90={p90:0.0}ms min={latencies[0]:0.0}ms max={latencies[^1]:0.0}ms；"
                  + $"0x1C查询有回应={queryAnswered}"
                : "没有拿到匹配的光标回报，无法统计延迟");

            return errors == 0 && tested >= Math.Max(3, sampleCount / 2) ? 0 : 1;
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    private static async Task<int> FullAsync(ConnectTarget target, int localPort, int remotePort)
    {
        var failures = 0;

        // 第一次：测连接 + 媒体 + 路由 + 端口映射
        var coordinator = new SessionCoordinator(AppServices.Trust);
        try
        {
            var session = await ConnectAsync(coordinator, target, 1);
            await WaitRouteAsync(session, 20);
            var (frames, _) = await MeasureAsync(session, 5);
            if (frames == 0) { Console.WriteLine("FAIL: 没有画面"); failures++; }
            if (!await ForwardTestAsync(session, localPort, remotePort)) failures++;
            await session.CloseAsync();
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            await coordinator.DisposeAsync();
        }

        // 第二次：紧接着重连（对应「二次连接超时」）
        await Task.Delay(1200);
        var second = new SessionCoordinator(AppServices.Trust);
        try
        {
            var session = await ConnectAsync(second, target, 2);
            var (frames, _) = await MeasureAsync(session, 4);
            if (frames == 0) { Console.WriteLine("FAIL: 第二次连接没有画面"); failures++; }
            await session.CloseAsync();
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL(第二次连接): " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            await second.DisposeAsync();
        }

        Console.WriteLine(failures == 0 ? "FULL PASS" : $"FULL FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }
}






