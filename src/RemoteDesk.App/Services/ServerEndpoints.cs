using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDesk.App.Services;

/// <summary>
/// 服务器地址的唯一来源。
///
/// 设计目标是「装完就能用」：用户不该为了远程一台电脑先去查端口号。
/// 地址编译进 exe，登录页不出现任何地址输入框。
///
/// 但仍然留了一个不必重编译的口子 —— 运维换机、域名切换、临时连测试环境时，
/// 改 <c>%LOCALAPPDATA%\RemoteDesk\servers.json</c> 即可，无需重新分发客户端：
///
/// <code>
/// {
///   "api":    "https://remote.example.com",
///   "signal": "wss://remote.example.com/ws"
/// }
/// </code>
///
/// 也可以只写其中一个，另一个仍用内置默认。字段留空字符串表示「显式用内置」。
///
/// 为什么不用环境变量做主通道：客户端是给普通用户双击运行的，
/// 环境变量在他们那里等于不存在；而 servers.json 至少还能让运维远程指导着改。
/// </summary>
public static class ServerEndpoints
{
    /// <summary>
    /// 账号 + 中继服务器（relay-auth-server）。
    /// HTTP API 与 WebSocket 中继同端口，所以只需要这一个地址。
    /// v1.2.51：中继迁移到家用机 + frp 内网穿透，公网入口换新 VPS。
    /// </summary>
    public const string DefaultApi = "https://8.163.29.60:32312";

    /// <summary>
    /// 打洞信令服务器（udp-hole-punch-server）。与账号服务器不同机。
    /// 留空表示「不使用 P2P」：连不上时会自动跳过 P2P，直接走中继。
    /// </summary>
    public const string DefaultSignal = "wss://47.114.87.165:8080/ws";

    /// <summary>
    /// STUN 服务器，用于探测本机的公网映射（NAT 类型与外部地址）。
    /// 与信令同机不同端口：信令是 8080/tcp，STUN 是 3478/udp。
    /// </summary>
    public const string DefaultStun = "stun:47.114.87.165:3478";

    private static readonly Lazy<Endpoints> Resolved = new(Resolve, isThreadSafe: true);

    /// <summary>账号与中继服务器基地址，形如 https://host:port（不带尾斜杠）。</summary>
    public static string Api => Resolved.Value.Api;

    /// <summary>打洞信令地址。可能为空：表示不使用 P2P。</summary>
    public static string Signal => Resolved.Value.Signal;

    /// <summary>STUN 地址。可能为空：表示不做 NAT 探测，P2P 直连会放弃。</summary>
    public static string Stun => Resolved.Value.Stun;

    /// <summary>是否走了外部覆盖（设置页据此提示「当前不是内置地址」）。</summary>
    public static bool IsOverridden => Resolved.Value.Overridden;

    public static string OverrideFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteDesk", "servers.json");

    private sealed record Endpoints(string Api, string Signal, string Stun, bool Overridden);

    private sealed class FileShape
    {
        [JsonPropertyName("api")] public string? Api { get; set; }
        [JsonPropertyName("signal")] public string? Signal { get; set; }
        [JsonPropertyName("stun")] public string? Stun { get; set; }
    }

    private static Endpoints Resolve()
    {
        string api = DefaultApi;
        string signal = DefaultSignal;
        string stun = DefaultStun;
        bool overridden = false;

        try
        {
            var path = OverrideFilePath;
            if (File.Exists(path))
            {
                var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
                if (!string.IsNullOrWhiteSpace(shape?.Api))
                {
                    api = shape!.Api!.Trim();
                    overridden = true;
                }
                if (!string.IsNullOrWhiteSpace(shape?.Signal))
                {
                    signal = shape!.Signal!.Trim();
                    overridden = true;
                }
                if (!string.IsNullOrWhiteSpace(shape?.Stun))
                {
                    stun = shape!.Stun!.Trim();
                    overridden = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 覆盖文件写坏了就用内置默认：这个文件是运维的逃生口，
            // 不能因为它格式不对就让整个客户端起不来。
            AppLog.Warn("servers.json 读取失败，使用内置地址", ex);
            api = DefaultApi;
            signal = DefaultSignal;
            stun = DefaultStun;
            overridden = false;
        }

        return new Endpoints(TrimSlash(api), TrimSlash(signal), TrimSlash(stun), overridden);
    }

    private static string TrimSlash(string url) => url.TrimEnd('/');

    /// <summary>
    /// 写一份覆盖文件（设置页「恢复默认」时传空字符串）。
    /// 只在用户明确要改时才写，平时磁盘上没有这个文件。
    /// </summary>
    public static void WriteOverride(string? api, string? signal, string? stun = null)
    {
        try
        {
            var path = OverrideFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            if (string.IsNullOrWhiteSpace(api) && string.IsNullOrWhiteSpace(signal)
                && string.IsNullOrWhiteSpace(stun))
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            var json = JsonSerializer.Serialize(
                new FileShape { Api = api, Signal = signal, Stun = stun },
                new JsonSerializerOptions
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                });
            File.WriteAllText(path, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("servers.json 写入失败", ex);
        }
    }
}
