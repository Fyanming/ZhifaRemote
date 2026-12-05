using System.IO;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using RemoteDesk.Core;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Crypto;

namespace RemoteDesk.App.Services;

/// <summary>
/// 应用的全局单例容器。
///
/// 刻意不引 DI 框架：这个应用的依赖数量是十几级，不是几百级，
/// 手写一个 Initialize 比装容器更好调试（尤其出问题是「谁先初始化」的时候）。
/// </summary>
public static class AppServices
{
    private static bool _init;

    public static ApiClient Api { get; private set; } = null!;
    public static AuthClient Auth { get; private set; } = null!;
    public static DeviceClient Devices { get; private set; } = null!;
    public static DeviceIdentity Identity { get; private set; } = null!;
    public static CertificateTrust Trust { get; private set; } = null!;

    public static DeviceLinker Linker { get; private set; } = null!;
    public static PresenceService Presence { get; private set; } = null!;

    public static event Action? Initialized;

    public static bool IsInitialized => _init;

    /// <summary>
    /// 本机设备码的内存缓存。只为了「设置页打开时能显示码」——
    /// 设备码会随重新注册变化，落盘反而会出现「显示的是旧码」的坑，
    /// 所以只存内存，进程重启后由一次注册重新拿到。
    /// </summary>
    public static string? LastSelfCode { get; set; }

    private static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");

    public static string DataDirPublic => DataDir;

    public static void Initialize()
    {
        if (_init) return;
        Directory.CreateDirectory(DataDir);
        AppLog.Initialize();
        // Core 层（信令/打洞）的日志经由这里落到同一个文件
        CoreLog.Sink = (message, info) => { if (info) AppLog.Info(message); else AppLog.Debug(message); };

        Trust = new CertificateTrust(Path.Combine(DataDir, "server.pin"));
        Trust.FirstUseRecorded += fp => AppLog.Info("首次记录服务器证书指纹 " + fp);
        Trust.FingerprintChanged += (oldFp, newFp) =>
            AppLog.Warn($"服务器证书指纹变化：{oldFp} -> {newFp}（若不是换证书，说明可能被中间人劫持）");

        var tokens = TokenStore.Load(Path.Combine(DataDir, "session.dat"));
        Api = CreateApi(Settings.Current.ServerUrl, tokens);
        Auth = new AuthClient(Api);
        Devices = new DeviceClient(Api);

        // 初始装一个"未分账号"的占位身份。登录成功后 UseIdentityForAccount 会切换到
        // 该账号专属身份；这样即使某个页面在登录前意外读到 Identity，也不会是 null。
        Identity = DeviceIdentityStore.LoadOrCreate(Path.Combine(DataDir, "identity.dat"));
        AppLog.Info($"本机默认 deviceId={Identity.DeviceId}");

        Linker = new DeviceLinker(Api, Devices);
        Presence = new PresenceService(Devices);

        _init = true;
        Initialized?.Invoke();
    }

    /// <summary>
    /// 造一个会走 TOFU 指纹校验的 ApiClient。
    ///
    /// 不传 handler 的话，HttpClient 会对自签证书直接抛
    /// <c>AuthenticationException: 基础连接已关闭</c>，用户看到的只是「网络错误」。
    /// 服务器是未备案域名 + 国内 IP，拿不到公网证书，所以 https 一定是自签的 ——
    /// 这条路径不是可选项，是标配。
    /// </summary>
    private static ApiClient CreateApi(string baseUrl, TokenStore tokens)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                Trust.Validate(cert is null ? null : new X509Certificate2(cert)),
        };
        return new ApiClient(baseUrl, tokens, handler);
    }

    /// <summary>
    /// 切换服务器。清空 pin 与 token —— 换服务器之后，旧服务器的证书指纹与
    /// 令牌都没有意义，继续用会表现为「登录成功但列表全空」。
    /// </summary>
    public static void ChangeServer(string baseUrl)
    {
        Settings.Current.SetServer(baseUrl);

        Trust.Reset();
        Api.Dispose();
        var tokens = TokenStore.Load(Path.Combine(DataDir, "session.dat"));
        tokens.Clear();
        tokens.Save();

        Api = CreateApi(baseUrl, tokens);
        Auth = new AuthClient(Api);
        Devices = new DeviceClient(Api);
        Linker = new DeviceLinker(Api, Devices);
        Presence = new PresenceService(Devices);

        AppLog.Info("服务器切换为 " + baseUrl);
    }

    /// <summary>
    /// 切换到指定账号的设备身份。登录后（含重启静默登录）必须调用。
    ///
    /// 服务端把 deviceId 绑定到账号，一个 deviceId 只能属于一个账号。若所有账号共用
    /// identity.dat，换账号登录时拿旧 deviceId 去注册就会收到 403「已绑定到其他账号」。
    /// 每个账号用独立身份文件后：同账号设备码稳定，跨账号互不冲突。
    ///
    /// 迁移：第一次为某账号切换时，若它专属的文件不存在而旧的 identity.dat 存在，
    /// 就把旧身份认领给这个账号（复制过去），老用户不会因此丢设备码。
    /// </summary>
    public static void UseIdentityForAccount(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            AppLog.Warn("账号 id 为空，保持当前设备身份");
            return;
        }

        var accountFile = Path.Combine(DataDir, IdentityScope.FileName(Settings.Current.ServerUrl, userId));
        var legacyFile = Path.Combine(DataDir, IdentityScope.LegacyFileName);

        // 首次为这个账号建立身份：把旧的全局身份认领过来，避免老用户设备码变化
        if (!File.Exists(accountFile) && File.Exists(legacyFile))
        {
            try
            {
                File.Copy(legacyFile, accountFile, overwrite: false);
                AppLog.Info("旧设备身份已认领给账号 " + userId);
            }
            catch (Exception ex)
            {
                AppLog.Warn("迁移旧设备身份失败，将为该账号新建", ex);
            }
        }

        var previous = Identity;
        Identity = DeviceIdentityStore.LoadOrCreate(accountFile);
        if (!ReferenceEquals(previous, Identity)) previous?.Dispose();
        AppLog.Info($"账号 {userId} 的 deviceId={Identity.DeviceId}");
    }

    /// <summary>
    /// 注册被服务端以「设备 id 已绑定到其他账号」拒绝时调用：为当前账号强制换一个新身份。
    /// 这是兜底路径——正常情况下 UseIdentityForAccount 已按账号隔离，不会走到这里；
    /// 仅在老账号身份与服务端归属记录不一致（如服务端换库）时自愈。
    /// </summary>
    public static void RegenerateIdentityForAccount(string? userId)
    {
        var accountFile = Path.Combine(DataDir, IdentityScope.FileName(Settings.Current.ServerUrl, userId));
        var previous = Identity;
        Identity = DeviceIdentityStore.CreateAndSave(accountFile);
        previous?.Dispose();
        AppLog.Warn($"设备身份归属冲突，已为账号 {userId} 重建：deviceId={Identity.DeviceId}");
    }
}

/// <summary>设备身份的持久化（DPAPI 加密）。</summary>
public static class DeviceIdentityStore
{
    public static DeviceIdentity LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = SecureFile.ReadAllText(path);
                if (!string.IsNullOrWhiteSpace(json)) return DeviceIdentity.FromJson(json);
            }
        }
        catch (Exception ex)
        {
            // 身份文件损坏时不能静默重建：重建等于「变成另一台设备」，
            // 用户会发现自己从设备列表里消失。这里备份一份再重建。
            AppLog.Error("身份文件无法解析，已备份并重建", ex);
            try { File.Copy(path, path + ".bad-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true); }
            catch (IOException) { }
        }

        return CreateAndSave(path);
    }

    /// <summary>强制新建身份并覆盖落盘（归属冲突自愈时使用）。</summary>
    public static DeviceIdentity CreateAndSave(string path)
    {
        var id = DeviceIdentity.Create();
        try { SecureFile.WriteAllText(path, id.ExportJson()); }
        catch (Exception ex) { AppLog.Error("身份文件写入失败", ex); }
        return id;
    }
}
