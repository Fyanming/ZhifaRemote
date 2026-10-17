# 纸伐远程

公网 P2P 远程控制，客户端一体（既是远控端也是被控端），基于 WPF + .NET 10。

![WPF](https://img.shields.io/badge/UI-WPF-blue)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)
![P2P](https://img.shields.io/badge/Network-P2P%20UDP-brightgreen)
![Encryption](https://img.shields.io/badge/Encryption-ECDH%2BAES--GCM-orange)

客户端启动后即作为被控端待命，也可随时远控同账号下的其他设备。连接优先走 UDP 打洞直连，打洞失败时自动降级为服务端密文中继。画面、键鼠、音频与文件传输全部走同一条端到端加密通道，服务端只转发密文、无法解密。

## 架构

```text
┌────────┐   ① 信令 / 登录注册（WebSocket）   ┌──────────────┐
│ 客户端 │ ◀──────────────────────────────▶ │   服务端      │
│ A（远控）│                                  │  · 账号与设备码 │
└───┬────┘                                  │  · 打洞协调    │
    │ ② 优先：UDP 打洞直连（端到端加密）        │  · 密文中继    │
    │ ◀───────────────────────────────▶      └──────────────┘
┌───▼────┐              ③ 兜底：中继转发
│ 客户端 │
│ B（被控）│
└────────┘
```

- **客户端**：WPF 桌面程序，单一界面，无远控端/被控端角色切换。启动即开启被控端服务。
- **服务端**：ASP.NET Core 10，负责账号存储（SQLite）、设备码分配、链接密码校验、UDP 打洞协调与密文中继。

## 核心亮点

- 同一程序同时具备远控端与被控端能力，启动即待命，无需切换模式
- UDP 打洞直连优先，失败自动降级服务端中继，两端均无需公网 IP
- 端到端加密：P-256 ECDH 协商 + HKDF-SHA256 派生双向独立密钥 + AES-256-GCM
- 同账号设备免密码、免设备码直接连接；跨账号连接需对方设置的链接密码
- 实时画面传输，画质与帧率可调
- 远控窗口实时显示延迟，鼠标输入按 60Hz 合并发送
- 双向文件传输，带进度显示
- 提供自包含 .NET 10 单文件程序，目标机器无需安装运行时

## 功能特性

### 远控与被控

- 客户端启动后自动开启被控端服务，登录后即出现在同账号其他设备的列表中
- 设备列表显示在线状态与本机标记，点击「连接」即建立加密通道
- 同账号免密码直连；跨账号由服务端校验链接密码
- 控制模式：转发鼠标键盘；观看模式：只看不操控
- 远控时新建全屏窗口，四周悬浮深色控制条

### 画面与延迟

- 画面支持低 / 中 / 高 / 极致四档画质
- 帧率调节上限 60 FPS
- 画面在后台解码并只渲染最新帧，避免 UI 卡顿
- Ping/Pong 实时测量延迟，50ms 内绿色、150ms 内黄色、更高红色

### 隐私保护

- 开启后被控端显示器持续熄屏，控制端画面不受影响
- 检测到已安装的 IDD 类虚拟显示器驱动时，可配合虚拟屏采集画面
- 断开远控或关闭程序后自动恢复显示器

### 声音传输

- 远控时自动切换虚拟音频输出设备（例如 VB-CABLE），回传被控端系统声音
- 未安装虚拟音频设备时自动降级为直接回传系统默认输出声音，不再静音系统
- 声音传输可在远控设置面板中随时关闭

### 文件传输

- 双向传输，发送端与接收端均显示进度
- 接收时弹出保存位置，分块走 UDP 可靠通道
- 传输文件同样走加密通道

## 快速开始

### 服务端

服务端需要一台可被客户端访问的机器（家用常开主机即可），并配合内网穿透把两个端口暴露到公网：

| 端口 | 协议 | 用途 | 建议方案 |
|---|---|---|---|
| 8080 | HTTP / WebSocket | 登录注册、信令 | Cloudflare Tunnel |
| 48666 | UDP | 打洞协调、中继 | 需支持 UDP 的端口映射（frp 等） |

修改 `src/PaperAxe.Server/appsettings.json`：

```json
{
  "Urls": "http://0.0.0.0:8080",
  "PaperAxe": {
    "UdpPort": 48666,
    "PublicUdpHost": "你的 UDP 公网入口",
    "PublicUdpPort": 48666,
    "TokenSecret": "生产环境请改为随机长字符串"
  }
}
```

一键启动服务端与隧道：

```powershell
# 首次使用先设好隧道 token（Dashboard 管理的隧道）
[Environment]::SetEnvironmentVariable("PAPERAXE_TUNNEL_TOKEN", "<token>", "User")

# 双击或用命令行启动
.\scripts\start-all.ps1
```

### 客户端

源码运行：

```bash
dotnet run --project src/ZhifaRemote
```

或发布自包含单文件程序（目标机器无需安装 .NET）：

```bash
dotnet publish src/ZhifaRemote -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/publish
```

启动后在登录界面填写服务端地址（例如 `https://p2p.example.com`），注册或登录账号即可在设备列表中看到同账号设备。

### 安装包

运行 `scripts/build-installer.ps1` 会先发布自包含 .NET 10 的单文件程序，再用 Inno Setup 生成安装程序到 `dist/`（需要本机已安装 Inno Setup 6）。

## 安全模型

- 连接建立时通过 ECDH 协商会话密钥，HKDF 派生双向独立的 AES-256-GCM 密钥
- 每个方向独立计数器构造 nonce，避免双向共用密钥导致的 nonce 冲突
- 每条消息独立加密，握手失败的连接不会进入会话
- 服务端仅做信令协调与密文转发，无法解密任何画面、输入、音频或文件内容
- 本地账号凭证使用 Windows DPAPI 加密存储，密码使用 PBKDF2-HMAC-SHA256（210,000 次迭代）哈希

## 音频虚拟设备说明

应用无法凭空安装声卡驱动。软件会自动识别系统里的虚拟输出设备（例如 VB-CABLE 的 `CABLE Input`），未安装时主界面提供下载引导。

## 目录结构

```text
src/ZhifaRemote/                 WPF 客户端（一体式远控/被控端）
  Services/Udp/                  LiteNetLib UDP 通道、打洞与中继、端到端加密链路
  Services/Cloud/                信令客户端、账号服务、云协调器
  Services/                      屏幕捕获、音频、输入注入、文件传输
  Themes/                        米白主题与动画资源
src/PaperAxe.Server/             ASP.NET Core 服务端
  Endpoints/                     注册 / 登录 API
  Signaling/                     WebSocket 信令、UDP 打洞协调与中继
installer/                       Inno Setup 安装脚本
scripts/                         一键启动与构建脚本
tests/                           协议、加密、传输与画面流冒烟测试
```

## 最近更新

近期重大更新与 Bug 修复请查看 [CHANGELOG.md](CHANGELOG.md)。
