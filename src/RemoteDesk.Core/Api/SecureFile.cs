using System.Runtime.InteropServices;

namespace RemoteDesk.Core.Api;

/// <summary>
/// Windows DPAPI 封装（CryptProtectData / CryptUnprotectData）。
///
/// 为什么要它：身份私钥和 refresh token 是长期凭据，明文落盘等于
/// 「复制一个文件就能冒充这台机器」。DPAPI 把密钥绑到当前用户 + 本机，
/// 文件被拷到别的机器上解不开。
///
/// .NET 8 的 <c>ProtectedData</c> 在 System.Security.Cryptography.ProtectedData 包里，
/// 为保持零 NuGet 依赖，这里直接 P/Invoke crypt32。非 Windows 平台返回 null，
/// 调用方自行降级为明文（本程序只发布 Windows 版，降级分支仅用于 Linux 单测）。
/// </summary>
internal static class Dpapi
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static bool Available => OperatingSystem.IsWindows();

    public static byte[]? Protect(byte[] plain)
    {
        if (!Available) return null;
        var inPtr = Marshal.AllocHGlobal(plain.Length);
        try
        {
            Marshal.Copy(plain, 0, inPtr, plain.Length);
            var input = new DataBlob { cbData = plain.Length, pbData = inPtr };
            if (!CryptProtectData(ref input, "RemoteDesk", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out var output))
                return null;
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public static byte[]? Unprotect(byte[] cipher)
    {
        if (!Available) return null;
        var inPtr = Marshal.AllocHGlobal(cipher.Length);
        try
        {
            Marshal.Copy(cipher, 0, inPtr, cipher.Length);
            var input = new DataBlob { cbData = cipher.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out var output))
                return null;
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }
}

/// <summary>
/// 把一个字符串安全落盘：Windows 上走 DPAPI，其它平台退化为明文并加标记。
/// 文件格式：首行 "dpapi" 或 "plain"，其后是 base64。
/// </summary>
public static class SecureFile
{
    public static string? ReadAllText(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var reader = new StreamReader(path);
            var tag = reader.ReadLine();
            var payload = reader.ReadToEnd().Trim();
            if (string.IsNullOrEmpty(payload)) return null;
            var bytes = Convert.FromBase64String(payload);
            if (tag == "dpapi")
            {
                var plain = Dpapi.Unprotect(bytes);
                return plain is null ? null : System.Text.Encoding.UTF8.GetString(plain);
            }
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void WriteAllText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var protectedBytes = Dpapi.Protect(bytes);
        if (protectedBytes is not null)
        {
            File.WriteAllText(path, "dpapi\n" + Convert.ToBase64String(protectedBytes));
            return;
        }
        File.WriteAllText(path, "plain\n" + Convert.ToBase64String(bytes));
    }
}
