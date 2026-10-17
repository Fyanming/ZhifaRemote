using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ZhifaRemote.Services.Cloud;

/// <summary>
/// 与协调服务端的长连接信令客户端（WebSocket）。
/// 负责认证、设备发现、连接协商、打洞端点交换与 ECDH 公钥透传。
/// </summary>
public sealed class SignalingClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource? _cts;

    public event Action<JsonElement>? MessageReceived;
    public event Action? Closed;

    public bool IsOpen => _socket.State == WebSocketState.Open;

    public async Task<bool> ConnectAsync(
        string url, string token, string deviceCode, string deviceName, CancellationToken ct)
    {
        try
        {
            await _socket.ConnectAsync(new Uri(url), ct);
        }
        catch (Exception ex)
        {
            _lastError = $"无法连接协调服务端：{ex.Message}";
            return false;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = ReceiveLoopAsync(_cts.Token);
        await SendAsync(new { type = "auth", token, deviceCode, deviceName });
        return true;
    }

    private string? _lastError;
    public string? LastError => _lastError;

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
            // 连接已断开，由接收循环统一收尾
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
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
                        return;
                    }
                    accumulated.Write(buffer, 0, result.Count);
                    if (accumulated.Length > 512 * 1024) break;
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

                MessageReceived?.Invoke(root);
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
            Closed?.Invoke();
        }
    }

    public void Disconnect()
    {
        _cts?.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                _ = _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        Disconnect();
        _socket.Dispose();
        _cts?.Dispose();
    }
}
