namespace PaperAxe.Server;

/// <summary>服务端运行配置，对应 appsettings.json 的 PaperAxe 节点。</summary>
public sealed class PaperAxeOptions
{
    /// <summary>SQLite 数据库文件路径（相对路径以内容根目录为基准）。</summary>
    public string DatabasePath { get; set; } = "data/paperaxe.db";

    /// <summary>JWT 签名密钥，生产环境务必通过环境变量覆盖。</summary>
    public string TokenSecret { get; set; } = "";

    /// <summary>令牌有效期（天）。</summary>
    public int TokenLifetimeDays { get; set; } = 30;

    /// <summary>UDP 端口：打洞协调与中继共用。</summary>
    public int UdpPort { get; set; } = 48666;

    /// <summary>
    /// 对外公告的公网 UDP 入口主机（IP 或域名）。客户端用它作为打洞与中继的目标地址。
    /// 当 HTTP 走 Cloudflare 等代理时，域名解析会指向代理节点而非本机，必须在此显式指定内网穿透给的 UDP 公网入口；
    /// 留空表示客户端直接使用服务端地址的域名解析结果（适用于服务端本身有公网 IP 的场景）。
    /// </summary>
    public string PublicUdpHost { get; set; } = "";

    /// <summary>对外公告的公网 UDP 端口，0 表示与 <see cref="UdpPort"/> 相同（穿透映射端口不一致时才需要填写）。</summary>
    public int PublicUdpPort { get; set; }

    /// <summary>对外公告的公网地址列表，用于多网卡 / 多出口的打洞地址解析。</summary>
    public string[] PublicEndpoints { get; set; } = Array.Empty<string>();
}
