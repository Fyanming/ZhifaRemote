# 纸伐远程（原 RemoteDesk）

Windows 公网/局域网远程桌面。P2P 打洞直连优先，打洞失败自动降级为密文中继，两端均无需公网 IP。
同账号设备互通；跨账号走「设备码 + 密码」授权。软件显示名为「纸伐远程」，程序与配置沿用历史命名（程序集 `zhifa`，数据目录 `%LOCALAPPDATA%\RemoteDesk`）。

```
build.cmd            一键：还原 → 编译 → 测试
nuget.config         项目级 NuGet 源（清掉机器全局配置，避免 NU1301）
src/RemoteDesk.Core  协议、加密、中继、会话（跨平台，可单测）
src/RemoteDesk.App   WPF 界面（仅 Windows）
tests/               单元测试 + 端到端联调
```

## 编译

```bat
build.cmd
```

产物：`src\RemoteDesk.App\bin\Release\net8.0-windows\zhifa.exe`

需要 **.NET 8 SDK**。只要编译不要测试：

```bat
dotnet build RemoteDesk.sln -c Release
```

## 测试

`tests` 里有两类用例：

| 类型 | 依赖 | 说明 |
| --- | --- | --- |
| 单元测试（107 个） | 无 | 帧编解码、握手、ECDH、设备密钥、建连重试、关键帧路由 |
| 集成测试（4 个） | Node 18+ 和 `relay-auth-server` 源码 | 真拉起服务端，跑完整链路 |

**本机没有服务端源码时，集成测试会自动跳过，不算失败。** 构建输出会是：

```
Passed 107; skipped 4 integration test(s).
Reason: node or relay-auth-server sources are missing on this machine. Not a code problem.
```

想让它们真跑起来，任选一种：

```bat
:: 1. 把 relay-auth-server 放到本仓库同级目录（推荐）
D:\work\relay-auth-server\      ← 有 src\server.js
D:\work\remote-desk\            ← 本仓库

:: 2. 或者用环境变量指过去
set RELAY_SERVER_ROOT=D:\work\relay-auth-server
```

## 服务器地址（内置，不需要用户填）

地址编译进 exe，装完直接登录，界面上没有地址输入框。默认值在
`src/RemoteDesk.App/Services/ServerEndpoints.cs`：

| 常量 | 值 | 用途 |
| --- | --- | --- |
| `DefaultApi` | `https://114.55.178.114:32312` | 账号 + 中继（relay-auth-server），HTTP 与 WebSocket 同端口 |
| `DefaultSignal` | `wss://47.114.87.165:8080/ws` | 打洞信令（udp-hole-punch-server），留空表示不走 P2P |
| `DefaultStun` | `stun:47.114.87.165:3478` | STUN，探测本机公网映射（UDP） |

**换地址不必重新发客户端。** 在用户机器上建一个
`%LOCALAPPDATA%\RemoteDesk\servers.json`：

```json
{
  "api": "https://remote.example.com",
  "signal": "wss://signal.example.com/ws",
  "stun": "stun:signal.example.com:3478"
}
```

只写其中一个也行，另一个仍用内置值。改完重启客户端生效。
删掉这个文件就回到内置地址（设置 → 网络 → 恢复默认 也会删它）。

设置页里仍然可以手改账号服务器地址，那个值存在 `settings.json` 的
`serverOverride` 里，优先级高于内置地址。

### 从 http 换成 https（WSS）

客户端两种都支持，不需要改代码：

1. 服务端配好证书（`TLS_CERT` / `TLS_KEY`，或前面套 Nginx/Cloudflare）
2. `servers.json` 里把 `api` 写成 `https://...`，`signal` 写成 `wss://...`

服务端签发中继票据时会按请求的协议返回 `ws://` 或 `wss://`，客户端跟着走。
自签证书会在首次连接时记录指纹（TOFU），之后指纹变了会告警——正常换证书时
在设置页点「恢复默认」清掉旧指纹即可。

## 常见编译问题

**`NU1301: 本地源"xxx"不存在`**

机器全局 NuGet 配置里挂了一个已经删掉的目录。本仓库的 `nuget.config` 已用 `<clear />` 清空全局源，正常情况下不会碰到；如果仍然报，检查是否设置了环境变量 `NUGET_PACKAGES` 指向不存在的路径。

**`error MSB3021 / 文件被占用`**

上次的 `zhifa.exe` 还在跑或者被调试器挂着，关掉再编。


## 端口映射（v1.2.46 起）

把被控端（主机）本机的某个端口，映射到控制端（客户机）本机的端口，
流量全部走已建立的加密会话（中继 TCP），不需要额外开放公网端口。

### 被控端：允许映射

设置 → 安全 → 「允许他人使用」：

1. 打开「端口映射」开关；
2. 在「允许映射的端口」里填白名单，例如 `3389, 5900, 8080`（逗号/空格分隔）；
3. 白名单为空的拒绝一切映射请求；只允许连被控端自己的 `127.0.0.1`，不能指定其它主机。

> 安全模型：默认关闭、按端口白名单、目标固定 `127.0.0.1`、并发上限 16。
> 关闭开关后，已有连接不断，但新连接立即被拒绝（每个请求都重新读设置）。

### 控制端：建立映射

连接成功后在画面控制中心 → 「端口映射」：

- 填「本机端口 → 被控端端口」，点「添加并启动」；
- 默认只监听 `127.0.0.1`（仅本机可用）；勾选「允许局域网访问」才监听 `0.0.0.0`；
- 规则会保存到 `settings.json`，勾选「连接后自动启动映射」后，下次连接自动生效；
- 关掉面板不会停止转发；断开会话才会释放监听。

示例：被控端允许 `3389`，控制端把 `13389` 映射到 `3389`，然后
`mstsc /v:127.0.0.1:13389` 即可远程桌面。

### 协议（自定义，见 `PortForwardCodec`）

复用会话帧头 `streamId` 作为一条连接的 ID，帧类型 `FrameType.PortForward = 8`，
payload：`op(1B)` + 参数：

| op | 方向 | 内容 |
| --- | --- | --- |
| `Open=1` | 控制端 → 被控端 | `targetPort(2B LE)` |
| `OpenOk=2` | 被控端 → 控制端 | 无 |
| `OpenFail=3` | 被控端 → 控制端 | `reason(1B)` + UTF-8 提示 |
| `Data=4` | 双向 | 原始 TCP 字节 |
| `Close=5` | 双向 | 无 |

## 发布单文件 exe

```bat
dotnet restore src\RemoteDesk.App\RemoteDesk.App.csproj -r win-x64 --configfile .\nuget.config
dotnet publish src\RemoteDesk.App\RemoteDesk.App.csproj -c Release -r win-x64 ^
  --self-contained true -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  --no-restore -o dist\publish
```

产物：`dist\publish\zhifa.exe`（约 64 MB，自带运行时，免安装）。

## 排障探针（可选）

`tools/RDProbe` 是一个无界面探针，复用真实客户端代码，用于现场验收：

```bat
RDProbe.exe full 18080 18000     :: 连接 + 画面/路由 + 端口映射 + 二次连接
RDProbe.exe cursor               :: 光标跟随精度（被控端回报 vs 注入目标）
RDProbe.exe cursor --relay       :: 同上，强制走中继
RDProbe.exe capture              :: 本机采集源自检（DXGI / GDI，需在交互会话里跑）
```

环境变量：`RD_USER` / `RD_PASS`（默认测试账号）、`RD_HOST_NAME`（默认 `DESKTOP-N24G7E3`）。

## 跟手与性能（v1.2.47）

「P2P 延迟很低但鼠标不跟手」通常不是网络问题。v1.2.47 的实测与修复：

- 实测输入→光标回报（LAN P2P）：p50 ≈ 15ms、p90 ≈ 31ms，网络本身不是瓶颈。
- 真正的瓶颈是**控制端 UI 线程在做 JPEG 解码**：2560×1600 的脏块解码 + CopyPixels
  在 UI 线程可达 20–35ms/帧，连续画面时 MouseMove 事件与预测光标都被排队。
  v1.2.47 起解码放到后台串行队列，UI 线程只做 WritePixels。
- 停手校正的 seq 比较用了两端的**不同计数器**，导致查询回包永远被当成旧帧；
  300ms 超时又把精灵挪回上一次回报的旧位置——表现为「停手跳一下」。
  已改为按被控端 `LastCursorSeq` 判定；超时保持预测位置，等下一帧回报。
- 预测保持时间 120ms → 250ms，减少瞄准/微调时的校正抖动。
- 光标采样线程改用 Windows 高精度可等待定时器（1ms），不再受 15.6ms 系统节拍限制。

> 部署注意：升级时先杀掉所有旧进程（包括 `zhifa.exe`、`RemoteDesk*.exe` 这类副本），
> 否则新进程会被单实例互斥挡住，界面上只弹一个「已经在运行」的对话框，旧版本继续跑。
> 用 `taskkill /IM "zhifa.exe" /F` 再启动计划任务。
