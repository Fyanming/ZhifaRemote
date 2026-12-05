using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RemoteDesk.Core.Api;

/// <summary>
/// HTTP 客户端：统一错误映射 + **单飞刷新**。
///
/// 单飞刷新不是优化，是正确性要求：
/// 服务端每次刷新都会吊销旧 refresh token，旧 token 被重放会触发
/// <c>revokeAll</c>，把该账号下所有设备踢下线。若两个请求同时 401 各自去刷新，
/// 第二个请求用的就是已吊销的 token —— 用户会莫名其妙被登出且看到「凭据泄露」。
/// </summary>
public sealed class ApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private long _refreshAttemptVersion;

    /// <summary>
    /// 每次实际尝试刷新都会 +1。调用方可据此判断：一次网络失败是否发生在 refresh 之后。
    /// 若已经尝试过 refresh，即使响应丢失也不能安全地重放旧 refresh token。
    /// </summary>
    public long RefreshAttemptVersion => Interlocked.Read(ref _refreshAttemptVersion);

    public string BaseUrl { get; private set; }
    public TokenStore Tokens { get; }

    /// <summary>刷新成功时触发，供上层更新 UI 或重连中继。</summary>
    public event Action<TokenPairResponse>? Refreshed;

    public ApiClient(string baseUrl, TokenStore tokens, HttpMessageHandler? handler = null)
    {
        BaseUrl = NormalizeBaseUrl(baseUrl);
        Tokens = tokens;
        // handler 由本实例接管（disposeHandler 默认 true）：换服务器会新建一个
        // ApiClient，旧的不释放 handler 就等于每切换一次泄漏一条连接池
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    /// <summary>
    /// 归一化服务器地址：用户很可能只填 <c>1.2.3.4:9000</c>，缺协议会直接抛
    /// <c>InvalidOperationException: 请求 URI 无效</c>，文案对用户毫无意义。
    /// </summary>
    public static string NormalizeBaseUrl(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) s = "http://127.0.0.1:9000";
        if (!s.Contains("://", StringComparison.Ordinal)) s = "http://" + s;
        s = s.TrimEnd('/');
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            var builder = new UriBuilder(uri) { Path = "", Query = "", Fragment = "" };
            return builder.Uri.GetLeftPart(UriPartial.Authority);
        }
        throw new ArgumentException("服务器地址格式不正确：" + raw);
    }

    public void UpdateBaseUrl(string baseUrl)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        if (normalized == BaseUrl) return;
        BaseUrl = normalized;
        // 换服务器必须清登录态，否则会拿旧服务器的 token 请求新服务器
        Tokens.Clear();
        Tokens.BaseUrl = normalized;
        Tokens.Save();
    }

    public async Task<T> PostAsync<T>(string path, object? body, bool auth = true, CancellationToken ct = default)
    {
        var json = await SendRawAsync(HttpMethod.Post, path, body, auth, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
               ?? throw new ApiException(500, "bad_response", "服务端返回了空响应");
    }

    public async Task<T> GetAsync<T>(string path, bool auth = true, IDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        var json = await SendRawAsync(HttpMethod.Get, path, null, auth, ct, headers).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
               ?? throw new ApiException(500, "bad_response", "服务端返回了空响应");
    }

    public async Task PostVoidAsync(string path, object? body, bool auth = true, CancellationToken ct = default)
        => await SendRawAsync(HttpMethod.Post, path, body, auth, ct).ConfigureAwait(false);

    private async Task<string> SendRawAsync(
        HttpMethod method,
        string path,
        object? body,
        bool auth,
        CancellationToken ct,
        IDictionary<string, string>? extraHeaders = null)
    {
        var tokenUsed = Tokens.AccessToken;

        var first = await ExecuteAsync(method, path, body, auth, tokenUsed, extraHeaders, ct).ConfigureAwait(false);
        if (first.Status != HttpStatusCode.Unauthorized || !auth) return Handle(first);

        // 401：可能是 access 过期（正常），也可能是 refresh 已被吊销（必须重新登录）
        var refreshed = await TryRefreshAsync(tokenUsed, ct).ConfigureAwait(false);
        if (!refreshed)
        {
            // 网络失败时不能武断地提示“登录失效”，更不能清除令牌；
            // 否则用户会以为账号掉了，而实际只是重连瞬间网络不可用。
            if (Tokens.RefreshExpired || string.IsNullOrEmpty(Tokens.RefreshToken))
                throw new ApiException(401, "unauthorized", "登录状态已失效，请重新登录");
            throw ApiException.Network("登录状态续期失败：网络连接中断，请稍后重试");
        }

        var second = await ExecuteAsync(method, path, body, auth, Tokens.AccessToken, extraHeaders, ct).ConfigureAwait(false);
        return Handle(second);
    }

    private sealed record RawResponse(HttpStatusCode Status, string Body);

    private async Task<RawResponse> ExecuteAsync(
        HttpMethod method,
        string path,
        object? body,
        bool auth,
        string token,
        IDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        if (body is not null)
        {
            var payload = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        }
        if (auth && !string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders) request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new RawResponse(response.StatusCode, text);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw ApiException.Network("连接服务器超时", ex);
        }
        catch (HttpRequestException ex)
        {
            throw ApiException.Network("无法连接服务器：" + ex.Message, ex);
        }
    }

    private static string Handle(RawResponse response)
    {
        if ((int)response.Status is >= 200 and < 300) return response.Body;

        ApiErrorBody? err = null;
        try { err = JsonSerializer.Deserialize<ApiErrorBody>(response.Body, JsonOptions); } catch (JsonException) { }
        var code = err?.Error ?? $"http_{(int)response.Status}";
        var message = err?.Message ?? $"请求失败（HTTP {(int)response.Status}）";
        throw new ApiException((int)response.Status, code, message, err?.RetryAfterSec);
    }

    /// <summary>
    /// 单飞刷新：并发调用时只有一个真正发请求，其余等它完成。
    /// 用「发起请求时用的 token」判断是否已被别人刷新过，避免重复刷新。
    /// </summary>
    private async Task<bool> TryRefreshAsync(string tokenUsed, CancellationToken ct)
    {
        if (Tokens.RefreshExpired || string.IsNullOrEmpty(Tokens.RefreshToken)) return false;

        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 双重检查：等锁期间别人可能已经刷新成功
            if (Tokens.AccessToken != tokenUsed && !Tokens.AccessExpiring) return true;

            var body = new { refreshToken = Tokens.RefreshToken };
            Interlocked.Increment(ref _refreshAttemptVersion);
            var response = await ExecuteAsync(HttpMethod.Post, "/api/v1/auth/refresh", body, false, "",
                null, ct).ConfigureAwait(false);

            if (response.Status != HttpStatusCode.OK)
            {
                // refresh 被吊销/过期：本地状态已无意义，清掉让 UI 引导重新登录
                Tokens.Clear();
                return false;
            }

            var pair = JsonSerializer.Deserialize<TokenPairResponse>(response.Body, JsonOptions);
            if (pair is null || string.IsNullOrEmpty(pair.AccessToken))
            {
                Tokens.Clear();
                return false;
            }
            Tokens.Apply(pair, BaseUrl);
            Refreshed?.Invoke(pair);
            return true;
        }
        catch (ApiException)
        {
            // 网络问题不清理登录态：下次有网还能继续用。
            // 这里也不能自动重试 refresh：服务端轮换令牌后，旧 refresh 重放会触发全设备登出。
            return false;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void Dispose()
    {
        _refreshGate.Dispose();
        _http.Dispose();
    }
}
