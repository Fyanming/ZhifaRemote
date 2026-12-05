# RemoteDesk 远程控制系统 —— AI 接班交接文档

> 交接时间：2026-12-04（v1.2.47 交付 + v1.2.48 视频编码原型未完成）
> 当前源码版本：**v1.2.47**（主程序未变；`tools/MFTest` 是 v1.2.48 视频编码原型，尚未并入主程序）
> 当前源码包：`remote-desk-source-v1.2.48-dev.zip`（桌面，含 `tools/MFTest` 原型；待上传团队资产 `remote-desk/`）
> 当前可执行文件：`RemoteDesk-v1.2.47.exe`（桌面，主程序仍是 JPEG 块差分）
> 一句话现状：**v1.2.47 已修三个顽固问题与「P2P 已连但不跟手」；v1.2.48 的视频编解码（H.265/HEVC + 硬件加速）做了一半：AMD 本机跑通 H.264 硬编（MF）+ OpenH264 软解，但被控端 Intel QSV 只收不出、且被控端没有 HEVC 编码器，主程序尚未接入视频通道。下一任请先看 §4.6 的卡点再动手。**

---

## 0. 交接背景（先读这段）

这是一个从零自建的远程控制系统，含**三个自建 Node.js 服务端** + **一个 WPF 客户端**。经过 v1.2.0 → v1.2.45 共 45 轮迭代，功能骨架全部完成，现在卡在几个顽固的体验类 bug 上。用户已经换过很多轮 AI/会话，情绪上希望"这次真的修好"。

给接班的你三条铁律：

1. **不要重新造轮子**。所有功能都已实现，你的任务是"修 bug + 优化"，不是重做。改代码前先读本文第 4、5 节，很多坑已经踩过并修过，别回退。
2. **现场环境是真实 Windows 机器 + 两台自建服务器**，用户会实际安装运行并截图反馈。你无法在沙箱里完美复现 Windows 桌面/虚拟显示驱动/UIPI 行为，**依赖现场日志和截图定位**是常态。
3. **这是"接力赛"**：用户明确说"我要交给下一个 AI 接班"。请把本文当作你的记忆，遇到问题先在这里找答案，改完记得更新版本号、重新打包、按需上传。

---

## 1. 用户的目的（原始需求原文与拆解）

### 1.1 服务端阶段（已完成）
- 用 Node.js 制作 **UDP 打洞远程软件的服务端**（纯信令 + STUN 服务器），写调用说明文档，上传团队资产和团队数据库。
- 公网 IP：`47.114.87.165`，密钥用 openssl rand -hex 生成，`ALLOW_ANONYMOUS=false`。
- 制作**独立的登录注册服务端 + 中继服务端**（纯 API 架构），部署在另一台带宽大的服务器。

### 1.2 客户端阶段（主体完成，bug 修复中）
原文：*"根据之前做的服务端，制作一款远程软件。采用 WPF，同账号情况下可以互相远程，不同账号情况下每个设备可以生成设备码加自定义密码，不同账号可以输入设备码并输入密码进行远程。还有其他拓展功能，如远程观看、远程终端、文件传输。"*

- UI 遵循五套技能规范：Apple 流体界面设计指南、UI 设计系统、苹果界面设计、UI 设计技能库、unslop；并参照网易 UU 远程的界面结构（侧边设备列表、大图预览卡片、底部工具栏、设置页开关与标签页）与动效规范。
- **连接策略**：启用打洞信令 + STUN，优先 P2P+UDP 打洞，不成功则回退中继；同局域网要走 UDP LAN 直连。
- 后续追加：虚拟屏（被控端关屏也能远程看见）、最高 4K 画质、Desktop Duplication API 抓屏、安全选项开关虚拟显示屏、性能面板（HUD）。

### 1.3 用户当前最想要的结果
**鼠标完全跟手、不乱跳；能反复连接不超时；同局域网稳定走 UDP LAN；画面帧率正常（不是 0fps）。**

---

## 2. 软件基础架构

### 2.1 整体拓扑

```
                         ┌──────────────────────────┐
                         │   relay-auth-server       │  账号注册/登录 + WebSocket 中继
                         │   https://114.55.178.114 │  （内网穿透，与用户同内网，部署在带宽大的服务器）
                         │   :32312                  │  HTTP API 与 WS 中继同端口
                         └────────────┬─────────────┘
                                      │ WebSocket 中继（控制帧 / 兜底媒体）
   ┌──────────────┐                   │
   │  控制端 WPF   │◄──────────────────┤
   │ (guest)      │   P2P/握手信令     │
   └──────┬───────┘                   │
          │  UDP 直连 / LAN 直连       │
          │  (打洞成功后媒体走这里)     │
   ┌──────▼───────┐                   │
   │  被控端 WPF   │◄──────────────────┘
   │ (host)       │
   └──────────────┘
          ▲
          │ 信令 / STUN
   ┌──────┴───────────────┐
   │ udp-hole-punch-server │  STUN(RFC5389 手写) + WebSocket 信令 + 房间管理
   │ wss://47.114.87.165  │  信令 8080/tcp，STUN 3478/udp
   │ :8080/ws             │  ★ 带宽 3Mbps（瓶颈在这台，不在中继服务器）
   └──────────────────────┘
```

### 2.2 三台服务端

| 服务端 | 源码包 | 地址 | 技术 | 职责 |
| --- | --- | --- | --- | --- |
| relay-auth-server | `/workspace/relay-auth-server-v1.1.1.zip` | `https://114.55.178.114:32312` | Node.js，纯 API + WS | 账号注册/登录、设备票据、房间中继（WS）、GrantToken 核销 |
| udp-hole-punch-server | 团队资产 `udp-hole-punch-server/`（v1.2.2） | `wss://47.114.87.165:8080/ws`，STUN `47.114.87.165:3478` | Node.js，手写 STUN + WS 信令 | NAT 类型探测、候选交换（offer/answer）、房间管理 |
| 团队数据库 | Supabase | —— | —— | 当初计划上传，因 supabase 连接器未连接被阻塞（可忽略） |

> 地址编译进客户端（`ServerEndpoints.cs`），也支持 `%LOCALAPPDATA%\RemoteDesk\servers.json` 覆盖，无需重编译。

### 2.3 WPF 客户端结构（C# / .NET 8 / WPF，单文件自包含发布）

```
src/
├── RemoteDesk.Core/                 跨平台核心（可单测）
│   ├── Api/            ApiClient / AuthClient / DeviceClient / TokenStore / CertificateTrust
│   ├── Crypto/         ECDH 会话密钥、设备密钥、Base64Url、椭圆点编解码
│   ├── Protocol/       帧头/帧编解码/分片/MediaPacket（FrameType 定义帧类型）
│   ├── Relay/          RelayClient（WS 中继）/ UdpHoleChannel（打洞 UDP）/ LanDiscovery / PunchSignalClient
│   ├── Session/        RemoteSession（会话核心）/ Handshake / ControlCodec（控制帧编解码）
│   ├── Media/          BlockDiffer（4 路 FNV 分块哈希）
│   └── Net/            StunClient
├── RemoteDesk.App/                  WPF 界面（仅 Windows）
│   ├── Media/          ScreenPipeline（采集→分块→JPEG→发送）/ GdiScreenSource / DxgiScreenSource /
│   │                    AutoScreenSource / IScreenSource / InputSink（输入注入）/ 终端/文件编解码
│   ├── Services/       SessionCoordinator（会话编排核心）/ PunchCoordinator（打洞编排）/
│   │                    Settings / ServerEndpoints / FirewallHelper / SystemKeyHook /
│   │                    VirtualDisplayService / FirewallHelper / AppLog
│   ├── Views/          ShellView / LoginView / CodeConnectView / SessionWindow（远控工作区）/ SettingsView
│   ├── Controls/       RemoteCursorLayer（远端光标层）/ Hud / TerminalPanel / FilePanel 等
│   ├── Themes/         Tokens / Light / Dark / Controls / Motion / Materials（UU 风格 UI 系统）
│   └── ViewModels/     ShellViewModel / ObservableObject
tests/RemoteDesk.Core.Tests/          xUnit，90 个测试（含热点兼容、哈希敏感性等）
```

### 2.4 会话与数据流（关键机制）

1. **连接编排**（`SessionCoordinator`）：拿票 → 建 WS 中继 → 握手（12s 超时）→ 交出 `RemoteSession` → 后台 `PunchCoordinator` 打洞。
2. **握手**（`Handshake`）：ECDH 协商会话密钥，双方校验对端签名公钥、GrantToken 核销。
3. **打洞**（`PunchCoordinator`）：
   - 先连信令房间（429 限流时退避重试 3 次，失败就回落中继）；
   - 同局域网走 `LanDiscovery`（UDP 广播发现 + 内网探针，12s 窗口）；
   - 否则公网 STUN 探测 NAT 类型 + 周期性广播 offer/answer 候选打洞；
   - 成功则 `AttachUdpChannel`，媒体与光标帧走 UDP，控制帧仍走中继。
4. **画面管线**（`ScreenPipeline`）：
   - 采集源 `AutoScreenSource`：优先 DXGI Desktop Duplication，失败/虚拟屏区域模式回退 GDI BitBlt；
   - 独立光标线程 1ms 采样；画面循环按帧率抓屏，静止时 60fps"快门"，有输入时压到 8ms；
   - `BlockDiffer` 分块哈希比对，只编码变化块为 JPEG，按 `MaxPacketBytes` 分包，绝不丢块。
5. **输入注入**（被控端 `InputSink`）：控制端归一化坐标（0..65535）→ 被控端 `SetCursorPos` 像素定位（已放弃在虚拟显示驱动上失效的 `MOUSEEVENTF_ABSOLUTE|VIRTUALDESK`）；键盘优先扫描码注入。
6. **光标呈现**（控制端 `RemoteCursorLayer`）：光标不作为画面脏块，而是独立小控制帧（含热点），控制端用 WPF 本机合成绘制，并做**本地预测**（Pointer 一动立即画在指针处）以消除"慢半拍"。

---

## 3. 已完成步骤（版本演进）

| 版本 | 主要工作 |
| --- | --- |
| v1.2.0~v1.2.6 | 项目骨架：WPF UI（UU 风格）、账号登录/设备码、握手加密、中继、基础远控 |
| v1.2.7~v1.2.18 | 在线探测、画面"等待对方画面"问题、日志排查、服务端部署联调 |
| v1.2.19~v1.2.29 | 鼠标/键盘注入修复、"同一通道"改造、光标显示与瞬移、登录比例、上传服务器 |
| v1.2.30~v1.2.35 | 打洞必失败修复、多个鼠标/延迟、局域网 UDP LAN 直连（新增）、虚拟显示器功能 |
| v1.2.36~v1.2.39 | 输入唤醒/响应模式、低权限/UIPI 提示、HostNotice、系统键钩子（Win+D）、管理员计划任务部署 |
| v1.2.40 | 采集源抽象 `IScreenSource` + Desktop Duplication（DXGI）抓屏，GDI 回退 |
| v1.2.41 | 媒体路由切换强制全量重传（花屏自愈）、UDP 单向链路黑洞回落、`IsStableActive` 稳定期 |
| v1.2.42~v1.2.44 | 光标热点协议、防火墙自愈、`SetCursorPos` 替代失效的绝对坐标注入、Detail |
| **v1.2.45** | 光标位置改用"注入目标坐标"（`InputSink.TryGetLastInjectedPosition`）避免 `GetCursorInfo` 滞后导致乱跳；首帧 UDP 稳定期 2.5s 走中继，避免进黑洞等 32 秒 |
| **v1.2.46** | 修复三个现场问题：DXGI `WAIT_TIMEOUT` 常量写错导致静止桌面 0fps；UDP 接收循环被 ICMP 不可达打死 + 两端地址锁定不对称导致 P2P 单向；连接超时未清理/未本地化 + 房间重建退避过慢。新增**端口映射**（本机端口→被控端白名单端口，加密会话转发）。测试 92 个全过，新增 `tools/RDProbe` 无界面验收探针。 |
| **v1.2.47** | 修「P2P 成功仍不跟手」：①画面 JPEG 解码从 UI 线程移到后台串行队列（实测 1920×1200 真实桌面解码+取像素 19.5ms/帧，2560×1600 约 35ms/帧，UI 线程被占满 → 鼠标事件排队）；②停手校正的 seq 比较错用了对端计数器（查询回包永远被当旧帧，300ms 超时又挪回旧位置）→ 改为按被控端 LastCursorSeq 判定、超时保持预测位置；③预测保持 120→250ms；④光标采样改 1ms 高精度定时器；⑤部署侧发现被控端一直跑着 11/30 的旧副本（单实例互斥把新进程挡在“已经在运行”对话框），清理后 v1.2.47 才真正生效。 |
| **v1.2.48-dev** | 视频编码原型（`tools/MFTest`，**未并入主程序**）：Media Foundation H.264 硬编在 AMD 本机 1080p/2.5K 均 20/20 出包，OpenH264 解 19/20；被控端 Intel QSV 只收不出（卡在 D3D11 纹理/2D buffer 输入），且被控端无 HEVC MFT（Broadwell HD 6000），HEVC 全链路暂不可用。 |

> 每轮都遵循：改代码 → `dotnet test`（92 测试全过）→ `dotnet publish`（单文件自包含）→ 打包 `RemoteDesk-vX.exe` 和 `remote-desk-source-vX.zip` → 部署被控端（计划任务 `RD1245` / Highest / session 1）。

---

## 4. 当前问题状态（v1.2.46 已修复；v1.2.47 跟手修复；v1.2.48 视频编码进行中）

> 2026-11-30 19:50 更新：三个问题都已定位到根因并修复。用无界面探针 `tools/RDProbe`
> 在同一局域网的两台真实 Windows 机器上做了端到端验证（P2P 走 `192.168.1.195`、
> 连续两次连接、端口映射回显、光标 12 点跟随）。仍需用户实机确认：真实鼠标操作手感
>（尤其停手/快速甩动）、长时间连接稳定性。

### 4.1 问题 A：鼠标乱跳 —— 已修复（v1.2.46）

根因两条：

1. 被控端的变化判定只看 `GetCursorInfo`：注入驱动/虚拟屏下读回滞后，移动过程中常被判成
   “没变”，光标帧只在每 700ms 的图标兜底时发一次。控制端停手后按最后一帧（旧位置）
   校正 → 看起来就是“跳一下”。
2. 控制端停手校正用的是“最后一帧待处理位置”，不是当前真实位置；UDP 乱序时还会应用更旧的帧。

修复：

- `ScreenPipeline.CursorLoop` 的位置判定与回报统一走 `CursorKeyWithInjection()`：
  注入后 3 秒内以 `InputSink` 的**注入目标坐标**为准（`InputSink` 有效期 800ms→3000ms）。
- `RemoteSession` 光标帧按 seq 单调过滤（丢旧帧）。
- 新增 `ControlCode.CursorQuery = 0x1C`：控制端停手 120ms 时发查询，被控端
  `ForceCursorSync()` 立即回一帧真实位置；控制端收到后才结束预测（300ms 超时兜底）。
- 光标帧改为 **UDP 快路径 + 中继可靠副本双发**（同 seq 去重）：P2P 单向/劣化时不会
  “鼠标消失”，也不会因两条路径的迟到副本来回跳。

验证：`RDProbe cursor` 注入 12 个归一化坐标点，被控端回报位置与注入目标偏差全部 ≤8px；
强制中继（`--relay`）与 P2P 均通过。P2P 路径 UDP 帧计数 >0。

### 4.2 问题 B：二次连接超时 —— 已修复（v1.2.46）

根因三条：

1. `SessionCoordinator.ConnectAsync` 里 `done.Task.WaitAsync(12s)` 抛出的 `TimeoutException`
   没被转换、也没清理，直接冒到 UI 成英文 `The operation has timed out`，且 `_relay/_session`
   泄漏，下一次连接更容易失败。
2. host 房间重建退避 2s 起步，访客紧接着重连时房间还没建好。
3. 服务端 429（见 4.3）让 guest 拿票/连中继反复失败，且没有快速重试。

修复：

- `ConnectAsync` 完整 try/catch：失败必 `CleanupAsync()`；握手超时转换成中文
  `handshake_timeout` 文案（“等待被控端响应超时…”）；`relay_rejected` 自动换新票重试
  最多 4 次（1.2s×n）。
- `_session` 在 `StartAsync` 前赋值，避免事件早到丢失。
- host `HostLoop` 被拒后前 5 次按 600ms 快速重连，之后指数退避（2s→×1.7，上限 30s）；
  `Established` 后画面管线 `Open()` 重试 40 次（1.2s→6s），一次采集失败不再让整场 0fps。
- `RemoteSession.DisposeAsync` 现在会把 `State` 置为 `Closed`，旧画面管线/看门狗随之退出
  （旧版本会话结束后仍有采集循环往已释放的中继发帧）。

验证：`RDProbe full` 连续两次连接 0.24s / 1.5s 成功；多次运行稳定。

### 4.3 问题 C：0fps / 走中继 —— 已修复（v1.2.46）

根因是多个问题叠加：

1. **打洞信令 429 的根因是服务端 ipCount 泄漏**：`ws.js` 的 `handleUpgrade` 只 emit
   `(ws, req, url)`，`signaling.js` 却按 `(ws, req, url)` 取到了 undefined → `ipCount[undefined]++`
   永不释放；未认证连接只进 `clients` 不注册 close 清理；心跳超时的僵尸连接也不减计数。
   已改为显式 `req.socket.remoteAddress`，`close/error` 幂等释放，`#onConnection` 幂等清理，
   `#sweep` 每轮用存活连接重建计数；`MAX_CONN_PER_IP=40`。服务已重启并验证
   `/healthz` 的 `rejectedIpLimit:0`。
2. **DXGI `WAIT_TIMEOUT` 常量写错（本版最关键）**：旧代码用 `0x80070102`（Win32 编码），
   真实 `DXGI_ERROR_WAIT_TIMEOUT = 0x887A0027`。桌面静止时每 60ms 返回一次“正常超时”，
   却被当成采集失败 → 画面循环永远不发帧 → HUD 一直 0fps，动一下窗口又恢复。
   已修正；新增 `LastAcquireHr/ConsecutiveFailures` 诊断；首帧拿不到时用一次 GDI 预填充，
   静止桌面不会首帧全黑；DXGI 连续真实失败 5 次自动切 GDI（被 UU 远程/OBS 抢占等场景）。
3. **UDP 接收循环被 ICMP 不可达打死**：打洞时向无人监听的候选端口发探针是常态，
   Windows 会把 ICMP 端口不可达以 `WSAECONNRESET` 抛给下一次 `ReceiveFrom`；旧代码直接
   退出接收循环 → 之后所有 ACK/媒体都收不到，打洞永久失败。已改为忽略这类 SocketException，
   单包解析异常也只丢该包。
4. **P2P 两端地址锁定不对称**：两端可能各自锁到不同地址族（一方 Tailscale、一方局域网），
   HUD 显示 P2P 已连接但双方都收不到。业务帧现在按“能解密即真实对端”处理，收到即改锁来源
   地址，自愈；`session.MediaPeerEndpoint` 可诊断。
5. **LAN 发现顺序**：`PunchCoordinator.RunAsync` 先启动 LAN 发现（20s 窗口）再走公网信令；
   信令 429 不再把 LAN 拖死。`IsStableActive` 期间媒体仍走中继，首帧不进 UDP 黑洞。

验证：探针同 LAN 走 `192.168.1.195:<port>`（P2P，非 Tailscale），媒体帧 >0；静止桌面
只发脏块，1–2.5fps 属正常（HUD 不是“必须动窗口才有帧”）。

### 4.4 新功能：端口映射（v1.2.46）

- 需求：把被控端指定端口映射到控制端指定端口，协议自定义。
- 实现：
  - 协议：`FrameType.PortForward = 8`，`streamId` 即一条连接；payload
    `Open/OpenOk/OpenFail/Data/Close`（见 `Core/Session/PortForwardCodec.cs`），
    全部在会话加密层内，走中继 TCP（TCP 字节流，可靠性优先）。
  - 被控端：`Services/PortForwarding.cs` 的 `PortForwardHost`，只连 `127.0.0.1`，
    目标端口必须在设置白名单内，默认关闭，并发上限 16；每个 Open 重新读设置。
  - 控制端：`PortForwardClient` 监听本机端口（默认仅 127.0.0.1，可勾选允许局域网），
    连接生命周期跟随会话；规则保存在 `settings.json`，可自动启动。
  - UI：控制中心 →「端口映射」；被控端在 设置 → 安全 → 端口映射 配置白名单。
- 验证：`RDProbe forward 18080 18000`，被控端本机起 TCP 回显服务，控制端发送 32 字节
  收到 `RD-ECHO:...` 回显，双向数据正确。

### 4.5 v1.2.47 追加：P2P 已连、延迟也低，为什么鼠标还是不跟手

用户 v1.2.46 反馈「P2P 直连、打洞成功、局域网打洞成功，但鼠标还是不跟手」。现场与探针数据把问题拆成了五层：

1. **控制端 UI 线程在解码画面**（最大头）。2560×1600 的一帧脏块 `JpegBitmapDecoder` 解码 +
   `CopyPixels` 全部跑在 Dispatcher 上；本机真实桌面 1920×1200 实测 **19.5ms/帧**，
   2560×1600 约 **35ms/帧**。只要画面有变化，UI 线程就被解码占满，鼠标的 `MouseMove`
   与预测光标的 `Reposition` 都排在后面——网络再快也没用。v1.2.47 把解码移到后台串行队列，
   UI 线程只做 `WritePixels`（内存拷贝），并保持包顺序与背压。
2. **停手校正用错了 seq 基准**。`SettlePrediction` 里把「本端已发送 seq」和「收到的被控端光标 seq」
   相比——两个计数器互相独立，查询回包永远被判定为旧帧；300ms 超时后又把精灵挪回**上一次回报**
   （往往是移动前的旧坐标），于是停手就跳。已改为记录查询时刻的 `LastCursorSeq`，只接受更大的
   被控端 seq；超时则保持预测位置，等下一帧（≤700ms 的图标兜底）自然校正。
3. **预测保持 120ms 太短**。瞄准/微调时两次移动之间就会触发一次查询+校正，且回包到达时被控端
   指针还在追赶最后一帧输入。放宽到 **250ms**，连续操作期间完全不打断预测。
4. **光标采样被系统节拍量化**。被控端日志 `iter` 在部分会话里只有 ~64/s（15.6ms/次），
   即使 `timeBeginPeriod(1)` 返回成功；输入→光标回报 p50 因此多出约 8ms。改为 Windows 10 1803+
   的 **高精度可等待定时器**（1ms，实测 1.42ms），失败回退 `Sleep(1)`。
5. **被控端一直在跑旧副本（部署陷阱）**。现场 `C:\RemoteDesk\RemoteDesk-v1.2.46.exe`
   （11/30 20:22 启动）一直活着并持有 `Local\RemoteDesk.SingleInstance` 互斥；
   之后每次 `Start-ScheduledTask RD1245` 启动的新进程都只弹出「RemoteDesk 已经在运行」对话框，
   **在 session 1 上肉眼看不见**，于是所有新版本都没真正跑起来。排查时用
   `Get-CimInstance Win32_Process | ? Name -like 'RemoteDesk*'` 看到两个进程才暴露。
   升级前必须 `taskkill /IM "RemoteDesk*" /F`，再确认只剩一个、日志里是 `启动 v1.2.47`。

同期的环境问题：打洞服务器进程在 12/3 掉线（8080 拒绝连接），已重新拉起并验证
`47.114.87.165:8080` 可连；frpc 每 ~10 秒重启失败是另一条链路（frp 隧道），与本问题无关但值得留意。

验证（RDProbe，`cursor 60`，LAN P2P）：
- 被控端桌面 2560×1600，光标点位 **60/60 命中**，偏差全部 ≤12px；
- 输入→光标回报 **p50 15.4ms、p90 16~31ms**（此前 hairpin P2P 为 31ms p50）；
- `0x1C` 光标查询有回应；连续两次连接 0.2~0.4s 成功。

### 4.6 v1.2.48 进行中：H.264/HEVC 硬件编解码（Media Foundation）——未并入主程序

用户追加需求原文：*“编解码器：H.265 (HEVC), 有硬件加速选项”*，并指定自动回退顺序：
**硬件编码失败 → 软件 HEVC 编码 → 软件 H.264 编码**。

按这个需求调研后，先给出结论（重要，避免下一任重复踩坑）：

**被控端硬件不支持 HEVC。** 被控端是 `i5-5350U` + `Intel HD Graphics 6000`（Broadwell）：
- Media Foundation 只注册了 `Intel® Quick Sync Video H.264 Encoder MFT`（硬件，MFTFlags=4）
  和 `Microsoft H264 Video Encoder MFT`（软件）；
- **没有任何 HEVC 编码/解码 MFT**；Broadwell 这代 GPU 本身不支持 HEVC 硬编；
- 控制端 `AMD Radeon 780M` 有 `AMDh265Encoder`（编码器），但没有枚举到 HEVC 解码 MFT，
  而且编码端在被控端，所以这对机器上 HEVC 全链路跑不通；
- Windows 没有内置软件 HEVC 编码器。带 FFmpeg/libx265（GPL、约 +100MB）在 2C/4T 1.8GHz
  上编 2560×1600 不可能实时，已放弃。

**已跑通的部分（`tools/MFTest`）：**
- 本机（AMD 780M）：D3D11 设备 + `MFCreateDXGIDeviceManager` + `MFT_MESSAGE_SET_D3D_MANAGER`，
  用**系统内存 NV12 样本**喂 `AMDh264Encoder`，1920×1080 与 2560×1600 都是
  **20/20 帧出包**（合成画面约 33KB/帧）；输出是 Annex B（`00 00 00 01` 起始码）。
- 解码：`H264Sharp 1.6.0`（Cisco OpenH264，BSD，约 2MB native）：
  `Decode(byte[], 0, len, true, out state, ref RgbImage(ImageFormat.Bgra, W, H))`
  直接出 BGRA；1080p/2.5K 都解出 **19/20** 帧（第一帧因等 SPS/PPS 返回 false 属正常）。
- 因此 **H.264 硬编（MF）+ OpenH264 软解** 这条路在本机可行，且不引入 FFmpeg/GPL。

**当前卡点（下一个 AI 从这几条继续）：**

1. **被控端 Intel QSV 只收不出（最关键）。** 同一份代码在 QSV MFT 上
   `ProcessInput` 接受了 17/20 帧，`ProcessOutput` 始终 `MF_E_TRANSFORM_NEED_MORE_INPUT`，
   `MESSAGE_COMMAND_DRAIN` 后也是 0 个样本。QSV 很可能要求 **D3D11 纹理输入**
   （或带 pitch 的 2D buffer），不接受 1D 系统内存 buffer。AMD MFT 接受系统内存，
   Intel 不接受——不要用 AMD 的结果推断 Intel。
2. **NV12 纹理上传在这台被控端失败。**
   - NV12 staging texture + `ID3D11DeviceContext.Map`：host 上直接
     `NullReferenceException`（Intel 驱动可能不支持 NV12 staging）；
   - NV12 默认纹理 + `UpdateSubresource`：Vortice 的 `Nullable<Box>`/数组重载在 AMD 上
     **AccessViolation**，不能用。
   - 下一步优先试 `MFCreate2DMediaBuffer(W, H, 'NV12')` + `IMF2DBuffer::Lock2D`
     （pitch 对齐的 2D buffer，QSV 常接受）；不行再用 **D3D11 VideoProcessor**
     把 BGRA staging 纹理转成 NV12 渲染目标纹理，再 `MFCreateDXGISurfaceBuffer` 包成样本。
3. **异步 MFT 事件循环必须非阻塞。** `GetEvent(0)` 会永久卡死（原型就卡过）；
   用 `GetEvent(1)`（`MF_EVENT_FLAG_NO_WAIT`）+ 1ms sleep 轮询；编码器要
   `MESSAGE_COMMAND_DRAIN` 才能拿到尾部样本（否则 20 帧只出前 3 个）。
4. **HEVC 缺口。** 当前被控端没有 HEVC encoder/decoder MFT；如果未来换支持 HEVC 的
   GPU，可复用同一套 MF 代码（把 subtype 换成 `VideoFormatGuids.Hevc`），但控制端也必须
   有 HEVC 解码（MF MFT 或额外软件解码器），否则握手必须回退 H.264。
   不要把“软件 HEVC”写进自动回退链——Windows 上不存在可用的软件 HEVC 编码器。
5. **尚未写进主程序。** 协议（视频帧分片/重组/关键帧请求）、`RemoteSession` 视频发送、
   `ScreenPipeline` 视频模式、`SessionWindow` 视频解码渲染、设置页（编码器/硬件加速）、
   前后端能力协商都还没做。**不要以为改一个 subtype 就能用。**

**原型复现：**

```bat
cd tools\MFTest
dotnet restore MFTest.csproj --configfile ..\..\nuget.config
dotnet build MFTest.csproj -c Release --no-restore
bin\Release\net8.0-windows\win-x64\MFTest.exe 1920 1080
bin\Release\net8.0-windows\win-x64\MFTest.exe 2560 1600
```

被控端测试：`rdupload.py relay dist\mftest.zip /C:/RemoteDesk/mftest.zip`，解压后用
**session 1 的 laofei 计划任务**运行（session 0 创建 D3D11 设备会失败）。本次用完已清理：
计划任务 `MFHostProbe` 已注销、`C:\RemoteDesk\mftest` 与 `mftest.zip` 已删除，被控端只剩
v1.2.47 的 `RemoteDesk.exe`（PID 19288）。

**依赖与许可：**
- `Vortice.MediaFoundation` / `Vortice.Direct3D11` 3.8.3（MIT）
- `H264Sharp` 1.6.0（Cisco OpenH264，BSD；native `openh264-2.4.1-win64.dll` 约 1MB）
- 没有引入 FFmpeg / GPL。

## 5. 历史问题与修复（避免回退，按主题）

| # | 问题 | 根因 | 修复（在哪个文件） |
| --- | --- | --- | --- |
| 1 | 鼠标移出控制界面再移回无法操控、重开仍无效 | 焦点/输入状态残留 | 会话重建全新管线、注入后唤醒画面、残留按键清理 |
| 2 | UDP+P2P 打洞成功但鼠标延迟不跟手 | 光标画在画面脏块里、帧率拖累 | 光标独立控制帧 + WPF 本机合成 + 本地预测（`RemoteCursorLayer`） |
| 3 | 一直"正在等待对方画面" | 首帧进 UDP 黑洞需等 32s；采集/编码异常被吞 | UDP 2.5s `IsStableActive` 稳定期走中继；单帧异常继续；定时器精度但降级不致命 |
| 4 | 操控不跟鼠标（反馈慢半拍） | 输入后要等下一帧 | `WakeForInput`（8ms 响应模式）、离散事件强制出帧 |
| 5 | 同局域网不走 UDP LAN | 打洞必失败、host 先做 14s LAN 发现才建房 | 信令先于 LAN 发现；LAN UDP 广播发现 + 双向探针（`TryLanAsync`） |
| 6 | 对称 NAT 打洞失败 | 端口预测缺失 | `UdpHoleChannel` 按对端 NAT 类型启用端口预测 |
| 7 | 鼠标乱跳 / 远端不动 | `MOUSEEVENTF_ABSOLUTE\|VIRTUALDESK` 在虚拟显示驱动失效，钉右下角 | 改用 `SetCursorPos`（`InputSink.MoveAbsolute`） |
| 8 | 键盘无法输入 / Win+D 切到控制端桌面 | UIPI 拦截、系统热键未拦 | 管理员计划任务部署；`SystemKeyHook` 低级键盘钩子拦 Win+D/Alt+Tab/Ctrl+Esc |
| 9 | 普通权限实例抢占管理员实例 | 用户双击裸 exe 起普通进程 | 部署最高权限计划任务 `RD1245`，桌面快捷方式"启动远程控制(管理员).cmd" |
| 10 | UIPI 静默失败无从诊断 | SendInput 被拦截仍返回 1 | `InputSink.BlockReason` + `HostNotice` 协议（原因码：ForegroundElevated/SecureDesktop/HostNotElevated） |
| 11 | 拖拽卡死 / 按键粘住 | Down 晚于 Up 到达、进程被强杀 | `ReconcileButtons` 位掩码纠偏 + `RecoverRealState` 问系统 + `ReleaseAll` |
| 12 | 4K 画质缺失 | 档位的最高档未定义 | `QualityProfile` 新增 Q3"超清 4K"（64px 块/95 JPEG/60fps） |
| 13 | 虚拟屏关屏黑屏 | 物理屏关闭后采集依赖物理输出 | `VirtualDisplayService` + `BuildPipeline` 锁定虚拟屏矩形；隐私屏先设主屏再关屏 |
| 14 | 花屏（路由切换丢块） | 差分基准与控制端画布脱节 | `RequestKeyframe` 全量重传；分包不丢块 |
| 15 | 定时器精度导致 60fps 实际 30fps | 默认 15.6ms 粒度 | `timeBeginPeriod(1)`，但增强失败必须降级（曾因漏 EntryPoint 导致整个会话起不来） |
| 16 | 静止桌面 0fps、动窗口才恢复 | DXGI WAIT_TIMEOUT 常量写成 Win32 的 0x80070102 | 改成 0x887A0027；首帧 GDI 预填充；连续失败回退 GDI（`DxgiScreenSource`） |
| 17 | 打洞永远失败、日志无接收记录 | ICMP 端口不可达以 WSAECONNRESET 砸死 UDP 接收循环 | `ReceiveLoopAsync` 忽略这类 SocketException 继续收（`UdpHoleChannel`） |
| 18 | P2P 已连接但 0fps/光标不动 | 两端锁定不同地址族，业务帧被来源地址过滤 | 业务帧收到即改锁，自愈（`UdpHoleChannel`） |
| 19 | 二次连接报英文 timeout 且越连越差 | `WaitAsync` 异常未转化/未清理，会话残留 | try/catch + Cleanup + 中文文案 + 快速重试（`SessionCoordinator`） |
| 20 | 打洞信令 429、同 IP 永远被限流 | 服务端 ipCount 泄漏（url=undefined）+ 僵尸连接不释放 | 显式取 remoteAddress、幂等释放、`#sweep` 重建计数（`signaling.js`） |
| 21 | P2P 延迟低但鼠标不跟手 | 控制端 UI 线程解码 2560×1600 JPEG（19.5~35ms/帧），MouseMove 被排队 | 解码移到后台串行队列，UI 只 WritePixels（`SessionWindow`） |
| 22 | 停手后光标跳回旧位置 | 同步查询的 seq 比较用了本端发送 seq vs 对端光标 seq（两个计数器） | 记录查询时 `LastCursorSeq`；超时保持预测位置（`SessionWindow`） |
| 23 | 升级后行为没变化 | 旧副本持有单实例互斥，新进程只弹看不见的“已经在运行”框 | 部署前 `taskkill /IM "RemoteDesk*" /F`；日志确认 `启动 v1.2.47` |
| 24 | 输入反馈被量化到 15.6ms | `Sleep(1)` 在部分会话仍按系统节拍返回 | 高精度可等待定时器 1ms（`ScreenPipeline`） |
| 25 | 被控端 QSV H.264 只收不出 | QSV 不接受 1D 系统内存 NV12 buffer，需要 D3D11 纹理/2D buffer | 待修：`MFCreate2DMediaBuffer`+`IMF2DBuffer` 或 VideoProcessor（`tools/MFTest`） |
| 26 | NV12 纹理上传失败 | NV12 staging `Map` 在 Intel 上空引用；`UpdateSubresource` 在 Vortice 上 AV | 待修：改用 2D buffer 或 BGRA→NV12 VideoProcessor |
| 27 | 异步 MFT 卡死/只出前几帧 | `GetEvent(0)` 永久阻塞；未 Drain | `GetEvent(1)` 轮询 + `MESSAGE_COMMAND_DRAIN` |
| 28 | HEVC 全链路不可用 | 被控端无 HEVC MFT（Broadwell），控制端也没有 HEVC 解码 MFT | 只能换硬件；当前自动回退 H.264 |
| 29 | OpenH264 首帧返回 false | 首帧只有 SPS/PPS，解码器还在等图像数据 | 正常现象，继续喂后续样本即可 |
| 30 | FFmpeg/软件 HEVC 方案 | GPL、+100MB、2C/4T 2.5K 不能实时 | 已否决，保持 Media Foundation |

---

## 6. 关键文件地图（排障时按图索骥）

| 你关心的问题 | 首先读这些文件 |
| --- | --- |
| 鼠标乱跳 / 光标 | `Controls/RemoteCursorLayer.cs`、`Views/SessionWindow.xaml.cs`(PredictCursor/_predictSettle)、`Media/ScreenPipeline.cs`(CursorLoop/SendCursorMessage)、`Media/InputSink.cs`(MoveAbsolute/TryGetLastInjectedPosition) |
| 连接超时 / 握手失败 | `Services/SessionCoordinator.cs`(ConnectAsync/CleanupAsync)、`Core/Session/RemoteSession.cs`、`Core/Relay/RelayClient.cs`、`Core/Api/ApiClient.cs` |
| 0fps / 打洞 / LAN | `Services/PunchCoordinator.cs`、`Core/Relay/UdpHoleChannel.cs`、`Core/Relay/LanDiscovery.cs`、`Media/ScreenPipeline.cs`(LoopAsync)、`Media/AutoScreenSource.cs`、`Media/DxgiScreenSource.cs` |
| 权限 / 键盘 / 热键 | `Media/InputSink.cs`(BlockReason/IsElevated)、`Services/SystemKeyHook.cs`、`Core/Session/ControlCodec.cs`(HostNotice) |
| UI / 设置 | `Views/SettingsView.xaml(.cs)`、`Services/Settings.cs`、`Themes/*`、`Views/ShellView.xaml` |
| 端口映射 | `Core/Session/PortForwardCodec.cs`、`Services/PortForwarding.cs`（Host/Client）、`Views/PortForwardWindow.xaml(.cs)`、`Views/SessionWindow.xaml.cs`(OnMenuPortForwardClick) |
| 现场验收探针 | `tools/RDProbe`（connect / full / cursor / capture / forward） |
| 视频编码原型 | `tools/MFTest`（Media Foundation 硬编 + H264Sharp/OpenH264 解码；独立控制台，不进主程序） |
| 反射/API 小工具 | `tools/Reflect`（打印 Vortice D3D11 重载，排 API 签名用） |
| 服务端 | `relay-auth-server-v1.1.1.zip`、`udp-hole-punch-server-v1.2.2`（团队资产） |

---

## 7. 部署与环境信息

- **被控端**：Windows 机器，管理员权限计划任务 `RD1245`（Highest，session 1），桌面快捷方式"启动远程控制(管理员).cmd"。
- **控制端**：Windows 机器，用户实际安装 v1.2.47 并截图反馈。
- **服务器地址**（内置于 `ServerEndpoints.cs`）：
  - 账号+中继：`https://114.55.178.114:32312`（内网穿透，与用户同内网，**部署在带宽大的服务器**，中继带宽不是瓶颈）
  - 打洞信令：`wss://47.114.87.165:8080/ws`（**带宽 3Mbps——这是整条链路的带宽瓶颈**）
  - STUN：`stun:47.114.87.165:3478`
- **两台服务器 SSH（完整，来自历史对话）**：

  | 服务器 | SSH 地址 | 用户名 | 密码 | 带宽 |
  | --- | --- | --- | --- | --- |
  | 账号+中继服务器 | `114.55.178.114:22266` | `root` | `luoboya666` | 大（内网穿透机） |
  | 打洞服务器（STUN+信令） | `47.114.87.165:22` | `admin` | `Fym123456` | **3Mbps（瓶颈）** |

- **测试账号**：`laofei` / `fym123456`（历史提供）。
- **frp**：中继服务器 `C:\Program Files\FRP`（中继服务器用内网穿透，与用户在同一内网）。
- **被控端硬件（v1.2.48 调研）**：`i5-5350U`（2C/4T，1.8GHz）+ `Intel HD Graphics 6000`；
  Media Foundation 有 QSV H.264 硬编/微软 H.264 软编，**没有 HEVC**。控制端是 `AMD Radeon 780M`。
- **视频原型测试残留**：计划任务 `MFHostProbe` 已注销，`C:\RemoteDesk\mftest*` 已清理；
  被控端只保留 v1.2.47 的 `RemoteDesk.exe`（PID 19288，管理员权限）。
- **SSH 操作脚本**：源码包 `tools/ssh/` 下有 `rdssh.py`（执行命令）、`rdupload.py`（SFTP 上传）、`rdcopy.py`（SFTP 下载）；脚本里硬编码了上面两台服务器的凭据，需 `pip install paramiko`。
- **安全提醒**：以上凭据与 `tools/ssh/*.py` 里的明文密码已按用户要求在交接文档/源码包中完整写明，仅限团队内部交接使用；后续如对外分享请先脱敏或轮换密码。

---

## 8. 构建 / 测试 / 打包命令

```bat
:: 在 remote-desk 目录
build.cmd                                     :: 还原 → 编译 → 测试（一条龙）
dotnet build RemoteDesk.sln -c Release        :: 只编译
dotnet test tests\RemoteDesk.Core.Tests -c Release --no-build  :: 跑单测（当前 92 个，应全过）

:: 发布单文件自包含 exe（RID 资产需要单独 restore 一次，否则离线源会报 NU1301）
dotnet restore src\RemoteDesk.App\RemoteDesk.App.csproj -r win-x64 --configfile .\nuget.config
dotnet publish src/RemoteDesk.App/RemoteDesk.App.csproj -c Release -r win-x64 ^
  --self-contained true -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  --no-restore -o dist/publish-XXXX
```

- `nuget.config` 用项目级 NuGet 源（清掉机器全局配置避免 NU1301）。用户机器曾因本地源
  `D:\组件\NuGetPackages` 不存在报 NU1301；v1.2.48 已在 `nuget.config` 里加
  `<fallbackPackageFolders><clear /></fallbackPackageFolders>`，否则即使 `<clear/>` 了
  packageSources，全局 fallback 目录仍会让 restore 报 NU1301。
- 视频原型（`tools/MFTest`）额外依赖 Vortice.MediaFoundation / Vortice.Direct3D11 3.8.3 和 H264Sharp 1.6.0；
  `dotnet restore tools\MFTest\MFTest.csproj --configfile .\nuget.config` 后 build，
  再用 `MFTest.exe <宽> <高>` 运行。
- 每次改动：升版本号（`AppLog.cs` + `Directory.Build.props` **两处**）→ 重新打包 → 部署被控端。

---

### v1.2.47 校验和

```
RemoteDesk.exe  SHA256 7B9731A7244F54FB001CF46D2FCF6E30F4B66C7DB7687DEBAD2DA43BAD3F8E07
```

文件大小 66,785,972 字节。

### v1.2.48-dev 源码包校验和

```
remote-desk-source-v1.2.48-dev.zip  SHA256 8AF00809D77ACB60BB8D632C7D803D8C78960AA887C98D11DA7E1AEDC0345088
```

文件大小 433,918 字节（含 `tools/MFTest`、`tools/Reflect`、`tools/RDProbe`、`tools/ssh`）。

## 9. 给接班 AI 的行动建议（下一步优先做什么）

**A. 先把 v1.2.47 的跟手验收做完（不要跳过）：** 让用户用 `RemoteDesk-v1.2.47.exe` 实测；
确认两端都只有一个进程、日志是 `启动 v1.2.47`；用 `RDProbe cursor 60` 对比输入→光标
p50/p90（LAN 5~20ms、hairpin 30ms 左右）。若仍慢，先降画质档位（2560×1600 Q3 很吃 CPU）。

**B. 视频编码（v1.2.48）按这个顺序推进：**

1. **解决 QSV 输入格式**（当前唯一硬卡点）。在 `tools/MFTest` 里试
   `MFCreate2DMediaBuffer(W,H,'NV12')` + `IMF2DBuffer::Lock2D`，把 NV12 写进带 pitch 的
   2D buffer 喂 `Intel QSV H.264 Encoder MFT`；如果仍不出包，改用
   `ID3D11VideoProcessor`（BGRA staging 纹理 → NV12 RenderTarget 纹理）再
   `MFCreateDXGISurfaceBuffer`。**先在 host 上看到 `samples>0` 再继续。**
2. **主程序接入 H.264：**
   - 新增 `Media/MfH264Encoder`（设备管理 + 系统内存/2D buffer + 非阻塞事件循环 + Drain）；
   - 新增 `FrameType.Video`（codec/关键帧/帧号/分片）与 Core 侧 `VideoFrameAssembler`；
   - `ScreenPipeline` 增加视频模式（BGRA→NV12、目标 fps、静止跳帧、按需 IDR）；
   - `SessionWindow` 用 `H264Sharp.H264Decoder` 解成 BGRA 写 `WriteableBitmap`；
   - 设置页加“编解码器 Auto/JPEG/H264/HEVC + 硬件加速”开关；
   - 握手加能力位（H264 必有；HEVC 仅当两端都有解码/编码 MFT）。
3. **HEVC 只在有硬件的机器上启用**：当前这对机器永远走 H.264；不要在自动链里放软件 HEVC。
   HEVC 不可用时自动回退 H.264，再失败回 JPEG。
4. **低延迟设置**：`CODECAPI_AVLowLatencyMode`、无 B 帧、CBR、1s GOP、按需关键帧；
   解码端丢旧帧，不要无限排队。
5. **验证**：`tools/MFTest` 扩成 `encode + OpenH264 decode + 帧率/延迟统计`；
   主程序加 `RDProbe video`（连接后报告编码器名、fps、码率、解码错误、端到端延迟）。

**C. 每次发版：** `taskkill /IM "RemoteDesk*" /F` → 两处版本号（`AppLog.cs` +
`Directory.Build.props`）→ 还原/编译/92 个测试 → 单文件发布 → 部署被控端 →
看五样（进程/日志/权限/防火墙/房间）→ 更新本文 §3/§4.6。

## 10. 团队协作资产索引

| 资产 | 位置 |
| --- | --- |
| 客户端源码 v1.2.47 | 桌面 `remote-desk-source-v1.2.47.zip`（上一版，JPEG 块差分） |
| 客户端源码 v1.2.48-dev | 桌面 `remote-desk-source-v1.2.48-dev.zip`（含 `tools/MFTest` 视频编码原型与 `tools/ssh` 服务器脚本，SHA256 见 §8） |
| 客户端 exe v1.2.47 | 桌面 `RemoteDesk-v1.2.47.exe`（SHA256 见第 8 节末尾） |
| 打洞服务端源码 + 文档 + SQL | 团队资产 `udp-hole-punch-server/` |
| 私钥和证书包 | 历史对话中上传（团队资产） |
| 两个服务端备份 | `/workspace/relay-auth-server-v1.1.1.zip`、`udp-hole-punch-server-v1.2.2.zip` |
| 客户端 exe/源码包（多版本） | 桌面 `RemoteDesk-v1.2.4x.exe` 及对应 source zip |
| 本交接文档 | `/workspace/RemoteDesk-交接文档-给下一个AI.md`（同时上传团队资产） |

---

> 最后的话：这套系统能走到 v1.2.47，并已经把 v1.2.48 的视频编码卡点摸清，说明前面每一轮 AI 都在真实环境里趟出了路。
> 三个问题最后都不是“玄学”，而是具体可复现的工程错误：一个常量、一个 ICMP 错误码、
> 一次未清理的超时、一个服务端计数器。遇到新问题时，先把“现象”拆成“哪条链路/哪个线程/
> 哪个计数没有更新”，再用 `RDProbe` 和日志验证，比猜有效得多。**祝你好运，接班的 AI。**



