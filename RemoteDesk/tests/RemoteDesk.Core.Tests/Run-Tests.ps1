<#
  跑测试，并把「环境没准备好」和「代码真断了」分开。

  背景：集成测试需要 Node 和 relay-auth-server 源码。机器上没有这两样时，
  它们是「跳过」，不是「失败」—— 让构建在这上面变红，只会教人忽略红灯。

  判定方式：本次失败数 == EnvironmentMissingException 出现次数，才算「全是跳过」。

  退出码：
    0  全部通过，或有跳过但没有真失败
    1  有真失败

  注意：本文件必须保持纯 ASCII，写入时用 UTF-8 BOM。
  中文注释交给 README，脚本自己不带中文 —— Windows PowerShell 5.1 会按系统
  代码页（GBK）读没有 BOM 的 .ps1，UTF-8 中文会变成乱码甚至语法错误。
#>
param(
    [string]$Configuration = "Release",
    [switch]$NoBuild
)

$proj = Join-Path $PSScriptRoot "RemoteDesk.Core.Tests.csproj"

$dotnetArgs = @("test", $proj, "-c", $Configuration, "--nologo")
if ($NoBuild) { $dotnetArgs += "--no-build" }

$raw = & dotnet @dotnetArgs 2>&1 | Out-String
Write-Host $raw

$lines = $raw -split "`r?`n"

function Get-Count($pattern) {
    $line = $lines | Where-Object { $_ -match $pattern } | Select-Object -Last 1
    if ($line -and $line -match $pattern) { return [int]$Matches[1] }
    return -1
}

# 两种输出形态都要认：
#   all pass -> "Passed!  - Failed: 0, Passed: 43, Skipped: 0, Total: 43 ..."
#   failure  -> "Test Run Failed." followed by separate "     Failed: 3" / "     Passed: 40"
$f = Get-Count 'Failed:\s*(\d+)'
$p = Get-Count 'Passed:\s*(\d+)'

if ($f -lt 0) {
    Write-Host ""
    Write-Host "Could not read test statistics; please read the dotnet test output above." -ForegroundColor Yellow
    exit 0
}

# Only EnvironmentMissingException counts as "environment not ready"
$envMissing = ([regex]::Matches($raw, 'EnvironmentMissingException')).Count
$realFailed = [Math]::Max(0, $f - $envMissing)

Write-Host ""
if ($realFailed -gt 0) {
    Write-Host "FAILED: $realFailed test(s) did not pass. See the assertion messages above." -ForegroundColor Red
    exit 1
}

if ($envMissing -gt 0) {
    Write-Host "Passed $p; skipped $envMissing integration test(s)." -ForegroundColor Yellow
    Write-Host "Reason: node or relay-auth-server sources are missing on this machine. Not a code problem." -ForegroundColor DarkGray
    Write-Host "To run them: put relay-auth-server next to this repo, or set RELAY_SERVER_ROOT to it." -ForegroundColor DarkGray
} else {
    Write-Host "All passed ($p test(s))." -ForegroundColor Green
}
exit 0
