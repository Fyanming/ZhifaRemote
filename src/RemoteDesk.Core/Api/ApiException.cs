namespace RemoteDesk.Core.Api;

/// <summary>
/// 服务端返回的结构化错误。
///
/// 一定要保留 <see cref="Code"/>：错误文案是给人看的，会变；
/// 分支逻辑（密码错 / 设备离线 / 账号锁定 / 票据过期）必须按 code 走。
/// </summary>
public sealed class ApiException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public int? RetryAfterSec { get; }

    public ApiException(int status, string code, string message, int? retryAfterSec = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        RetryAfterSec = retryAfterSec;
    }

    public bool IsAuthFailure => Status == 401;

    /// <summary>
    /// 设备 id 归属冲突：服务端 register 拒绝"该设备 id 已绑定到其他账号"（403 forbidden）。
    /// 文案会变，但 code + status + 关键片段足够稳定；用于客户端自愈重建设备身份。
    /// </summary>
    public bool IsDeviceOwnershipConflict
        => Status == 403 && Code == "forbidden" && Message.Contains("已绑定到其他账号");

    /// <summary>网络层失败（连不上、超时、DNS），码是本地的，不与服务端错误码混用。</summary>
    public static ApiException Network(string message, Exception? inner = null)
        => new(0, "network_error", message, null, inner);

    /// <summary>面向用户的中文提示。服务端 message 已经足够具体时直接用它。</summary>
    public string FriendlyMessage => Code switch
    {
        "network_error" => "连不上服务器，请检查网络或服务器地址",
        "device_not_found" => "设备码不存在，或该设备已移除",
        "password_not_set" => "对方设备没有设置连接密码",
        "device_offline" => "对方设备当前不在线",
        "device_locked" => RetryAfterSec is > 0 ? $"密码错误次数过多，请 {Math.Max(1, (RetryAfterSec.Value + 59) / 60)} 分钟后再试" : "设备已锁定",
        "too_many_requests" => "操作过于频繁，请稍后再试",
        "account_locked" => RetryAfterSec is > 0 ? $"账号已锁定，请 {Math.Max(1, (RetryAfterSec.Value + 59) / 60)} 分钟后再试" : "账号已锁定",
        "unauthorized" => "账号或密码不正确",
        "username_taken" => "用户名已被占用",
        "device_limit" => "该账号下的设备数量已达上限",
        "forbidden" => Message,
        _ => string.IsNullOrWhiteSpace(Message) ? "操作失败" : Message,
    };
}
