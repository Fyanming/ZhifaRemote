namespace RemoteDesk.Core.Api;

/// <summary>设备：注册 / 心跳 / 列表 / 配置 / 跨账号授权 / 中继票据。</summary>
public sealed class DeviceClient
{
    private readonly ApiClient _api;

    public DeviceClient(ApiClient api) => _api = api;

    public Task<DeviceRegisterResponse> RegisterAsync(
        string deviceId, string name, string platform, string signPub, string ecdhPub, CancellationToken ct = default)
        => _api.PostAsync<DeviceRegisterResponse>("/api/v1/devices/register",
            new { deviceId, name, platform, signPub, ecdhPub }, ct: ct);

    public Task<HeartbeatResponse> HeartbeatAsync(string deviceId, CancellationToken ct = default)
        => _api.PostAsync<HeartbeatResponse>("/api/v1/devices/heartbeat", new { deviceId }, ct: ct);

    public Task<DeviceListResponse> ListAsync(string selfDeviceId, CancellationToken ct = default)
        => _api.GetAsync<DeviceListResponse>("/api/v1/devices", ct: ct,
            headers: new Dictionary<string, string> { ["X-Device-Id"] = selfDeviceId });

    public Task<DeviceRegisterResponse> GetAsync(string deviceId, CancellationToken ct = default)
        => _api.GetAsync<DeviceRegisterResponse>("/api/v1/devices/get?deviceId=" + Uri.EscapeDataString(deviceId), ct: ct);

    public Task<DeviceUpdateResponse> UpdateAsync(
        string deviceId,
        string? name = null,
        string? password = null,
        bool? allowView = null,
        bool? allowTerminal = null,
        bool? allowFile = null,
        CancellationToken ct = default)
        => _api.PostAsync<DeviceUpdateResponse>("/api/v1/devices/update", new
        {
            deviceId,
            name,
            password,
            allowView,
            allowTerminal,
            allowFile,
        }, ct: ct);

    public Task RemoveAsync(string deviceId, CancellationToken ct = default)
        => _api.PostVoidAsync("/api/v1/devices/remove", new { deviceId }, ct: ct);

    public Task<AuthorizeResponse> AuthorizeAsync(
        string code, string password, string guestDeviceId, CancellationToken ct = default)
        => _api.PostAsync<AuthorizeResponse>("/api/v1/devices/authorize",
            new { code, password, guestDeviceId }, ct: ct);

    public Task<GrantConsumeResponse> ConsumeGrantAsync(
        string grantToken, string deviceId, CancellationToken ct = default)
        => _api.PostAsync<GrantConsumeResponse>("/api/v1/devices/grant/consume",
            new { grantToken, deviceId }, ct: ct);

    public Task<RelayTicketResponse> IssueTicketAsync(
        string room, string role, string? grantToken = null, CancellationToken ct = default)
        => _api.PostAsync<RelayTicketResponse>("/api/v1/relay/ticket",
            new { room, role, grantToken }, ct: ct);

    /// <summary>
    /// 申请中继票据的有限重试。取票是幂等读操作，每次都会由 ApiClient 新建并发送
    /// HttpRequestMessage，因此连接重置/超时后可以安全重试；业务拒绝（403/429 等）不重试。
    /// 注意：不能把同样的自动重试套到 refresh 上，旧刷新令牌重放会触发全设备登出。
    /// </summary>
    public async Task<RelayTicketResponse> IssueTicketWithRetryAsync(
        string room, string role, string? grantToken = null,
        int maxAttempts = 3, Func<int, TimeSpan>? delay = null, CancellationToken ct = default)
    {
        maxAttempts = Math.Clamp(maxAttempts, 1, 6);
        Exception? last = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var refreshVersionBefore = _api.RefreshAttemptVersion;
            try
            {
                return await IssueTicketAsync(room, role, grantToken, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == "network_error" && attempt < maxAttempts)
            {
                // 本轮可能已经历一次 refresh，且响应丢在网络上。此时不能再次请求，
                // 否则旧 refresh 重放可能触发服务端 revokeAll。让用户重新连接/登录，
                // 或等下一次显式操作使用当前已落盘的新令牌。
                if (_api.RefreshAttemptVersion != refreshVersionBefore) throw;
                last = ex;
                var wait = delay?.Invoke(attempt) ?? TimeSpan.FromMilliseconds(500 * attempt);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
        throw last!;
    }

    /// <summary>打洞信令票据（P2P 优先时调用；服务端未启用会返回 404/501，调用方回落实继）。
    /// deviceId 必须传：打洞服务器要求 token.sub === 信令 register 上报的 deviceId。</summary>
    public Task<PunchTicketResponse> IssuePunchTicketAsync(
        string room, string role, string deviceId, string? grantToken = null, CancellationToken ct = default)
        => _api.PostAsync<PunchTicketResponse>("/api/v1/punch/token",
            new { room, role, deviceId, grantToken }, ct: ct);
}
