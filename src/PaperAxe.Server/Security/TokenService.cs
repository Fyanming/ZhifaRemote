using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PaperAxe.Server.Security;

/// <summary>
/// 轻量 HS256 JWT（遵循 RFC 7519 格式，自行签发与校验），避免引入额外依赖。
/// 承载用户身份，供 HTTP 接口与 WebSocket 信令复用。
/// </summary>
public sealed class TokenService
{
    private readonly byte[] _secret;
    private readonly TimeSpan _lifetime;

    public TokenService(string secret, int lifetimeDays)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 16)
        {
            throw new InvalidOperationException("TokenSecret 缺失或过短，请在配置中设置至少 16 位随机密钥。");
        }
        _secret = Encoding.UTF8.GetBytes(secret);
        _lifetime = TimeSpan.FromDays(Math.Clamp(lifetimeDays, 1, 365));
    }

    public string Issue(long userId, string username)
    {
        var now = DateTimeOffset.UtcNow;
        var header = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["sub"] = userId,
            ["name"] = username,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(_lifetime).ToUnixTimeSeconds()
        }));
        var signingInput = $"{header}.{payload}";
        var signature = Base64Url(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{signature}";
    }

    public bool TryValidate(string? token, out long userId, out string username)
    {
        userId = 0;
        username = "";
        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Split('.');
        if (parts.Length != 3) return false;

        var signingInput = $"{parts[0]}.{parts[1]}";
        var expected = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(signingInput));
        byte[] actual;
        try
        {
            actual = FromBase64Url(parts[2]);
        }
        catch
        {
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return false;

        try
        {
            using var doc = JsonDocument.Parse(FromBase64Url(parts[1]));
            var root = doc.RootElement;
            if (root.GetProperty("exp").GetInt64() < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return false;
            userId = root.GetProperty("sub").GetInt64();
            username = root.GetProperty("name").GetString() ?? "";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized = (normalized.Length % 4) switch
        {
            2 => normalized + "==",
            3 => normalized + "=",
            _ => normalized
        };
        return Convert.FromBase64String(normalized);
    }
}
