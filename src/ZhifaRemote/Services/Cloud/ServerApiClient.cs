using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace ZhifaRemote.Services.Cloud;

/// <summary>服务端认证成功后返回的会话信息。</summary>
public sealed record CloudAuth(string Token, long UserId, string Username, string DeviceCode, string DeviceName);

/// <summary>服务端交互异常，消息可直接展示给用户。</summary>
public sealed class CloudException : Exception
{
    public CloudException(string message) : base(message) { }
}

/// <summary>账号 HTTP 接口客户端（注册 / 登录）。</summary>
public sealed class ServerApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public ServerApiClient(string baseUrl)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public Task<CloudAuth> RegisterAsync(string username, string password, string deviceName, CancellationToken ct)
        => PostAuthAsync("api/auth/register", new { username, password, deviceName }, ct);

    public Task<CloudAuth> LoginAsync(string username, string password, string deviceName, CancellationToken ct)
        => PostAuthAsync("api/auth/login", new { username, password, deviceName }, ct);

    private async Task<CloudAuth> PostAuthAsync(string path, object body, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsJsonAsync(path, body, JsonOptions, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new CloudException($"无法连接服务端：{ex.Message}");
        }
        catch (TaskCanceledException)
        {
            throw new CloudException("连接服务端超时，请检查网络或服务端地址");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new CloudException(await ReadErrorAsync(response, ct));
        }

        var auth = await response.Content.ReadFromJsonAsync<CloudAuth>(JsonOptions, ct);
        return auth ?? throw new CloudException("服务端返回数据异常");
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
            if (body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return message.GetString() ?? "请求失败";
            }
        }
        catch
        {
            // 返回体不可解析时退回状态码描述
        }
        return $"请求失败（HTTP {(int)response.StatusCode}）";
    }

    public void Dispose() => _http.Dispose();
}
