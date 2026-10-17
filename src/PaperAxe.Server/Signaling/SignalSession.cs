using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace PaperAxe.Server.Signaling;

/// <summary>
/// 一条 WebSocket 信令会话：负责 JSON 消息收发与身份绑定。
/// 所有写操作串行化，避免并发发送导致帧交错。
/// </summary>
public sealed class SignalSession
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public long UserId { get; set; }
    public string Username { get; set; } = "";

    /// <summary>收到客户端文本消息时触发，参数为已解析的 JSON 根节点。</summary>
    public event Func<JsonElement, Task>? MessageReceived;
    public event Func<Task>? Closed;

    public SignalSession(WebSocket socket) => _socket = socket;

    public async Task RunAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        var accumulated = new MemoryStream();
        try
        {
            while (_socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                accumulated.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await CloseAsync();
                        return;
                    }
                    accumulated.Write(buffer, 0, result.Count);
                    if (accumulated.Length > 256 * 1024) break;
                } while (!result.EndOfMessage);

                if (accumulated.Length == 0) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(accumulated.ToArray());
                    root = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                if (MessageReceived is not null)
                {
                    await MessageReceived.Invoke(root);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            if (Closed is not null) await Closed.Invoke();
        }
    }

    public async Task SendAsync(object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await _sendLock.WaitAsync();
        try
        {
            if (_socket.State != WebSocketState.Open) return;
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (WebSocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }
        }
        catch
        {
            // 连接已断裂，无需处理
        }
        _socket.Dispose();
        _sendLock.Dispose();
    }
}
