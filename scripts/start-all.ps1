# 纸伐远控一键启动：服务端 + Cloudflare 隧道（可选客户端）
# frpc 由 88 FRP 面板自启动，不在本脚本职责内。
#
# 用法示例：
#   .\start-all.ps1                                   # 构建 Release 并启动服务端 + 隧道
#   .\start-all.ps1 -TunnelToken "eyJhIjoi..."        # 用 Dashboard 隧道 token 启动
#   .\start-all.ps1 -TunnelName paperaxe              # 用本地凭证启动隧道
#   .\start-all.ps1 -Configuration Debug -SkipBuild   # 跳过构建直接跑 Debug 产物
#   .\start-all.ps1 -NoTunnel                         # 只起服务端
#   .\start-all.ps1 -WithClient                       # 同时拉起客户端界面

[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")][string]$Configuration = "Release",
    [string]$TunnelToken = "",
    [string]$TunnelName = "paperaxe",
    [string]$CloudflaredPath = "C:\Program Files (x86)\cloudflared\cloudflared.exe",
    [switch]$SkipBuild,
    [switch]$NoTunnel,
    [switch]$WithClient
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$serverDir = Join-Path $root "src\PaperAxe.Server"
$clientDir = Join-Path $root "src\ZhifaRemote"
$logDir = Join-Path $root "logs"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Write-Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Write-Warn($text) { Write-Host "!!  $text" -ForegroundColor Yellow }
function Test-TcpPort($port) { @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue).Count -gt 0 }
function Test-UdpPort($port) { @(Get-NetUDPEndpoint -LocalPort $port -ErrorAction SilentlyContinue).Count -gt 0 }

$children = @()
try {
    if (-not $SkipBuild) {
        Write-Step "构建服务端（$Configuration）"
        dotnet build (Join-Path $serverDir "PaperAxe.Server.csproj") -c $Configuration --nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "服务端构建失败" }
    }

    # 服务端
    $serverExe = Join-Path $serverDir "bin\$Configuration\net10.0\PaperAxe.Server.exe"
    if (-not (Test-Path $serverExe)) { throw "未找到 $serverExe，请去掉 -SkipBuild 重新构建" }

    if (Test-TcpPort 8080) {
        Write-Warn "8080 已被占用，服务端可能已在运行，跳过启动"
    } else {
        Write-Step "启动服务端"
        $children += Start-Process -FilePath $serverExe -WorkingDirectory $serverDir -PassThru `
            -RedirectStandardOutput (Join-Path $logDir "server.out.log") `
            -RedirectStandardError  (Join-Path $logDir "server.err.log")
    }

    # Cloudflare 隧道
    if (-not $NoTunnel) {
        $running = @(Get-Process cloudflared -ErrorAction SilentlyContinue)
        if ($running.Count -gt 0) {
            Write-Warn "cloudflared 已在运行（PID $($running[0].Id)），跳过启动"
        } elseif (-not (Test-Path $CloudflaredPath)) {
            Write-Warn "未找到 cloudflared：$CloudflaredPath，隧道未启动"
        } else {
            $token = if ($TunnelToken) { $TunnelToken } else { $env:PAPERAXE_TUNNEL_TOKEN }
            $mode = if ($token) { "token 模式" } else { "本地凭证 $TunnelName" }
            $cfArgs = if ($token) { @("tunnel", "run", "--token", $token) } else { @("tunnel", "run", $TunnelName) }
            Write-Step "启动 Cloudflare 隧道（$mode）"
            $children += Start-Process -FilePath $CloudflaredPath -ArgumentList $cfArgs -PassThru `
                -RedirectStandardOutput (Join-Path $logDir "tunnel.out.log") `
                -RedirectStandardError  (Join-Path $logDir "tunnel.err.log")
        }
    }

    # 客户端
    if ($WithClient) {
        if (-not $SkipBuild) {
            Write-Step "构建客户端（$Configuration）"
            dotnet build (Join-Path $clientDir "ZhifaRemote.csproj") -c $Configuration --nologo | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "客户端构建失败" }
        }
        $clientExe = Get-ChildItem (Join-Path $clientDir "bin\$Configuration\net10.0-windows") -Filter *.exe -File `
            -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch '^apphost' } | Select-Object -First 1
        if ($clientExe) {
            Write-Step "启动客户端 $($clientExe.Name)"
            $children += Start-Process -FilePath $clientExe.FullName -PassThru
        } else {
            Write-Warn "未找到客户端产物，跳过"
        }
    }

    # 自检
    Start-Sleep -Seconds 3
    Write-Step "自检"
    try {
        $health = Invoke-RestMethod "http://127.0.0.1:8080/api/health" -TimeoutSec 5
        Write-Host "    服务端 HTTP /api/health : $($health.status)"
    } catch {
        Write-Warn "服务端 HTTP 无响应，详见 logs\server.err.log"
    }
    if (Test-UdpPort 48666) { Write-Host "    UDP 48666（打洞/中继）  : 监听中" } else { Write-Warn "UDP 48666 未监听" }
    Write-Host "    日志目录                : $logDir"

    Write-Host ""
    Write-Host "启动完成。保持本窗口开着；按 Ctrl+C 结束并关闭上述进程。" -ForegroundColor Green
    while ($true) { Start-Sleep -Seconds 3600 }
}
finally {
    foreach ($p in $children) {
        if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
}
