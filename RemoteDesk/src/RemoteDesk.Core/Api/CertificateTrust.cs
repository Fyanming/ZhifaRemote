using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteDesk.Core.Api;

/// <summary>
/// 自签证书信任（TOFU + pinning）。
///
/// 为什么不用 CA 体系：服务器是未备案域名 + 国内 IP，80/443 会被 SNI 阻断，
/// 拿不到公网证书，只能用自签。自签证书无法通过链校验，于是改成
/// 「第一次见到就记住指纹，之后必须一模一样」。
///
/// 这能防住后续的中间人，但防不住第一次连接时的中间人 —— 所以 UI 必须把
/// 指纹显示出来，让用户和被控端界面上的一串数字对照一次。
/// </summary>
public sealed class CertificateTrust
{
    private readonly string _pinPath;
    private string? _pinned;

    public CertificateTrust(string? pinPath = null)
    {
        _pinPath = pinPath ?? DefaultPath();
        _pinned = LoadPin();
    }

    public string? PinnedFingerprint => _pinned;

    /// <summary>首次连接自动接受并把指纹存起来（TOFU）。设为 false 时首次连接直接失败。</summary>
    public bool AcceptOnFirstUse { get; set; } = true;

    /// <summary>首次记录指纹时触发，参数是格式化后的指纹（8 组 4 位）。</summary>
    public event Action<string>? FirstUseRecorded;

    /// <summary>指纹变化时触发——这可能是服务器换证书，也可能是中间人。</summary>
    public event Action<string, string>? FingerprintChanged;

    public bool Validate(X509Certificate2? certificate)
    {
        if (certificate is null) return false;
        var fingerprint = ComputeFingerprint(certificate);

        if (_pinned is null)
        {
            if (!AcceptOnFirstUse) return false;
            _pinned = fingerprint;
            SavePin(fingerprint);
            FirstUseRecorded?.Invoke(Format(fingerprint));
            return true;
        }

        if (string.Equals(_pinned, fingerprint, StringComparison.OrdinalIgnoreCase)) return true;
        FingerprintChanged?.Invoke(Format(_pinned), Format(fingerprint));
        return false;
    }

    public RemoteCertificateValidationCallback CreateCallback()
        => (_, cert, _, _) => Validate(cert is null ? null : new X509Certificate2(cert));

    public void Reset()
    {
        _pinned = null;
        try { if (File.Exists(_pinPath)) File.Delete(_pinPath); } catch (IOException) { }
    }

    public void Trust(string fingerprint)
    {
        _pinned = fingerprint;
        SavePin(fingerprint);
    }

    public static string ComputeFingerprint(X509Certificate2 cert)
        => Convert.ToHexString(SHA256.HashData(cert.RawData));

    public static string Format(string hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length < 64) return hex;
        var groups = new List<string>();
        for (var i = 0; i + 4 <= hex.Length && groups.Count < 16; i += 4)
            groups.Add(hex.Substring(i, 4));
        return string.Join(' ', groups);
    }

    public static string DefaultPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");
        return Path.Combine(dir, "server.pin");
    }

    private string? LoadPin()
    {
        try
        {
            return File.Exists(_pinPath) ? File.ReadAllText(_pinPath).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void SavePin(string fingerprint)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_pinPath)!);
            File.WriteAllText(_pinPath, fingerprint);
        }
        catch (IOException)
        {
            // 写不进去不致命：本次会话仍然可用，只是下次要重新确认
        }
    }
}
