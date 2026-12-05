using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk.Core.Crypto;

/// <summary>
/// 设备身份的"作用域"：同一台机器上，每个「服务器 + 账号」组合拥有自己独立的设备身份。
///
/// 为什么需要它：服务端把 deviceId 绑定到 user_id，一个 deviceId 只能属于一个账号。
/// 客户端若把 deviceId 全局单例（identity.dat）在多个账号间复用，换账号登录后拿旧
/// deviceId 去注册，服务端就会回 403「该设备 id 已绑定到其他账号」——表现为设置页
/// 换码/改密码失败，或者登录后设备注册失败。
///
/// 按作用域隔离后：
///   · 同一账号在同一台机器上始终是同一个 deviceId（设备码稳定，切回来不会变成新设备）；
///   · 不同账号各用各的 deviceId，互不冲突。
///
/// 作用域串做哈希而不是明文拼接：账号 id / 服务器地址可能含路径非法字符，且不该出现在文件名里。
/// </summary>
public static class IdentityScope
{
    /// <summary>
    /// 旧版全局身份文件名（无账号后缀）。用于首次迁移：把它认领给当前账号，避免老用户丢设备码。
    /// </summary>
    public const string LegacyFileName = "identity.dat";

    /// <summary>
    /// 计算某「服务器 + 账号」的身份文件名后缀（16 位十六进制，稳定）。
    /// 账号 id 为空时返回 null —— 未登录时不应切换到任何账号身份。
    /// </summary>
    public static string? Suffix(string serverUrl, string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var raw = (serverUrl ?? "").TrimEnd('/') + "\n" + userId.Trim();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        // 取前 8 字节：32 位十六进制足够在低单台机器上区分账号，碰撞概率可忽略
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    /// <summary>账号专属身份文件名，如 identity-a1b2c3d4e5f60718.dat。</summary>
    public static string FileName(string serverUrl, string? userId)
    {
        var s = Suffix(serverUrl, userId);
        return s is null ? LegacyFileName : $"identity-{s}.dat";
    }
}
