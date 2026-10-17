using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using PaperAxe.Server.Data;
using PaperAxe.Server.Models;
using PaperAxe.Server.Security;

namespace PaperAxe.Server.Signaling;

/// <summary>
/// 信令业务核心：负责设备注册、同账号设备发现、连接协商、密码校验、
/// 打洞端点交换、ECDH 公钥透传与中继授权。服务端始终看不到会话明文。
/// </summary>
public sealed class SignalingHub
{
    private readonly AccountStore _store;
    private readonly PeerRegistry _registry;
    private readonly TokenService _tokenService;
    private readonly int _udpPort;
    private readonly string _udpHost;

    private readonly ConcurrentDictionary<SignalSession, OnlinePeer> _peerBySession = new();
    private readonly ConcurrentDictionary<string, NegotiationSession> _sessions = new();

    public SignalingHub(AccountStore store, PeerRegistry registry, TokenService tokenService, PaperAxeOptions options)
    {
        _store = store;
        _registry = registry;
        _tokenService = tokenService;
        _udpPort = options.PublicUdpPort > 0 ? options.PublicUdpPort : options.UdpPort;
        _udpHost = options.PublicUdpHost.Trim();
    }

    public void OnSessionClosed(SignalSession session)
    {
        if (!_peerBySession.TryRemove(session, out var peer)) return;
        _registry.Unregister(peer.DeviceCode, session);
        foreach (var pair in _sessions)
        {
            if (ReferenceEquals(pair.Value.Caller, peer) || ReferenceEquals(pair.Value.Target, peer))
            {
                _sessions.TryRemove(pair.Key, out _);
                var other = ReferenceEquals(pair.Value.Caller, peer) ? pair.Value.Target : pair.Value.Caller;
                _ = other.Session?.SendAsync(new { type = "peer.left", sessionId = pair.Key });
            }
        }
    }

    public async Task HandleAsync(SignalSession session, JsonElement root)
    {
        var type = ReadString(root, "type");
        switch (type)
        {
            case "auth":
                await HandleAuthAsync(session, root);
                break;
            case "list":
                await HandleListAsync(session);
                break;
            case "link-password":
                await HandleSetLinkPasswordAsync(session, root);
                break;
            case "connect":
                await HandleConnectAsync(session, root);
                break;
            case "accept":
                await HandleAcceptAsync(session, root);
                break;
            case "reject":
                await ForwardToCounterpartAsync(session, root, "rejected");
                break;
            case "ice":
                await ForwardToCounterpartAsync(session, root, "ice");
                break;
            case "relay":
                await HandleRelayAsync(session, root);
                break;
            case "bye":
                await ForwardToCounterpartAsync(session, root, "peer.left");
                break;
        }
    }

    private async Task HandleAuthAsync(SignalSession session, JsonElement root)
    {
        var token = ReadString(root, "token");
        var deviceCode = ReadString(root, "deviceCode");
        var deviceName = ReadString(root, "deviceName");

        if (!TryAuthorize(token, out var userId, out var username))
        {
            await session.SendAsync(new { type = "auth.error", message = "登录状态已失效，请重新登录" });
            return;
        }

        var device = await _store.EnsureDeviceAsync(userId, string.IsNullOrWhiteSpace(deviceName) ? "未命名设备" : deviceName);
        if (!string.Equals(device.DeviceCode, deviceCode, StringComparison.Ordinal))
        {
            deviceCode = device.DeviceCode;
        }

        session.UserId = userId;
        session.Username = username;

        var peer = _registry.Register(new OnlinePeer
        {
            DeviceCode = device.DeviceCode,
            UserId = userId,
            Name = device.Name,
            HasLinkPassword = device.LinkPasswordHash is not null,
            Session = session
        });
        _peerBySession[session] = peer;

        await session.SendAsync(new
        {
            type = "auth.ok",
            userId,
            username,
            deviceCode = device.DeviceCode,
            deviceName = device.Name,
            udpPort = _udpPort,
            udpHost = _udpHost,
            canRelay = true
        });
    }

    private async Task HandleListAsync(SignalSession session)
    {
        if (!_peerBySession.TryGetValue(session, out var self)) return;
        var devices = await _store.ListDevicesAsync(self.UserId);
        var items = devices
            .Select(d =>
            {
                var online = _registry.Find(d.DeviceCode);
                return new
                {
                    deviceCode = d.DeviceCode,
                    name = d.Name,
                    online = online is not null,
                    hasLinkPassword = d.LinkPasswordHash is not null,
                    self = d.DeviceCode == self.DeviceCode
                };
            })
            .ToArray();
        await session.SendAsync(new { type = "devices", items });
    }

    private async Task HandleSetLinkPasswordAsync(SignalSession session, JsonElement root)
    {
        if (!_peerBySession.TryGetValue(session, out var self)) return;
        var device = await _store.FindDeviceByCodeAsync(self.DeviceCode);
        if (device is null) return;
        var password = ReadString(root, "linkPassword");
        await _store.SetLinkPasswordAsync(device.Id,
            string.IsNullOrWhiteSpace(password) ? null : PasswordHasher.Hash(password));
        self.HasLinkPassword = !string.IsNullOrWhiteSpace(password);
        await session.SendAsync(new { type = "link-password.ok", hasLinkPassword = self.HasLinkPassword });
    }

    private async Task HandleConnectAsync(SignalSession session, JsonElement root)
    {
        if (!_peerBySession.TryGetValue(session, out var caller)) return;
        var targetCode = ReadString(root, "target");
        if (string.IsNullOrEmpty(targetCode))
        {
            await session.SendAsync(new { type = "connect.error", message = "缺少目标设备码" });
            return;
        }
        var target = _registry.Find(targetCode);
        if (target is null)
        {
            await session.SendAsync(new { type = "connect.error", message = "对方设备当前不在线" });
            return;
        }
        if (target.DeviceCode == caller.DeviceCode)
        {
            await session.SendAsync(new { type = "connect.error", message = "不能连接本机设备" });
            return;
        }

        var sameAccount = target.UserId == caller.UserId;
        if (!sameAccount)
        {
            var targetDevice = await _store.FindDeviceByCodeAsync(target.DeviceCode);
            if (targetDevice?.LinkPasswordHash is not null)
            {
                var provided = ReadString(root, "linkPassword") ?? "";
                if (!PasswordHasher.Verify(provided, targetDevice.LinkPasswordHash))
                {
                    await session.SendAsync(new { type = "connect.error", message = "链接密码错误" });
                    return;
                }
            }
        }

        var sessionId = Guid.NewGuid().ToString("N");
        _sessions[sessionId] = new NegotiationSession { Id = sessionId, Caller = caller, Target = target };

        await session.SendAsync(new
        {
            type = "connect.pending",
            sessionId,
            peer = new { deviceCode = target.DeviceCode, name = target.Name },
            peerEndpoint = Describe(target.PublicEndpoint)
        });

        await (target.Session?.SendAsync(new
        {
            type = "incoming",
            sessionId,
            from = new { deviceCode = caller.DeviceCode, name = caller.Name },
            sameAccount,
            peerEndpoint = Describe(caller.PublicEndpoint)
        }) ?? Task.CompletedTask);
    }

    private async Task HandleAcceptAsync(SignalSession session, JsonElement root)
    {
        if (!_peerBySession.TryGetValue(session, out var target)) return;
        var sessionId = ReadString(root, "sessionId");
        if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out var negotiation)) return;
        if (!ReferenceEquals(negotiation.Target, target)) return;

        negotiation.Accepted = true;
        await negotiation.Caller.Session!.SendAsync(new
        {
            type = "accepted",
            sessionId,
            peer = new { deviceCode = target.DeviceCode, name = target.Name },
            peerEndpoint = Describe(target.PublicEndpoint)
        });
        await target.Session!.SendAsync(new
        {
            type = "accepted",
            sessionId,
            peer = new { deviceCode = negotiation.Caller.DeviceCode, name = negotiation.Caller.Name },
            peerEndpoint = Describe(negotiation.Caller.PublicEndpoint)
        });
    }

    private async Task HandleRelayAsync(SignalSession session, JsonElement root)
    {
        var sessionId = ReadString(root, "sessionId");
        if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out var negotiation)) return;
        negotiation.Relay = true;
        await session.SendAsync(new { type = "relay.grant", sessionId, udpPort = _udpPort });
    }

    private async Task ForwardToCounterpartAsync(SignalSession session, JsonElement root, string outType)
    {
        var sessionId = ReadString(root, "sessionId");
        if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out var negotiation)) return;
        if (!_peerBySession.TryGetValue(session, out var self)) return;
        var other = ReferenceEquals(negotiation.Caller, self) ? negotiation.Target : negotiation.Caller;
        if (other is null) return;

        var forwarded = new Dictionary<string, object?> { ["type"] = outType, ["sessionId"] = sessionId };
        if (root.TryGetProperty("payload", out var payload))
        {
            forwarded["payload"] = payload.Clone();
        }
        await (other.Session?.SendAsync(forwarded) ?? Task.CompletedTask);
    }

    private bool TryAuthorize(string? token, out long userId, out string username)
    {
        userId = 0;
        username = "";
        return _tokenService.TryValidate(token, out userId, out username);
    }

    private static object? Describe(IPEndPoint? endpoint)
        => endpoint is not null && UdpHub.IsPubliclyRoutable(endpoint.Address)
            ? new { ip = endpoint.Address.ToString(), port = endpoint.Port }
            : null;

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed class NegotiationSession
    {
        public string Id { get; init; } = "";
        public required OnlinePeer Caller { get; init; }
        public required OnlinePeer Target { get; init; }
        public bool Accepted { get; set; }
        public bool Relay { get; set; }
    }
}
