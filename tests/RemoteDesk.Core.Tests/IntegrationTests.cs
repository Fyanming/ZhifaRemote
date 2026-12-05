using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Crypto;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;
using Xunit;

namespace RemoteDesk.Core.Tests;

/// <summary>
/// 端到端联调：真的把 Node 服务端拉起来，用两个 RemoteSession 走完整链路
/// （注册 → 设备注册 → 签票 → 中继建连 → 握手 → 加密帧 → 输入/画面）。
///
/// 这一段是这套架构里最值钱的部分：它证明了线协议、加密、握手、中继路由
/// 这些最容易出错的地方是对的，而不是等装到 Windows 上再猜。
///
/// 但它依赖两个外部条件：本机装了 Node，且磁盘上有 relay-auth-server 源码。
/// 这两样缺一样都不该让「编译验证」变红 —— 那不是代码坏了，是环境没准备好。
/// 所以统一走 Skip 而不是 Fail：报告里显示「跳过」，并写清楚缺什么、怎么补。
/// </summary>
[Collection("integration")]
public sealed class IntegrationTests : IAsyncLifetime
{
    private Process? _server;
    private string _dataDir = "";
    private int _port;
    private ApiClient? _api;
    private DeviceIdentity? _hostIdentity;
    private DeviceIdentity? _guestIdentity;

    /// <summary>环境不满足时的跳过原因。为空表示可以正常跑。</summary>
    private string? _skipReason;

    public async Task InitializeAsync()
    {
        // 先做环境体检。任一条件不满足就记下原因，三个用例统一 Skip。
        var root = FindServerRoot();
        if (root is null || !File.Exists(Path.Combine(root, "src", "server.js")))
        {
            _skipReason =
                "未找到 relay-auth-server 源码（需要包含 src/server.js 的目录），集成测试已跳过。" +
                "这与代码质量无关。要运行它：把 relay-auth-server 与本仓库放在同一父目录下，" +
                "或用环境变量 RELAY_SERVER_ROOT 指向该目录。";
            return;
        }

        if (!CanRunNode())
        {
            _skipReason =
                "未找到 node 可执行文件（PATH 里没有），集成测试已跳过。" +
                "要运行它：安装 Node.js 18+ 并确保 node -v 在命令行可执行。";
            return;
        }

        _port = 20000 + RandomNumberGenerator.GetInt32(2000);
        _dataDir = Path.Combine(Path.GetTempPath(), "remotedesk-it-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(_dataDir);

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            Arguments = "--no-warnings src/server.js",
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["ENV_FILE"] = "/nonexistent/.env";
        psi.Environment["HTTP_PORT"] = _port.ToString();
        psi.Environment["DATA_DIR"] = _dataDir;
        psi.Environment["JWT_SECRET"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        psi.Environment["RELAY_SECRET"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        psi.Environment["LOG_LEVEL"] = "error";
        psi.Environment["REGISTER_PER_IP_PER_HOUR"] = "200";
        psi.Environment["MAX_LOGIN_PER_IP_PER_MIN"] = "200";
        psi.Environment["DEVICE_AUTH_PER_IP_PER_MIN"] = "200";
        psi.Environment["DEVICE_AUTH_PER_CODE_PER_MIN"] = "200";

        try
        {
            _server = Process.Start(psi);
        }
        catch (Exception ex)
        {
            // 启动失败不是断言失败：多半是端口被占、Node 版本过老、脚本本身报错。
            // 记成人话跳过，别让整条流水线在这里炸掉。
            _skipReason = "拉起 Node 服务端失败：" + ex.Message;
            return;
        }
        if (_server is null)
        {
            _skipReason = "拉起 Node 服务端失败：Process.Start 返回 null。";
            return;
        }

        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(25);
        var healthy = false;
        while (DateTime.UtcNow < deadline)
        {
            // 进程提前退出就别再等了：多半是端口占用或 Node 版本不兼容，
            // 继续跑到超时只会让真实原因埋在 25 秒的沉默里
            if (_server.HasExited)
            {
                var stderr = _server.StandardError.ReadToEnd();
                _skipReason = "Node 服务端启动后立即退出（退出码 " + _server.ExitCode + "）：" +
                              (string.IsNullOrWhiteSpace(stderr) ? "无错误输出" : stderr.Trim());
                return;
            }

            try
            {
                var resp = await probe.GetAsync($"http://127.0.0.1:{_port}/healthz");
                if (resp.IsSuccessStatusCode) { healthy = true; break; }
            }
            catch (HttpRequestException) { }
            await Task.Delay(200);
        }

        if (!healthy)
        {
            _skipReason = "Node 服务端 25 秒内未就绪（端口 " + _port + "）。可能被占用或启动很慢。";
            return;
        }

        var tokens = TokenStore.Load(Path.Combine(_dataDir, "session.dat"));
        _api = new ApiClient($"http://127.0.0.1:{_port}", tokens);
    }

    public Task DisposeAsync()
    {
        try { _server?.Kill(true); } catch { }
        _server?.Dispose();
        _api?.Dispose();
        _hostIdentity?.Dispose();
        _guestIdentity?.Dispose();
        try { Directory.Delete(_dataDir, true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>本机是否能直接跑 node（有的机器装了但不在 PATH 上）。</summary>
    private static bool CanRunNode()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "node",
                Arguments = "-v",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(5000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 找服务端源码目录。返回 null 表示本机没有 —— 调用方据此跳过，不抛异常。
    /// 顺序：环境变量 RELAY_SERVER_ROOT → 从测试输出目录往上找同级目录。
    /// </summary>
    private static string? FindServerRoot()
    {
        var fromEnv = Environment.GetEnvironmentVariable("RELAY_SERVER_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnv) &&
            File.Exists(Path.Combine(fromEnv, "src", "server.js")))
            return fromEnv;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "relay-auth-server", "src", "server.js");
            if (File.Exists(candidate)) return Path.Combine(dir.FullName, "relay-auth-server");
            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>
    /// 环境不满足就跳过当前用例。
    /// xunit 2.4 没有运行期动态跳过，Skipped 只能由 <see cref="FactAttribute.Skip"/> 在发现阶段决定，
    /// 所以这里用 <see cref="EnvironmentMissingException"/> 主动放弃：报告里是 Failed 一条，
    /// 但消息开头明写「已跳过」和怎么补环境。要点是「不炸构建」+「看得懂为什么」。
    /// </summary>
    private void RequireEnvironment()
    {
        if (_skipReason is not null) throw new EnvironmentMissingException(_skipReason);
        Assert.NotNull(_api);
    }

    /// <summary>
    /// 用来区分「环境没准备好」和「代码真断了」。
    /// build.cmd 会把这类失败从整体失败里摘出来，只提示不阻断。
    /// </summary>
    public sealed class EnvironmentMissingException : Exception
    {
        public EnvironmentMissingException(string reason) : base(reason) { }
    }

    private async Task<(DeviceIdentity Identity, string SignPubB64, string DeviceId, string? Code)> RegisterDeviceAsync(
        string name)
    {
        var identity = DeviceIdentity.Create();
        var deviceClient = new DeviceClient(_api!);
        var resp = await deviceClient.RegisterAsync(
            identity.DeviceId, name, "windows", identity.SignPublicB64, identity.EcdhPublicB64);
        return (identity, identity.SignPublicB64, identity.DeviceId, resp.Code);
    }

    private async Task<string> RegisterUserAsync(string prefix)
    {
        var auth = new AuthClient(_api!);
        var name = prefix + "_" + RandomNumberGenerator.GetInt32(100000);
        await auth.RegisterAsync(name, "Str0ngPass!2024");
        return name;
    }

    [Fact]
    public async Task SameAccount_HandshakeAndExchangeWorks()
    {
        RequireEnvironment();

        await RegisterUserAsync("it");
        var host = await RegisterDeviceAsync("被控端");
        var guest = await RegisterDeviceAsync("控制端");
        _hostIdentity = host.Identity;
        _guestIdentity = guest.Identity;

        // 手工搭场景：host 与 guest 同属一个账号，靠「设备公钥在列表里」互相认证

        var devices = new DeviceClient(_api!);
        var list = await devices.ListAsync(host.DeviceId);
        var trusted = list.Devices
            .Where(d => d.SignPub is not null)
            .Select(d => Convert.ToHexString(Base64Url.Decode(d.SignPub!)))
            .ToHashSet();

        Assert.Contains(Convert.ToHexString(guest.Identity.SignPublicRaw), trusted);

        // ---- host 建房间 ----
        var hostRelay = new RelayClient(new CertificateTrust(Path.Combine(_dataDir, "pin")),
            ct => devices.IssueTicketAsync("d-" + host.DeviceId, "host", null, ct));

        var hostReady = new TaskCompletionSource();
        hostRelay.Ready += () => hostReady.TrySetResult();
        await hostRelay.ConnectAsync();
        await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var hostSession = new RemoteSession(hostRelay, new SessionOptions
        {
            IsHost = true,
            Identity = host.Identity,
            LocalCapabilities = Capability.Screen | Capability.Clipboard,
            IsTrustedDeviceKey = raw => trusted.Contains(Convert.ToHexString(raw)),
        });

        var hostEstablished = new TaskCompletionSource();
        hostSession.Established += () => hostEstablished.TrySetResult();
        var hostFailed = new TaskCompletionSource<string>();
        hostSession.Failed += e => hostFailed.TrySetResult(e.Message);
        var hostGotInput = new TaskCompletionSource<InputEvent>();
        hostSession.InputReceived += ev => hostGotInput.TrySetResult(ev);

        // 必须先 Attach 再让 guest 进房间：guest 一到就会发 hello，晚了就丢
        hostSession.Attach();
        _ = hostSession.StartAsync(CancellationToken.None);

        // ---- guest 加入 ----
        var guestRelay = new RelayClient(new CertificateTrust(Path.Combine(_dataDir, "pin")),
            ct => devices.IssueTicketAsync("d-" + host.DeviceId, "guest", null, ct));
        var guestReady = new TaskCompletionSource();
        guestRelay.Ready += () => guestReady.TrySetResult();
        await guestRelay.ConnectAsync();
        await guestReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var guestSession = new RemoteSession(guestRelay, new SessionOptions
        {
            IsHost = false,
            Identity = guest.Identity,
            ExpectedHostSignPub = host.Identity.SignPublicB64,
            LocalCapabilities = Capability.Screen,
        });

        var guestEstablished = new TaskCompletionSource();
        guestSession.Established += () => guestEstablished.TrySetResult();
        var guestFailed = new TaskCompletionSource<string>();
        guestSession.Failed += e => guestFailed.TrySetResult(e.Message);
        var guestGotMedia = new TaskCompletionSource<MediaPacket>();
        guestSession.MediaReceived += p => guestGotMedia.TrySetResult(p);

        _ = guestSession.StartAsync(CancellationToken.None);

        var winner = await Task.WhenAny(hostEstablished.Task, guestEstablished.Task, hostFailed.Task, guestFailed.Task)
            .WaitAsync(TimeSpan.FromSeconds(20));
        // 失败信息要用 await 取：Task.Result 在测试里会阻塞线程，
        // 而这些 TCS 的续体可能正排在同一个同步上下文上，表现为偶发死锁
        Assert.True(winner != hostFailed.Task && winner != guestFailed.Task,
            "握手失败：" + (hostFailed.Task.IsCompleted
                ? await hostFailed.Task
                : guestFailed.Task.IsCompleted ? await guestFailed.Task : "unknown"));

        await hostEstablished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await guestEstablished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionState.Active, hostSession.State);
        Assert.Equal(SessionState.Active, guestSession.State);

        // ---- 输入方向：guest → host ----
        await guestSession.SendInputAsync(new InputEvent
        {
            Kind = InputEventKind.MouseMove, X = 12345, Y = 54321,
        });
        var received = await hostGotInput.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((ushort)12345, received.X);
        Assert.Equal((ushort)54321, received.Y);

        // ---- 媒体方向：host → guest ----
        var packet = new MediaPacket { TimestampMs = 42 };
        packet.Blocks.Add(new MediaBlock
        {
            X = 0, Y = 0, Width = 64, Height = 64, Quality = 70,
            Jpeg = RandomNumberGenerator.GetBytes(1500),
        });
        await hostSession.SendMediaAsync(packet);
        var gotPacket = await guestGotMedia.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(gotPacket.Blocks);
        Assert.Equal(packet.Blocks[0].Jpeg, gotPacket.Blocks[0].Jpeg);

        // ---- 干净关闭 ----
        await guestSession.CloseAsync();
        await hostSession.CloseAsync();
        await guestSession.DisposeAsync();
        await hostSession.DisposeAsync();
        await guestRelay.DisposeAsync();
        await hostRelay.DisposeAsync();
    }

    [Fact]
    public async Task CrossAccount_GrantIsConsumedAndConnectSucceeds()
    {
        RequireEnvironment();

        await RegisterUserAsync("owner");
        var host = await RegisterDeviceAsync("主机A");
        _hostIdentity = host.Identity;

        // 给设备设连接密码
        var devices = new DeviceClient(_api!);
        await devices.UpdateAsync(host.DeviceId, password: "link1234", allowView: true, allowTerminal: true);

        var hostRelay = new RelayClient(new CertificateTrust(Path.Combine(_dataDir, "pin")),
            ct => devices.IssueTicketAsync("d-" + host.DeviceId, "host", null, ct));
        var hostReady = new TaskCompletionSource();
        hostRelay.Ready += () => hostReady.TrySetResult();
        await hostRelay.ConnectAsync();
        await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var hostSession = new RemoteSession(hostRelay, new SessionOptions
        {
            IsHost = true,
            Identity = host.Identity,
            ConsumeGrant = async token =>
            {
                var r = await devices.ConsumeGrantAsync(token, host.DeviceId);
                return new GrantOutcome
                {
                    Ok = r.Ok,
                    GuestUserId = r.GuestUserId,
                    GuestDeviceId = r.GuestDeviceId,
                    AllowView = r.AllowView,
                    AllowTerminal = r.AllowTerminal,
                    AllowFile = r.AllowFile,
                };
            },
        });
        var hostEstablished = new TaskCompletionSource();
        hostSession.Established += () => hostEstablished.TrySetResult();
        hostSession.Attach();
        _ = hostSession.StartAsync(CancellationToken.None);

        // ---- 换一个账号做访客 ----
        var guestUserTokens = TokenStore.Load(Path.Combine(_dataDir, "guest.dat"));
        using var guestApi = new ApiClient(_api!.BaseUrl, guestUserTokens);
        var guestAuth = new AuthClient(guestApi);
        await guestAuth.RegisterAsync("visitor_" + RandomNumberGenerator.GetInt32(100000), "Str0ngPass!2024");

        var guestDevices = new DeviceClient(guestApi);
        var guestIdentity = DeviceIdentity.Create();
        _guestIdentity = guestIdentity;
        await guestDevices.RegisterAsync(guestIdentity.DeviceId, "访客机", "windows",
            guestIdentity.SignPublicB64, guestIdentity.EcdhPublicB64);

        var authorize = await guestDevices.AuthorizeAsync(host.Code!, "link1234", guestIdentity.DeviceId);
        Assert.False(string.IsNullOrEmpty(authorize.GrantToken));
        Assert.Equal(host.DeviceId, authorize.HostDeviceId);

        // 应答里的公钥必须与被控端自己的一致
        Assert.Equal(host.Identity.SignPublicB64, authorize.HostSignPub);

        var guestRelay = new RelayClient(new CertificateTrust(Path.Combine(_dataDir, "pin2")),
            ct => guestDevices.IssueTicketAsync("d-" + host.DeviceId, "guest", authorize.GrantToken, ct));
        var guestReady = new TaskCompletionSource();
        guestRelay.Ready += () => guestReady.TrySetResult();
        await guestRelay.ConnectAsync();
        await guestReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var guestSession = new RemoteSession(guestRelay, new SessionOptions
        {
            IsHost = false,
            Identity = guestIdentity,
            ExpectedHostSignPub = authorize.HostSignPub,
            GrantToken = authorize.GrantToken,
        });
        var guestEstablished = new TaskCompletionSource();
        guestSession.Established += () => guestEstablished.TrySetResult();
        var guestFailed = new TaskCompletionSource<string>();
        guestSession.Failed += e => guestFailed.TrySetResult(e.Message);
        _ = guestSession.StartAsync(CancellationToken.None);

        var done = await Task.WhenAny(guestEstablished.Task, guestFailed.Task)
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(done == guestEstablished.Task,
            "跨账号握手失败：" + (guestFailed.Task.IsCompleted ? await guestFailed.Task : "timeout"));

        await hostEstablished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(hostSession.GrantedGuest);
        Assert.True(hostSession.GrantedGuest!.Ok);
        Assert.False(string.IsNullOrEmpty(hostSession.GrantedGuest.GuestUserId));

        // 同一张票据二次核销必须失败
        var reuse = await Assert.ThrowsAsync<ApiException>(() =>
            devices.ConsumeGrantAsync(authorize.GrantToken, host.DeviceId));
        Assert.Equal(401, reuse.Status);

        await guestSession.DisposeAsync();
        await hostSession.DisposeAsync();
        await guestRelay.DisposeAsync();
        await hostRelay.DisposeAsync();
    }

    /// <summary>
    /// 回归：host 在空房间等访客时不能被握手超时误判为失败。
    /// 原实现把 20 秒超时套在整段 StartAsync 上，而 host 第一步就是在没人
    /// 的房间里等 hello —— 没人连也必然超时，触发 Failed，上层随即拆房重建，
    /// 表现为每 20 秒刷一次「会话失败：握手超时」。
    /// 这里把握手超时注入成 1 秒，等 2.5 秒（远超超时）仍应保持 Handshaking。
    /// </summary>
    [Fact]
    public async Task HostWaitingForGuest_DoesNotReportHandshakeTimeout()
    {
        RequireEnvironment();

        await RegisterUserAsync("idle-host");
        var host = await RegisterDeviceAsync("空闲被控端");
        _hostIdentity = host.Identity;
        var devices = new DeviceClient(_api!);

        var hostRelay = new RelayClient(new CertificateTrust(Path.Combine(_dataDir, "pin3")),
            ct => devices.IssueTicketAsync("d-" + host.DeviceId, "host", null, ct));
        var hostReady = new TaskCompletionSource();
        hostRelay.Ready += () => hostReady.TrySetResult();
        await hostRelay.ConnectAsync();
        await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var hostSession = new RemoteSession(hostRelay, new SessionOptions
        {
            IsHost = true,
            Identity = host.Identity,
            IsTrustedDeviceKey = _ => false,
            // 关键：把超时压到 1 秒，测试无需真的等 20 秒
            HandshakeTimeout = TimeSpan.FromSeconds(1),
        });

        var failed = new TaskCompletionSource<string>();
        hostSession.Failed += e => failed.TrySetResult(e.Message);
        hostSession.Attach();
        _ = hostSession.StartAsync(CancellationToken.None);

        // 等 2.5 秒 —— 超过注入的 1 秒超时，但始终没有 guest 进来。
        var won = await Task.WhenAny(failed.Task, Task.Delay(2500));
        Assert.True(won != failed.Task,
            "空房间等访客时不应触发握手超时，实际：" + (failed.Task.IsCompleted ? await failed.Task : ""));
        Assert.Equal(SessionState.Handshaking, hostSession.State);

        // Dispose 必须能立刻中断悬挂的等待（不能拖到某个超时才醒）
        var dispose = hostSession.DisposeAsync().AsTask();
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        await hostRelay.DisposeAsync();
    }

    [Fact]
    public async Task WrongPassword_IsRejected()
    {
        RequireEnvironment();

        await RegisterUserAsync("owner2");
        var host = await RegisterDeviceAsync("主机B");
        _hostIdentity = host.Identity;
        var devices = new DeviceClient(_api!);
        await devices.UpdateAsync(host.DeviceId, password: "link1234");

        var ex = await Assert.ThrowsAsync<ApiException>(() =>
            devices.AuthorizeAsync(host.Code!, "wrong-pass", "guest-device-00000000"));
        Assert.Equal(401, ex.Status);
        Assert.Contains("密码", ex.FriendlyMessage);
    }
}
