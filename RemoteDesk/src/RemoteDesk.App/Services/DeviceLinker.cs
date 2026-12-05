using RemoteDesk.Core.Api;
using RemoteDesk.Core.Crypto;

namespace RemoteDesk.App.Services;

/// <summary>连接目标：同账号设备，或者一串设备码 + 密码。</summary>
public sealed class ConnectTarget
{
    /// <summary>被控端 deviceId（房间名就是 d-&lt;deviceId&gt;）。</summary>
    public required string HostDeviceId { get; init; }

    /// <summary>被控端显示名，只用于 UI。</summary>
    public string HostName { get; init; } = "远程设备";

    /// <summary>被控端签名公钥（base64url）。同账号来自设备列表，跨账号来自 authorize 响应。</summary>
    public required string HostSignPub { get; init; }

    /// <summary>跨账号授权票据；同账号为 null。</summary>
    public string? GrantToken { get; init; }

    /// <summary>被控端允许的能力（服务端判定，客户端只做提示与预禁用）。</summary>
    public bool AllowView { get; init; } = true;
    public bool AllowTerminal { get; init; }
    public bool AllowFile { get; init; }
    public bool IsCrossAccount => !string.IsNullOrEmpty(GrantToken);
}

/// <summary>
/// 「连接一台设备」的全部前置工作：判定路径 → 拿公钥 → 签票。
///
/// 这一段被抽出来，是因为它有两套完全不同的入口（同账号列表点选 / 输入设备码），
/// 但后续的「建中继 → 握手 → 协商」完全一样。不抽出来的话，
/// 两条路径会出现「一个能连一个连不上」这种只在特定入口复现的 bug。
/// </summary>
public sealed class DeviceLinker
{
    private readonly ApiClient _api;
    private readonly DeviceClient _devices;

    public DeviceLinker(ApiClient api, DeviceClient devices)
    {
        _api = api;
        _devices = devices;
    }

    /// <summary>同账号：设备必须在线，公钥从设备列表取（服务端已保证是账号内的设备）。</summary>
    public Task<ConnectTarget> FromDeviceListAsync(DeviceDto device, CancellationToken ct = default)
    {
        // 同账号这一段是纯本地校验 + 组装，不需要任何网络往返：
        // 公钥与能力位都在设备列表里，票据由服务端在进房时按账号关系判定。
        if (string.IsNullOrEmpty(device.SignPub))
            throw new ApiException(0, "no_pubkey", "该设备的公钥缺失，请让对方重新登录一次");

        if (!device.Online)
            throw new ApiException(0, "offline", "对方设备不在线。远程桌面需要被控端保持运行");

        return Task.FromResult(new ConnectTarget
        {
            HostDeviceId = device.DeviceId,
            HostName = device.Name,
            HostSignPub = device.SignPub,
            AllowView = device.AllowView,
            AllowTerminal = device.AllowTerminal,
            AllowFile = device.AllowFile,
        });
    }

    /// <summary>
    /// 跨账号：用设备码 + 密码向服务端换一张 120 秒有效的一次性票据。
    /// 票据里不含任何账号信息，只证明「这台设备同意你连它」。
    /// </summary>
    public async Task<ConnectTarget> FromCodeAsync(string code, string password, CancellationToken ct = default)
    {
        var normalized = NormalizeCode(code);
        if (normalized.Length != 9)
            throw new ApiException(400, "bad_code", "设备码是 9 位数字，请检查是否输入完整");

        if (string.IsNullOrEmpty(password))
            throw new ApiException(400, "bad_password", "请输入该设备的连接密码");

        var resp = await _devices.AuthorizeAsync(normalized, password, AppServices.Identity.DeviceId, ct)
            .ConfigureAwait(false);

        Settings.Current.AddRecentCode(FormatCode(normalized));
        Settings.Current.Save();

        return new ConnectTarget
        {
            HostDeviceId = resp.HostDeviceId,
            HostName = resp.HostName ?? "远程设备",
            HostSignPub = resp.HostSignPub,
            GrantToken = resp.GrantToken,
            AllowView = resp.AllowView,
            AllowTerminal = resp.AllowTerminal,
            AllowFile = resp.AllowFile,
        };
    }

    /// <summary>本机作为被控端时，为来访者签一张 host 票。</summary>
    public Task<RelayTicketResponse> TicketAsHostAsync(CancellationToken ct = default)
        => _devices.IssueTicketWithRetryAsync("d-" + AppServices.Identity.DeviceId, "host", null, ct: ct);

    /// <summary>本机作为控制端时，为连接目标签一张 guest 票。</summary>
    public Task<RelayTicketResponse> TicketAsGuestAsync(ConnectTarget target, CancellationToken ct = default)
        => _devices.IssueTicketWithRetryAsync("d-" + target.HostDeviceId, "guest", target.GrantToken, ct: ct);

    /// <summary>同账号被控端校验来访者公钥：必须在本账号设备列表里。</summary>
    public async Task<Func<byte[], bool>> BuildTrustedKeyPredicateAsync(CancellationToken ct = default)
    {
        var list = await _devices.ListAsync(AppServices.Identity.DeviceId, ct).ConfigureAwait(false);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in list.Devices)
        {
            if (string.IsNullOrEmpty(d.SignPub)) continue;
            try { set.Add(Convert.ToHexString(Base64Url.Decode(d.SignPub))); }
            catch (FormatException) { /* 服务端不该给出坏公钥，跳过即可 */ }
        }
        return raw => set.Contains(Convert.ToHexString(raw));
    }

    /// <summary>
    /// 被控端核销访客票据。这是跨账号连接里唯一可信的判据：
    /// 客户端不做任何「密码对不对」的判断，全部交给服务端，且票据一次性。
    /// </summary>
    public async Task<RemoteDesk.Core.Session.GrantOutcome> ConsumeGrantAsync(string token, CancellationToken ct = default)
    {
        try
        {
            var r = await _devices.ConsumeGrantAsync(token, AppServices.Identity.DeviceId, ct).ConfigureAwait(false);
            return new RemoteDesk.Core.Session.GrantOutcome
            {
                Ok = r.Ok,
                GuestUserId = r.GuestUserId,
                GuestDeviceId = r.GuestDeviceId,
                AllowView = r.AllowView,
                AllowTerminal = r.AllowTerminal,
                AllowFile = r.AllowFile,
            };
        }
        catch (ApiException)
        {
            return new RemoteDesk.Core.Session.GrantOutcome { Ok = false };
        }
    }

    public static string NormalizeCode(string code)
        => new(code.Where(char.IsDigit).ToArray());

    /// <summary>9 位码拆成 <c>123 456 789</c>，人眼更容易核对。</summary>
    public static string FormatCode(string code)
    {
        var d = NormalizeCode(code);
        return d.Length == 9 ? $"{d[..3]} {d[3..6]} {d[6..]}" : d;
    }
}
