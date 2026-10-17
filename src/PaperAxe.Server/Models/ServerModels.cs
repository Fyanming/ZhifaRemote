namespace PaperAxe.Server.Models;

/// <summary>注册请求：用户名 + 密码 + 本机设备名。</summary>
public sealed record RegisterRequest(string Username, string Password, string DeviceName);

/// <summary>登录请求：用户名 + 密码 + 本机设备名。</summary>
public sealed record LoginRequest(string Username, string Password, string DeviceName);

/// <summary>认证成功后的返回体，含令牌与本机设备信息。</summary>
public sealed record AuthResponse(
    string Token,
    long UserId,
    string Username,
    string DeviceCode,
    string DeviceName);

/// <summary>设备对外信息，用于同账号设备列表。</summary>
public sealed record DeviceInfo(
    long DeviceId,
    string DeviceCode,
    string Name,
    bool Online,
    bool HasLinkPassword);

/// <summary>跨账号连接前的链接密码校验请求。</summary>
public sealed record LinkVerifyRequest(string DeviceCode, string? LinkPassword);

/// <summary>链接密码校验结果，成功时返回会话票据与对端端点。</summary>
public sealed record LinkVerifyResponse(
    bool Ok,
    string? Message,
    string? Ticket,
    string? PeerTicket);

/// <summary>更新本机链接密码。</summary>
public sealed record SetLinkPasswordRequest(string? LinkPassword);

/// <summary>统一错误返回体。</summary>
public sealed record ErrorResponse(string Message);
