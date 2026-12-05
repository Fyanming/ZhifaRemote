namespace RemoteDesk.Core.Api;

/// <summary>账号：注册 / 登录 / 登出 / 当前用户。</summary>
public sealed class AuthClient
{
    private readonly ApiClient _api;

    public AuthClient(ApiClient api) => _api = api;

    public ApiClient Api => _api;

    public async Task<TokenPairResponse> RegisterAsync(string username, string password, CancellationToken ct = default)
    {
        var pair = await _api.PostAsync<TokenPairResponse>("/api/v1/auth/register",
            new { username, password }, auth: false, ct).ConfigureAwait(false);
        _api.Tokens.Apply(pair, _api.BaseUrl);
        return pair;
    }

    public async Task<TokenPairResponse> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        var pair = await _api.PostAsync<TokenPairResponse>("/api/v1/auth/login",
            new { username, password }, auth: false, ct).ConfigureAwait(false);
        _api.Tokens.Apply(pair, _api.BaseUrl);
        return pair;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try
        {
            await _api.PostVoidAsync("/api/v1/auth/logout",
                new { refreshToken = _api.Tokens.RefreshToken }, ct: ct).ConfigureAwait(false);
        }
        catch (ApiException)
        {
            // 登出的网络失败不该阻塞本地清理：token 到期后自然失效
        }
        finally
        {
            _api.Tokens.Clear();
        }
    }

    public Task<UserDto> MeAsync(CancellationToken ct = default)
        => _api.GetAsync<UserDto>("/api/v1/auth/me", ct: ct);
}
