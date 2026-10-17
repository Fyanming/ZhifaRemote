using System.IO;
using System.Net;
using System.Text.Json;
using ZhifaRemote.Services.Udp;

namespace ZhifaRemote.Services.Cloud;

/// <summary>服务端返回的同账号设备。</summary>
public sealed record RemoteDevice(string DeviceCode, string Name, bool Online, bool HasLinkPassword, bool Self)
{
    public string Title => Self ? $"{Name}（本机）" : Name;
    public string StatusText => !Online ? "离线" : HasLinkPassword ? "需密码" : "在线";
}

/// <summary>被控端收到的接入请求。</summary>
public sealed record IncomingRequest(string SessionId, string FromCode, string FromName, bool SameAccount);

/// <summary>
/// 云端协调器：把账号登录、信令长连接、UDP 打洞与中继串成一条链路。
/// 同一实例既可作为被控端接收接入，也可作为远控端发起连接，对外只暴露 <see cref="PeerLink"/>。
/// </summary>
public sealed class CloudCoordinator : IDisposable
{
    private const int SignalHelloIntervalMs = 20_000;

    private readonly AccountService _account;
    private ServerApiClient _api;
    private string _serverUrl;
    private readonly UdpTransport _signalTransport = new();
    private readonly UdpTransport _peerTransport = new();

    private readonly object _lock = new();
    private readonly List<PeerLink> _hostLinks = new();
    private readonly HashSet<string> _hostSessions = new();
    private readonly HashSet<string> _guestSessions = new();
    private readonly HashSet<string> _pendingGuest = new();

    private SignalingClient? _signal;
    private PeerConnector? _connector;
    private UdpConnection? _signalChannel;
    private CancellationTokenSource? _heartbeatCts;
    private IPEndPoint? _serverUdp;
    private PeerLink? _guestLink;
    private string _deviceCode = "";
    private string _deviceName = "";
    private string _udpHost = "";
    private int _serverUdpPort;
    private bool _disposed;

    public CloudCoordinator(string serverUrl, AccountService account)
    {
        _serverUrl = serverUrl.TrimEnd('/');
        _account = account;
        _api = new ServerApiClient(_serverUrl);
        _signalTransport.OutgoingConnected += OnSignalConnected;
    }

    public event Action<string>? Log;
    public event Action<IReadOnlyList<RemoteDevice>>? DevicesChanged;
    public event Action<IncomingRequest>? IncomingRequested;
    public event Action<PeerLink>? HostLinkEstablished;
    public event Action<PeerLink>? HostLinkClosed;
    public event Action<PeerLink>? GuestLinkEstablished;
    public event Action<string>? GuestLinkFailed;
    public event Action? AuthExpired;

    public AccountService Account => _account;
    public string ServerUrl => _serverUrl;
    public PeerLink? GuestLink => _guestLink;
    public bool IsRunning => _signal?.IsOpen == true;

    /// <summary>在登录前切换服务端地址（登录界面可修改）。</summary>
    public void SetServerUrl(string url)
    {
        var normalized = url.Trim().TrimEnd('/');
        if (normalized.Length == 0 || normalized == _serverUrl) return;
        _serverUrl = normalized;
        var old = _api;
        _api = new ServerApiClient(_serverUrl);
        old.Dispose();
    }

    public IReadOnlyList<PeerLink> HostLinks
    {
        get
        {
            lock (_lock) return _hostLinks.ToArray();
        }
    }

    public Task<CloudAuth> RegisterAsync(string username, string password, string deviceName, CancellationToken ct)
        => AuthenticateAsync((u, p, d, c) => _api.RegisterAsync(u, p, d, c), username, password, deviceName, ct);

    public Task<CloudAuth> LoginAsync(string username, string password, string deviceName, CancellationToken ct)
        => AuthenticateAsync((u, p, d, c) => _api.LoginAsync(u, p, d, c), username, password, deviceName, ct);

    private async Task<CloudAuth> AuthenticateAsync(
        Func<string, string, string, CancellationToken, Task<CloudAuth>> call,
        string username, string password, string deviceName, CancellationToken ct)
    {
        var auth = await call(username, password, deviceName, ct);
        _account.DeviceName = deviceName;
        _account.SetSession(auth);
        await _account.SaveAsync();
        return auth;
    }

    public void SignOut()
    {
        _ = StopAsync();
        _account.SignOut();
    }

    /// <summary>启动 UDP 与信令长连接，被控端就此可被同账号设备接入。</summary>
    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        if (_disposed || _signal is not null) return IsRunning;
        if (string.IsNullOrEmpty(_account.Token))
        {
            Log?.Invoke("尚未登录，无法启动被控端服务");
            return false;
        }

        _deviceCode = _account.DeviceCode ?? "";
        _deviceName = _account.DeviceName;

        _signal = new SignalingClient();
        _signal.MessageReceived += OnSignalMessage;
        _signal.Closed += OnSignalClosed;

        var uri = new Uri(_serverUrl);
        var scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        var wsUrl = $"{scheme}://{uri.Authority}/ws/signal";
        if (!await _signal.ConnectAsync(wsUrl, _account.Token!, _deviceCode, _deviceName, ct))
        {
            Log?.Invoke(_signal.LastError ?? "信令服务连接失败");
            _signal.Dispose();
            _signal = null;
            return false;
        }
        return true;
    }

    public Task StopAsync()
    {
        _heartbeatCts?.Cancel();
        _heartbeatCts?.Dispose();
        _heartbeatCts = null;

        PeerLink[] links;
        lock (_lock)
        {
            links = _hostLinks.ToArray();
            _hostLinks.Clear();
        }
        foreach (var link in links) link.Close();

        _guestLink?.Close();
        _guestLink = null;
        _connector?.Dispose();
        _connector = null;
        _signal?.Dispose();
        _signal = null;
        _signalChannel = null;
        _serverUdp = null;
        _hostSessions.Clear();
        _guestSessions.Clear();
        _pendingGuest.Clear();
        _signalTransport.Stop();
        _peerTransport.Stop();
        return Task.CompletedTask;
    }

    public Task RefreshDevicesAsync()
        => SendAsync(new { type = "list" });

    public Task SetLinkPasswordAsync(string password)
        => SendAsync(new { type = "link-password", linkPassword = password });

    public async Task<bool> ConnectAsync(string deviceCode, string? linkPassword)
    {
        if (_signal is null || !_signal.IsOpen)
        {
            GuestLinkFailed?.Invoke("信令连接未就绪");
            return false;
        }
        if (string.IsNullOrEmpty(deviceCode) || deviceCode == _deviceCode)
        {
            GuestLinkFailed?.Invoke("请选择其他在线设备");
            return false;
        }
        await SendAsync(new { type = "connect", target = deviceCode, linkPassword });
        return true;
    }

    public async Task DisconnectGuestAsync()
    {
        var link = _guestLink;
        _guestLink = null;
        if (link?.SessionId is { } id)
        {
            await SendAsync(new { type = "bye", sessionId = id });
            _guestSessions.Remove(id);
        }
        link?.Close();
    }

    /// <summary>被控端主动断开某条接入。</summary>
    public async Task RemoveHostLinkAsync(PeerLink link)
    {
        lock (_lock) _hostLinks.Remove(link);
        if (link.SessionId is { } id)
        {
            await SendAsync(new { type = "bye", sessionId = id });
            _hostSessions.Remove(id);
        }
        link.Close();
    }

    private Task SendAsync(object payload) => _signal?.SendAsync(payload) ?? Task.CompletedTask;

    private void OnSignalClosed()
    {
        if (_disposed) return;
        Log?.Invoke("与协调服务端的信令连接已断开");
    }

    private async void OnSignalMessage(JsonElement root)
    {
        try
        {
            var type = ReadString(root, "type");
            switch (type)
            {
                case "auth.ok":
                    await HandleAuthOkAsync(root);
                    break;
                case "auth.error":
                    AuthExpired?.Invoke();
                    Log?.Invoke(ReadString(root, "message") ?? "登录状态已失效");
                    break;
                case "devices":
                    HandleDevices(root);
                    break;
                case "incoming":
                    await HandleIncomingAsync(root);
                    break;
                case "connect.pending":
                    if (ReadString(root, "sessionId") is { } pendingId) _pendingGuest.Add(pendingId);
                    break;
                case "accepted":
                    HandleAccepted(root);
                    break;
                case "connect.error":
                case "rejected":
                    GuestLinkFailed?.Invoke(ReadString(root, "message")
                        ?? (type == "rejected" ? "对方拒绝了本次连接" : "连接失败"));
                    break;
                case "relay.grant":
                    HandleRelayGrant(root);
                    break;
                case "peer.left":
                    HandlePeerLeft(root);
                    break;
                case "link-password.ok":
                    Log?.Invoke(ReadBool(root, "hasLinkPassword") ? "已设置链接密码" : "已清除链接密码");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"处理信令消息失败: {ex.Message}");
        }
    }

    private async Task HandleAuthOkAsync(JsonElement root)
    {
        if (ReadString(root, "deviceCode") is { Length: > 0 } code) _deviceCode = code;
        if (ReadString(root, "deviceName") is { Length: > 0 } name) _deviceName = name;
        if (ReadString(root, "udpHost") is { Length: > 0 } udpHost) _udpHost = udpHost;
        _serverUdpPort = root.TryGetProperty("udpPort", out var port) ? port.GetInt32() : 0;

        if (_account.Current is { } current)
        {
            _account.SetSession(current with { DeviceCode = _deviceCode, DeviceName = _deviceName });
            await _account.SaveAsync();
        }

        Log?.Invoke($"已上线，设备码 {_deviceCode}（{_deviceName}）");
        await StartUdpAsync();
        await RefreshDevicesAsync();
    }

    private async Task StartUdpAsync()
    {
        if (_serverUdpPort <= 0)
        {
            Log?.Invoke("服务端未下发 UDP 端口，无法建立 P2P 通道");
            return;
        }
        var address = await ResolveServerAsync();
        if (address is null)
        {
            Log?.Invoke("无法解析服务端地址，P2P 通道未启用");
            return;
        }

        _serverUdp = new IPEndPoint(address, _serverUdpPort);
        Log?.Invoke($"UDP 打洞/中继入口 {address}:{_serverUdpPort}");
        _peerTransport.Start(0);
        _signalTransport.Start(0);

        _connector = new PeerConnector(_peerTransport, _serverUdp, payload => SendAsync(payload));
        _connector.LinkEstablished += OnLinkEstablished;
        _signalTransport.Connect(_serverUdp, ConnectionKeys.Signal);

        _heartbeatCts = new CancellationTokenSource();
        _ = HeartbeatLoopAsync(_heartbeatCts.Token);
    }

    private async Task<IPAddress?> ResolveServerAsync()
    {
        // 优先使用服务端公告的公网 UDP 入口；HTTP 走 Cloudflare 等代理时域名解析不到真实 UDP 地址
        var host = _udpHost.Length > 0 ? _udpHost : new Uri(_serverUrl).Host;
        if (IPAddress.TryParse(host, out var parsed)) return parsed;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host);
            return addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"解析 {host} 失败: {ex.Message}");
            return null;
        }
    }

    private void OnSignalConnected(UdpConnection connection)
    {
        _signalChannel = connection;
        SendSignalHello();
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(SignalHelloIntervalMs, ct);
                SendSignalHello();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SendSignalHello()
    {
        var channel = _signalChannel;
        if (channel is null || string.IsNullOrEmpty(_deviceCode)) return;
        try
        {
            channel.Send(UdpControl.Encode(UdpControlKind.SignalHello, _deviceCode));
        }
        catch
        {
            // 信令 UDP 连接已断开，心跳下轮重试
        }
    }

    private void HandleDevices(JsonElement root)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        var list = new List<RemoteDevice>();
        foreach (var item in items.EnumerateArray())
        {
            list.Add(new RemoteDevice(
                ReadString(item, "deviceCode") ?? "",
                ReadString(item, "name") ?? "未命名设备",
                ReadBool(item, "online"),
                ReadBool(item, "hasLinkPassword"),
                ReadBool(item, "self")));
        }
        DevicesChanged?.Invoke(list);
    }

    private async Task HandleIncomingAsync(JsonElement root)
    {
        if (ReadString(root, "sessionId") is not { Length: > 0 } sessionId) return;
        var from = root.TryGetProperty("from", out var f) ? f : default;
        var fromCode = ReadString(from, "deviceCode") ?? "";
        var fromName = ReadString(from, "name") ?? "对端";
        var sameAccount = ReadBool(root, "sameAccount");

        lock (_lock) _hostSessions.Add(sessionId);
        IncomingRequested?.Invoke(new IncomingRequest(sessionId, fromCode, fromName, sameAccount));

        // 同账号免密；跨账号由服务端校验链接密码后才下发本请求，因此统一自动接受
        await SendAsync(new { type = "accept", sessionId });
    }

    private void HandleAccepted(JsonElement root)
    {
        if (ReadString(root, "sessionId") is not { Length: > 0 } sessionId) return;
        var peer = root.TryGetProperty("peer", out var p) ? p : default;
        var peerCode = ReadString(peer, "deviceCode") ?? "";
        var peerName = ReadString(peer, "name") ?? "对端";
        var hint = ParseEndpoint(root, "peerEndpoint");

        var isGuest = _pendingGuest.Remove(sessionId) || _guestSessions.Contains(sessionId);
        if (isGuest) _guestSessions.Add(sessionId);

        // 双方按设备码字典序确定 ECDH 方向，保证密钥派生一致
        var isInitiator = string.CompareOrdinal(_deviceCode, peerCode) < 0;
        Log?.Invoke($"正在与 {peerName} 建立{(isGuest ? "远控" : "被控")}通道…");
        _connector?.StartSession(sessionId, peerName, hint, isInitiator);
    }

    private void HandleRelayGrant(JsonElement root)
    {
        if (ReadString(root, "sessionId") is not { Length: > 0 } sessionId) return;
        var udpPort = root.TryGetProperty("udpPort", out var port) ? port.GetInt32() : _serverUdpPort;
        Log?.Invoke("直连未打通，已切换到服务端中继");
        _connector?.GrantRelay(sessionId, udpPort);
    }

    private void HandlePeerLeft(JsonElement root)
    {
        var sessionId = ReadString(root, "sessionId");
        if (sessionId is null) return;
        if (_guestSessions.Remove(sessionId))
        {
            var guest = _guestLink;
            _guestLink = null;
            guest?.Close();
            GuestLinkFailed?.Invoke("对方已结束远控");
            return;
        }
        _hostSessions.Remove(sessionId);
    }

    private void OnLinkEstablished(PeerLink link)
    {
        var id = link.SessionId;
        if (string.IsNullOrEmpty(id))
        {
            link.Close();
            return;
        }

        if (_guestSessions.Contains(id) && _guestLink is null)
        {
            _guestLink = link;
            link.Closed += () => OnGuestClosed(link);
            Log?.Invoke($"远控通道已建立（{(link.IsDirect ? "P2P 直连" : "服务端中继")}），端到端加密已启用");
            GuestLinkEstablished?.Invoke(link);
            return;
        }

        if (_hostSessions.Contains(id))
        {
            lock (_lock) _hostLinks.Add(link);
            link.Closed += () => OnHostClosed(link);
            Log?.Invoke($"{link.PeerLabel} 已接入（{(link.IsDirect ? "P2P 直连" : "服务端中继")}），端到端加密已启用");
            HostLinkEstablished?.Invoke(link);
            return;
        }

        link.Close();
    }

    private void OnGuestClosed(PeerLink link)
    {
        if (!ReferenceEquals(_guestLink, link)) return;
        _guestLink = null;
        if (link.SessionId is { } id) _guestSessions.Remove(id);
        GuestLinkFailed?.Invoke("远控通道已断开");
    }

    private void OnHostClosed(PeerLink link)
    {
        lock (_lock) _hostLinks.Remove(link);
        HostLinkClosed?.Invoke(link);
    }

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBool(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.True;

    private static IPEndPoint? ParseEndpoint(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var endpoint)
            || endpoint.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var ip = ReadString(endpoint, "ip");
        if (ip is null || !endpoint.TryGetProperty("port", out var port)) return null;
        return IPAddress.TryParse(ip, out var address) ? new IPEndPoint(address, port.GetInt32()) : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = StopAsync();
        _api.Dispose();
        _signalTransport.Dispose();
        _peerTransport.Dispose();
    }
}
