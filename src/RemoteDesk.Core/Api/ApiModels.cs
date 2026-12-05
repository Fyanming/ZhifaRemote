using System.Text.Json.Serialization;

namespace RemoteDesk.Core.Api;

/// <summary>
/// 服务端 DTO。
///
/// 字段名必须与服务端 JSON 严格一致（服务端是 camelCase，见 docs/API与中继协议.md）。
/// 这里统一用 [JsonPropertyName] 显式标注，不依赖命名策略 —— 命名策略一旦被
/// 别处改动，症状是「登录成功但 username 全是 null」，排查成本很高。
/// </summary>
public sealed class UserDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; set; }
    [JsonPropertyName("lastLoginAt")] public long? LastLoginAt { get; set; }
}

public sealed class TokenPairResponse
{
    [JsonPropertyName("accessToken")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("accessExpiresAt")] public long AccessExpiresAt { get; set; }
    [JsonPropertyName("refreshToken")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("refreshExpiresAt")] public long RefreshExpiresAt { get; set; }
    [JsonPropertyName("tokenType")] public string TokenType { get; set; } = "Bearer";
    [JsonPropertyName("expiresInSec")] public int ExpiresInSec { get; set; }
    [JsonPropertyName("user")] public UserDto? User { get; set; }
}

public sealed class DeviceDto
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("lastSeenAt")] public long? LastSeenAt { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("codeFormatted")] public string? CodeFormatted { get; set; }
    [JsonPropertyName("hasPassword")] public bool HasPassword { get; set; }
    [JsonPropertyName("allowView")] public bool AllowView { get; set; }
    [JsonPropertyName("allowTerminal")] public bool AllowTerminal { get; set; }
    [JsonPropertyName("allowFile")] public bool AllowFile { get; set; }
    [JsonPropertyName("isSelf")] public bool IsSelf { get; set; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; set; }
    [JsonPropertyName("signPub")] public string? SignPub { get; set; }
    [JsonPropertyName("ecdhPub")] public string? EcdhPub { get; set; }
}

public sealed class DeviceRegisterResponse
{
    [JsonPropertyName("device")] public DeviceDto Device { get; set; } = new();
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("codeFormatted")] public string? CodeFormatted { get; set; }
    [JsonPropertyName("user")] public UserDto? User { get; set; }

    /// <summary>服务端下发的心跳间隔（0 表示老服务端未返回，用客户端兜底值）。</summary>
    [JsonPropertyName("heartbeatSec")] public int HeartbeatSec { get; set; }

    /// <summary>服务端下发的离线判定阈值（0 表示老服务端未返回）。</summary>
    [JsonPropertyName("offlineAfterSec")] public int OfflineAfterSec { get; set; }
}

public sealed class DeviceListResponse
{
    [JsonPropertyName("devices")] public List<DeviceDto> Devices { get; set; } = new();
    [JsonPropertyName("serverTime")] public long ServerTime { get; set; }
    [JsonPropertyName("heartbeatSec")] public int HeartbeatSec { get; set; } = 30;
    [JsonPropertyName("offlineAfterSec")] public int OfflineAfterSec { get; set; } = 90;
}

public sealed class HeartbeatResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("serverTime")] public long ServerTime { get; set; }
    [JsonPropertyName("heartbeatSec")] public int HeartbeatSec { get; set; } = 30;
    [JsonPropertyName("offlineAfterSec")] public int OfflineAfterSec { get; set; } = 90;
}

public sealed class DeviceUpdateResponse
{
    [JsonPropertyName("device")] public DeviceDto Device { get; set; } = new();
}

public sealed class AuthorizeResponse
{
    [JsonPropertyName("grantToken")] public string GrantToken { get; set; } = "";
    [JsonPropertyName("hostDeviceId")] public string HostDeviceId { get; set; } = "";
    [JsonPropertyName("hostName")] public string HostName { get; set; } = "";
    [JsonPropertyName("hostSignPub")] public string HostSignPub { get; set; } = "";
    [JsonPropertyName("allowView")] public bool AllowView { get; set; }
    [JsonPropertyName("allowTerminal")] public bool AllowTerminal { get; set; }
    [JsonPropertyName("allowFile")] public bool AllowFile { get; set; }
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
    [JsonPropertyName("expiresInSec")] public int ExpiresInSec { get; set; }
}

public sealed class GrantConsumeResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("guestUserId")] public string? GuestUserId { get; set; }
    [JsonPropertyName("guestDeviceId")] public string? GuestDeviceId { get; set; }
    [JsonPropertyName("allowView")] public bool AllowView { get; set; }
    [JsonPropertyName("allowTerminal")] public bool AllowTerminal { get; set; }
    [JsonPropertyName("allowFile")] public bool AllowFile { get; set; }
}

public sealed class RelayTicketResponse
{
    [JsonPropertyName("ticket")] public string Ticket { get; set; } = "";
    [JsonPropertyName("room")] public string Room { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
    [JsonPropertyName("expiresInSec")] public int ExpiresInSec { get; set; }
    [JsonPropertyName("relayUrl")] public string RelayUrl { get; set; } = "";
}

/// <summary>打洞信令票据：由账号服务器用共享密钥签发，客户端凭它接入 wss 信令。</summary>
public sealed class PunchTicketResponse
{
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("room")] public string Room { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("signaling")] public string Signaling { get; set; } = "";
    [JsonPropertyName("stun")] public string[] Stun { get; set; } = Array.Empty<string>();
    [JsonPropertyName("expiresInSec")] public int ExpiresInSec { get; set; }
}

public sealed class ApiErrorBody
{
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("retryAfterSec")] public int? RetryAfterSec { get; set; }
}

/// <summary>中继下行的控制消息（文本帧 JSON）。</summary>
public sealed class RelayControlMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("payload")] public System.Text.Json.JsonElement Payload { get; set; }
}
