using System.Security.Cryptography;
using System.Text.Json;

namespace RemoteDesk.Core.Crypto;

/// <summary>
/// 本机身份：设备 id + 长期签名密钥 + 长期 ECDH 密钥。
///
/// deviceId 由客户端生成并持久化，不是服务端分配的：
/// 服务端换库、迁机器都不会让本机"变成另一台设备"，而 deviceId 又是
/// <c>d-&lt;deviceId&gt;</c> 房间名与同账号设备列表的主键。
///
/// 私钥落地在 <c>%LOCALAPPDATA%\RemoteDesk\identity.json</c>，
/// 用 DPAPI 加密（仅当前用户可解），避免明文私钥被同机其他账号读走。
/// </summary>
public sealed class DeviceIdentity
{
    public string DeviceId { get; }
    public ECDsa SigningKey { get; }
    public ECDiffieHellman KeyAgreement { get; }
    public byte[] SignPublicRaw { get; }
    public byte[] EcdhPublicRaw { get; }

    private DeviceIdentity(string deviceId, ECDsa signing, ECDiffieHellman ka)
    {
        DeviceId = deviceId;
        SigningKey = signing;
        KeyAgreement = ka;
        SignPublicRaw = EcPointCodec.Export(signing);
        EcdhPublicRaw = EcPointCodec.Export(ka);
    }

    public string SignPublicB64 => Crypto.Base64Url.Encode(SignPublicRaw);
    public string EcdhPublicB64 => Crypto.Base64Url.Encode(EcdhPublicRaw);

    public static DeviceIdentity Create()
    {
        var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ka = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var id = RandomNumberGenerator.GetBytes(16);
        return new DeviceIdentity(Convert.ToHexString(id).ToLowerInvariant(), signing, ka);
    }

    public sealed class PersistedShape
    {
        public string DeviceId { get; set; } = "";
        public string SignPkcs8 { get; set; } = "";
        public string EcdhPkcs8 { get; set; } = "";
        public int Version { get; set; } = 1;
    }

    /// <summary>序列化为可直接落盘的字符串（未加密）。加密由调用方决定。</summary>
    public string ExportJson() => JsonSerializer.Serialize(new PersistedShape
    {
        DeviceId = DeviceId,
        SignPkcs8 = Convert.ToBase64String(SigningKey.ExportPkcs8PrivateKey()),
        EcdhPkcs8 = Convert.ToBase64String(KeyAgreement.ExportPkcs8PrivateKey()),
    });

    public static DeviceIdentity FromJson(string json)
    {
        var s = JsonSerializer.Deserialize<PersistedShape>(json) ?? throw new FormatException("身份文件无法解析");
        if (string.IsNullOrWhiteSpace(s.DeviceId)) throw new FormatException("身份文件缺少 deviceId");
        var signing = ECDsa.Create();
        signing.ImportPkcs8PrivateKey(Convert.FromBase64String(s.SignPkcs8), out _);
        var ka = ECDiffieHellman.Create();
        ka.ImportPkcs8PrivateKey(Convert.FromBase64String(s.EcdhPkcs8), out _);
        return new DeviceIdentity(s.DeviceId, signing, ka);
    }

    public void Dispose()
    {
        SigningKey.Dispose();
        KeyAgreement.Dispose();
    }
}
