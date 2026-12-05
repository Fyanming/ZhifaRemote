using System.Text;

namespace RemoteDesk.Core.Crypto;

/// <summary>
/// base64url 编解码。服务端下发的公钥、票据都是这个格式（无填充、-_ 代替 +/）。
/// 直接 Convert.FromBase64String 会因为 '-' '_' 和缺失填充抛异常，所以必须自己补。
/// </summary>
public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<byte>();
        var s = text.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }

    public static string EncodeUtf8(string text) => Encode(Encoding.UTF8.GetBytes(text));
}
