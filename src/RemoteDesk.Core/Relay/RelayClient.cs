using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Protocol;

namespace RemoteDesk.Core.Relay;

/// <summary>
/// 中继通道（WebSocket）。
///
/// 服务端契约（见 docs/API与中继协议.md §13）：
///  - 建连只认 query 参数 <c>?ticket=</c>，不支持 Authorization 头
///  - host 必须先到才建房，guest 先到会被 401 拒掉
///  - guest→host 定向转发，host→全部 guest 广播，guest→guest 不转发
///  - 120 秒无消息会被 close(4408)，所以必须自己发保活
///  - 单连接 8 MiB/s 令牌桶，超了直接 close(4429) 而不是降速
///
/// 两个坑：
///  1. 握手失败时服务端返回 HTTP 401 + JSON body，但 <see cref="ClientWebSocket"/>
///     读不到 body，只能拿到 WebSocketException —— 「票据过期」和「房间不存在」
///     在这里无法区分，只能靠上层「设备显示在线才允许点连接」这道业务闸门。
///  2. 服务端只在收到 message 时刷新 lastActive，WS 层 Ping 不算，所以保活
///     必须发真正的数据帧。
/// </summary>
public sealed class RelayClient : IAsyncDisposable
{
    private const int KeepAliveSeconds = 25;

    private readonly CertificateTrust _trust;
    private readonly Func<CancellationToken, Task<RelayTicketResponse>> _ticketProvider;

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _loopCts;
    private Task? _receiveLoop;
    private Task? _keepAliveLoop;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private volatile bool _ready;

    public string? ConnId { get; private set; }
    public string? Room { get; private set; }
    public string? Role { get; private set; }
    public bool IsReady => _ready;

    /// <summary>已就绪（收到 ready）。</summary>
    public event Action? Ready;

    /// <summary>有 peer 加入（参数为对端 connId）。</summary>
    public event Action<string>? PeerJoined;

    /// <summary>
    /// 房间里已经有 host / guest（进房时立即推送一次）。
    /// guest 必须等这个事件再发 hello：host 的 hello 早就在 guest 进房前发完了，
    /// 服务端不会为迟到的 guest 重放。
    /// </summary>
    public event Action<string>? PeerPresent;

    /// <summary>房间对端已就位（收到过 peer.present / peer.joined）。</summary>
    public bool PeerIsPresent { get; private set; }

    public event Action<string>? PeerLeft;

    /// <summary>连接关闭。参数是原因，用于 UI 提示与决定是否重连。</summary>
    public event Action<string>? Closed;

    /// <summary>收到二进制帧（业务数据，未解析）。</summary>
    public event Action<byte[]>? BinaryReceived;

    /// <summary>
    /// 没有订阅者时暂存最近收到的帧。
    /// 中继的第一个二进制帧可能在 <see cref="ConnectAsync"/> 返回的同一瞬间到达，
    /// 调用方还来不及订阅事件；丢掉它就意味着握手卡死 20 秒后超时，
    /// 而这在联调时极难定位。所以宁可先缓存，等第一个订阅者出现时补发。
    /// </summary>
    private readonly List<byte[]> _pendingBinary = new();
    private const int MaxPendingBinary = 8;

    public RelayClient(CertificateTrust trust, Func<CancellationToken, Task<RelayTicketResponse>> ticketProvider)
    {
        _trust = trust;
        _ticketProvider = ticketProvider;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await DisposeSocketAsync().ConfigureAwait(false);

        var ticket = await _ticketProvider(ct).ConfigureAwait(false);
        Room = ticket.Room;
        Role = ticket.Role;

        var uri = BuildUri(ticket.RelayUrl, ticket.Ticket);
        var ws = new ClientWebSocket();
        ConfigureLiveness(ws.Options);
        ws.Options.CollectHttpResponseDetails = true;
        if (uri.Scheme == "wss")
        {
            ws.Options.RemoteCertificateValidationCallback = _trust.CreateCallback();
        }

        try
        {
            await ws.ConnectAsync(uri, ct).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            ws.Dispose();
            // 401 的具体原因读不到，只能给一个可操作的说法
            throw new ApiException(401, "relay_rejected",
                "中继拒绝建连：票据可能已过期，或对方房间尚未就绪。请确认对方设备在线后重试", null, ex);
        }

        _ws = ws;
        _loopCts = new CancellationTokenSource();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(ws, _loopCts.Token));
        _keepAliveLoop = Task.Run(() => KeepAliveLoopAsync(_loopCts.Token));
    }

    /// <summary>
    /// WS 协议层存活探测（v1.2.51）。默认 2 分钟的保活间隔对 frp 内网穿透隧道太慢：
    /// 隧道闪断后空闲连接可能被中间设备悄悄回收。15 秒一次协议 Ping 让链路保持活跃，
    /// 配合会话层的 LinkWatchdog 双保险。
    /// </summary>
    internal static void ConfigureLiveness(ClientWebSocketOptions options)
        => options.KeepAliveInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// relayUrl 可能已经带 query（未来若加参数），这里统一用 UriBuilder 拼，
    /// 不手工拼字符串 —— 手拼容易在 "?a=1" vs "&b=2" 上出错。
    /// </summary>
    private static Uri BuildUri(string relayUrl, string ticket)
    {
        var builder = new UriBuilder(relayUrl);
        var existing = builder.Query.TrimStart('?');
        var append = "ticket=" + Uri.EscapeDataString(ticket);
        builder.Query = string.IsNullOrEmpty(existing) ? append : existing + "&" + append;
        return builder.Uri;
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
            throw new InvalidOperationException("中继连接未建立");

        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(data, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        var reason = "连接已关闭";

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > 4 * 1024 * 1024)
                        throw new InvalidOperationException("单条中继消息超过 4 MiB");
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    reason = DescribeClose(ws.CloseStatus, ws.CloseStatusDescription);
                    break;
                }

                var payload = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Text)
                    HandleControl(Encoding.UTF8.GetString(payload));
                else
                    PublishBinary(payload);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "已断开";
        }
        catch (WebSocketException ex)
        {
            reason = "连接异常中断：" + ex.Message;
        }
        finally
        {
            _ready = false;
            Closed?.Invoke(reason);
        }
    }

    /// <summary>分发二进制帧；无订阅者时先囤着，等订阅者出现后按序补发。</summary>
    private void PublishBinary(byte[] payload)
    {
        Action<byte[]>? handler;
        lock (_pendingBinary)
        {
            handler = BinaryReceived;
            if (handler is null)
            {
                // 只有一个订阅者（RemoteSession），所以「订阅瞬间之前到达的帧」先入队，
                // 由 FlushPendingBinary 按序补发；不然会丢 host 的 hello / 首帧画面。
                if (_pendingBinary.Count >= MaxPendingBinary) _pendingBinary.RemoveAt(0);
                _pendingBinary.Add(payload);
                return;
            }
        }
        handler(payload);
    }

    /// <summary>补发订阅前积压的帧。订阅方在调用此方法前先挂好事件。</summary>
    public void FlushPendingBinary()
    {
        byte[][] backlog;
        lock (_pendingBinary)
        {
            if (_pendingBinary.Count == 0) return;
            backlog = _pendingBinary.ToArray();
            _pendingBinary.Clear();
        }
        var handler = BinaryReceived;
        if (handler is null) return;
        foreach (var item in backlog) handler(item);
    }

    private void HandleControl(string json)
    {
        RelayControlMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<RelayControlMessage>(json);
        }
        catch (JsonException)
        {
            return;
        }
        if (msg is null) return;

        switch (msg.Type)
        {
            case "ready":
                ConnId = ReadString(msg.Payload, "connId");
                _ready = true;
                Ready?.Invoke();
                break;
            case "peer.joined":
            {
                var peerId = ReadString(msg.Payload, "connId") ?? ReadString(msg.Payload, "peerId") ?? "";
                PeerIsPresent = true;
                PeerJoined?.Invoke(peerId);
                break;
            }
            case "peer.present":
            {
                var peerId = ReadString(msg.Payload, "connId") ?? "";
                PeerIsPresent = true;
                PeerPresent?.Invoke(peerId);
                break;
            }
            case "peer.left":
            {
                var peerId = ReadString(msg.Payload, "connId") ?? ReadString(msg.Payload, "peerId") ?? "";
                PeerLeft?.Invoke(peerId);
                break;
            }
            case "error":
            {
                var code = ReadString(msg.Payload, "code") ?? "";
                var message = ReadString(msg.Payload, "message") ?? "中继返回错误";
                Closed?.Invoke($"{message}{(code.Length > 0 ? $"（{code}）" : "")}");
                break;
            }
        }
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        // 16 字节的合法 KeepAlive 帧：既能续 lastActive，又不会让对端解析失败。
        // 服务端的 Ping 不刷新 lastActive，只有 message 才算数。
        var frame = FrameCodec.BuildKeepAlive(0, null);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(KeepAliveSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!_ready) continue;
                try
                {
                    await SendAsync(frame, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or WebSocketException or OperationCanceledException)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
    }

    private static string DescribeClose(WebSocketCloseStatus? status, string? description)
    {
        var code = status is null ? 0 : (int)status.Value;
        return code switch
        {
            4401 => "中继鉴权失败（票据无效或已过期）",
            4408 => "中继空闲超时断开",
            4429 => "超过中继带宽上限，连接被断开",
            1001 => "对方已离开",
            1000 => "连接已正常关闭",
            _ => string.IsNullOrWhiteSpace(description) ? $"连接已关闭（{code}）" : description!,
        };
    }

    public async Task DisconnectAsync()
    {
        _ready = false;
        try { _loopCts?.Cancel(); } catch { /* ignore */ }

        var ws = _ws;
        if (ws is not null && ws.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // 关不掉就直接弃，反正要 Dispose
            }
        }
        await DisposeSocketAsync().ConfigureAwait(false);
    }

    private async Task DisposeSocketAsync()
    {
        var ws = _ws;
        _ws = null;
        if (ws is not null)
        {
            try { ws.Dispose(); } catch { /* ignore */ }
        }
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.ConfigureAwait(false); } catch { /* ignore */ }
            _receiveLoop = null;
        }
        if (_keepAliveLoop is not null)
        {
            try { await _keepAliveLoop.ConfigureAwait(false); } catch { /* ignore */ }
            _keepAliveLoop = null;
        }
        _loopCts?.Dispose();
        _loopCts = null;
        _ready = false;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sendGate.Dispose();
    }
}
