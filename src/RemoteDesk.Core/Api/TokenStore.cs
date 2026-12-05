using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDesk.Core.Api;

/// <summary>
/// 登录态。落盘用 <see cref="SecureFile"/>（Windows 上是 DPAPI）。
///
/// 服务器地址与账号信息一起存：用户换服务器时自动清空登录态，
/// 否则会出现「用 A 服务器的 token 去请求 B 服务器」这种必然 401 的状态。
/// </summary>
public sealed class TokenStore
{
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; set; } = "";
    [JsonPropertyName("accessToken")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("accessExpiresAt")] public long AccessExpiresAt { get; set; }
    [JsonPropertyName("refreshToken")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("refreshExpiresAt")] public long RefreshExpiresAt { get; set; }
    [JsonPropertyName("user")] public UserDto? User { get; set; }

    [JsonIgnore] public string Path { get; private set; } = "";
    [JsonIgnore] public bool IsLoggedIn => !string.IsNullOrEmpty(AccessToken) && !string.IsNullOrEmpty(RefreshToken);
    [JsonIgnore] public bool RefreshExpired => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= RefreshExpiresAt;

    /// <summary>access 剩余不足 60 秒就该主动续期，别等 401。</summary>
    [JsonIgnore]
    public bool AccessExpiring
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= AccessExpiresAt - 60_000;

    public static TokenStore Load(string path)
    {
        var store = new TokenStore { Path = path };
        var text = SecureFile.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return store;
        try
        {
            var loaded = JsonSerializer.Deserialize<TokenStore>(text);
            if (loaded is null) return store;
            loaded.Path = path;
            return loaded;
        }
        catch (JsonException)
        {
            return store;
        }
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(Path)) return;
        SecureFile.WriteAllText(Path, JsonSerializer.Serialize(this));
    }

    public void Apply(TokenPairResponse pair, string baseUrl)
    {
        BaseUrl = baseUrl;
        AccessToken = pair.AccessToken;
        AccessExpiresAt = pair.AccessExpiresAt;
        RefreshToken = pair.RefreshToken;
        RefreshExpiresAt = pair.RefreshExpiresAt;
        if (pair.User is not null) User = pair.User;
        Save();
    }

    public void Clear()
    {
        AccessToken = "";
        RefreshToken = "";
        AccessExpiresAt = 0;
        RefreshExpiresAt = 0;
        User = null;
        Save();
    }

    public static string DefaultPath()
    {
        var dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");
        return System.IO.Path.Combine(dir, "session.dat");
    }
}
