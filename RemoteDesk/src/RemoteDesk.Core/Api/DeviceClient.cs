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

    /// <summary>打洞信令票据（P2P 优先时调用；服务端未启用会返回 404/501，调用方回落实继）。
    /// deviceId 必须传：打洞服务器要求 token.sub === 信令 register 上报的 deviceId。</summary>
    public Task<PunchTicketResponse> IssuePunchTicketAsync(
        string room, string role, string deviceId, string? grantToken = null, CancellationToken ct = default)
        => _api.PostAsync<PunchTicketResponse>("/api/v1/punch/token",
            new { room, role, deviceId, grantToken }, ct: ct);
}
