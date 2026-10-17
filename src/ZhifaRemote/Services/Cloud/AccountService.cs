using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZhifaRemote.Services.Cloud;

/// <summary>
/// 账号会话管理：持有当前登录信息，并用 Windows DPAPI 加密后落地到本机，
/// 实现“一次登录、长期免登”。令牌属于用户级机密，仅当前 Windows 账户可解密。
/// </summary>
public sealed class AccountService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string StoreDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PaperAxe");
    private static readonly string StorePath = Path.Combine(StoreDirectory, "account.dat");

    public CloudAuth? Current { get; private set; }
    public bool IsSignedIn => Current is not null;
    public string DeviceName { get; set; } = Environment.MachineName;
    public string? DeviceCode => Current?.DeviceCode;
    public string? Token => Current?.Token;
    public string? Username => Current?.Username;

    public void SetSession(CloudAuth auth) => Current = auth;

    public void SignOut()
    {
        Current = null;
        try
        {
            if (File.Exists(StorePath)) File.Delete(StorePath);
        }
        catch (IOException)
        {
        }
    }

    public async Task<bool> SaveAsync()
    {
        if (Current is null) return false;
        try
        {
            Directory.CreateDirectory(StoreDirectory);
            var plain = JsonSerializer.SerializeToUtf8Bytes(Current, JsonOptions);
            var sealedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(StorePath, sealedBytes);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<bool> LoadAsync()
    {
        try
        {
            if (!File.Exists(StorePath)) return false;
            var sealedBytes = await File.ReadAllBytesAsync(StorePath);
            var plain = ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
            Current = JsonSerializer.Deserialize<CloudAuth>(plain, JsonOptions);
            return Current is not null;
        }
        catch (Exception)
        {
            // 令牌已失效或换机，清除本地缓存
            SignOut();
            return false;
        }
    }
}
