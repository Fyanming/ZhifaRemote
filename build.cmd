@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"

echo [1/3] 还原依赖（使用项目自带的 nuget.config，忽略机器全局源）
dotnet restore RemoteDesk.sln --configfile "%~dp0nuget.config"
if errorlevel 1 goto failrestore

echo [2/3] 编译
dotnet build RemoteDesk.sln -c Release --no-restore
if errorlevel 1 goto failbuild

echo [3/3] 跑测试
powershell -NoProfile -ExecutionPolicy Bypass -File "tests\RemoteDesk.Core.Tests\Run-Tests.ps1"
if errorlevel 1 goto failtest

echo.
echo 编译通过。产物在 src\RemoteDesk.App\bin\Release\net8.0-windows\
goto end

:failrestore
echo.
echo 还原失败。如果报 NU1301，请检查是否设置了环境变量 NUGET_PACKAGES 指向不存在的目录，
echo 或 %APPDATA%\NuGet\NuGet.Config 里有失效的源。本目录的 nuget.config 已用 clear 清空全局源。
exit /b 1

:failbuild
echo.
echo 编译失败，请看上面的 error 行。
exit /b 1

:failtest
echo.
echo 测试有真失败，请看上面的断言信息。
exit /b 1

:end
endlocal
