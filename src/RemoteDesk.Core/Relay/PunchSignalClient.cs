using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using RemoteDesk.Core.Api;

namespace RemoteDesk.Core.Relay;

/// <summary>
/// UDP 打洞信令客户端（对接 udp-hole-punch-server 的 WSS JSON 协议）。
///
/// 服务端只负责三件事：建房/加房、透明转发 signal（offer/answer/candidate）、
/// 下发 STUN 地址。它不碰业务数据，也不做鉴权之外的判断。
/// 真正的身份与授权早已在「中继层握手」完成，这里只是为画面开一条更快的直连通道。
///
/// 因此本客户端的设计原则是：**任何失败都不影响主链路**。
/// 连不上信令、建房失败、超时——上层一律静默回落到中继，用户无感知。
/// </summary>
public sealed class PunchSignalClient : IAsyncDisposable
{
    private readonly CertificateTrust _trust;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    /// <summary>
    /// 加房结果：null = 成功；否则是服务器回的错误码（room_not_found / room_full …）。
    /// 由收包循环 Dispatch 置位，JoinRoomWithRetryAsync 等它。
    /// </summary>
    private TaskCompletionSource<string?>? _roomResult;

    /// <summary>加房重试参数：对端可能还没建房，期间每秒重试一次。</summary>
    public static readonly TimeSpan JoinRetryDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(45);

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    /// <summary>收到对端透传的 signal 数据（kind + data 原文）。</summary>
    public event Action<string, JsonElement>? SignalReceived;

    /// <summary>收到 room.closed / peer.left / 连接断开。</summary>
    public event Action<string>? Closed;

    /// <summary>建房成功，房间号。</summary>
    public string? RoomId { get; private set; }
    public string? Role { get; private set; }

    public PunchSignalClient(CertificateTrust trust) => _trust = trust;

    public async Task ConnectAsync(
        string signalingUrl, string token, string room, string role,
        string deviceId, string deviceName, CancellationToken ct = default)
    {
        Room = room;
        Role = role;

        var builder = new UriBuilder(signalingUrl);
        var existing = builder.Query.TrimStart('?');
        var append = "token=" + Uri.EscapeDataString(token);
        builder.Query = string.IsNullOrEmpty(existing) ? append : existing + "&" + append;

        var ws = new ClientWebSocket();
        if (builder.Uri.Scheme == "wss")
            ws.Options.RemoteCertificateValidationCallback = _trust.CreateCallback();

        await ws.ConnectAsync(builder.Uri, ct).ConfigureAwait(false);
        _ws = ws;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(ws, _cts.Token));

        // welcome 是连接后服务器第一帧，HTTP 101 返回时通常已经可收。
        // 这里不显式等 welcome：register 即使早于 welcome 到达，服务器也会处理
        // （welcome 只是通知，不是握手门槛），减少一次往返。
        await SendAsync(new
        {
            type = "register",
            payload = new { deviceId, deviceName, platform = "windows" },
        }, ct).ConfigureAwait(false);

        if (role == "host")
        {
            await SendAsync(new { type = "room.create", payload = new { roomId = room, ttlSec = 900 } }, ct)
                .ConfigureAwait(false);
        }
        else
        {
            await JoinRoomWithRetryAsync(room, ct).ConfigureAwait(false);
        }

        RoomId = room;
    }

    /// <summary>
    /// 控制端加房，带重试。
    ///
    /// 历史 bug：被控端要先做局域网发现（14 秒）才来建房，控制端 10 秒就来加房，
    /// 服务器回 room_not_found，控制端就此放弃、干等一个永远不会来的 offer；
    /// 被控端随后建好房开始发 offer，每条都得到 peer_offline。两端各自都是「正常超时」，
    /// 合起来却是必败——同局域网下打洞 100% 失败的根因之一。
    ///
    /// 加房是幂等语义上安全的最小操作：room_not_found 就等对端建好再试，其它错误码才放弃。
    /// </summary>
    private async Task JoinRoomWithRetryAsync(string room, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + JoinTimeout;
        var attempt = 0;
        while (true)
        {
            attempt++;
            _roomResult = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await SendAsync(new { type = "room.join", payload = new { roomId = room } }, ct).ConfigureAwait(false);

            string? code;
            try
            {
                // 单次等 2 秒：服务器不回（网络抖动/消息丢了）就重发，不干等
                code = await _roomResult.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                code = "timeout";
            }

            if (code is null)
            {
                if (attempt > 1)
                    CoreLog.Info($"[punch] 控制端第 {attempt} 次尝试后加入信令房间（等对端建房）");
                return;
            }

            var transient = code is "room_not_found" or "timeout";
            if (!transient || DateTime.UtcNow >= deadline || ct.IsCancellationRequested)
                throw new InvalidOperationException("信令加房失败：" + code);

            if (attempt == 1 || attempt % 10 == 0)
                CoreLog.Debug($"[punch] 信令房间尚未建好（{code}），{JoinRetryDelay.TotalSeconds:0}s 后重试（第 {attempt} 次）");
            await Task.Delay(JoinRetryDelay, ct).ConfigureAwait(false);
        }
    }

    public string? Room { get; private set; }

    /// <summary>发自定义 signal（候选交换）。data 会被服务端原样透传。</summary>
    public Task SendSignalAsync(string kind, object data, string? to = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object> { ["kind"] = kind, ["data"] = data };
        if (to is not null) payload["to"] = to;
        return SendAsync(new { type = "signal", payload }, ct);
    }

    private async Task SendAsync(object message, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
            throw new InvalidOperationException("打洞信令未连接");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;
                Dispatch(ms.ToArray());
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            Closed?.Invoke("信令连接已断开");
        }
    }

    private void Dispatch(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var t)) return;
            var type = t.GetString();
            if (type == "signal" && root.TryGetProperty("payload", out var p))
            {
                var kind = p.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
                JsonElement data = p.TryGetProperty("data", out var d) ? d.Clone() : default;
                SignalReceived?.Invoke(kind, data);
            }
            else if (type is "room.joined" or "room.created")
            {
                _roomResult?.TrySetResult(null);
            }
            else if (type is "room.closed" or "peer.left" or "error")
            {
                // 错误码与原因必须带上。以前只报一个「error」，线上排查时看不出是
                // peer_offline（对端不在房间）还是 room_not_found（房间没建）——两者的修法完全不同。
                if (type == "error")
                {
                    string? code = null, message = null;
                    if (root.TryGetProperty("payload", out var ep))
                    {
                        code = ep.ValueKind == JsonValueKind.Object && ep.TryGetProperty("code", out var c) ? c.GetString() : null;
                        message = ep.ValueKind == JsonValueKind.Object && ep.TryGetProperty("message", out var m) ? m.GetString() : null;
                    }
                    _roomResult?.TrySetResult(code ?? "error");
                    Closed?.Invoke($"error:{code} {message}");
                }
                else
                {
                    Closed?.Invoke(type);
                }
            }
        }
        catch (JsonException) { /* 坏帧忽略 */ }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        var ws = _ws;
        _ws = null;
        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var c2 = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", c2.Token).ConfigureAwait(false);
                }
            }
            catch { /* ignore */ }
            ws.Dispose();
        }
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.ConfigureAwait(false); } catch { /* ignore */ }
        }
        _cts?.Dispose();
        _sendGate.Dispose();
    }
}
