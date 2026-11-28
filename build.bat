@echo off
chcp 65001 >nul
setlocal

set "ROOT=%~dp0"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] 未找到 .NET Framework 4.x 编译器: %CSC%
    exit /b 1
)

rem 若本地缺少 WebView2 依赖 DLL，则自动从 NuGet 下载提取
if not exist "%ROOT%Microsoft.Web.WebView2.Core.dll" goto :fetch_deps
if not exist "%ROOT%Microsoft.Web.WebView2.WinForms.dll" goto :fetch_deps
if not exist "%ROOT%WebView2Loader.dll" goto :fetch_deps
goto :build

:fetch_deps
echo [INFO] 正在从 NuGet 自动下载 Microsoft.Web.WebView2 依赖...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference='Stop';" ^
  "[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12;" ^
  "$tmp=Join-Path '%ROOT%' 'nuget_tmp';" ^
  "New-Item -ItemType Directory -Force -Path $tmp | Out-Null;" ^
  "$zip=Join-Path $tmp 'webview2.zip';" ^
  "Invoke-WebRequest -Uri 'https://www.nuget.org/api/v2/package/Microsoft.Web.WebView2/1.0.2903.40' -OutFile $zip -UseBasicParsing;" ^
  "Expand-Archive -Path $zip -DestinationPath (Join-Path $tmp 'ext') -Force;" ^
  "Copy-Item (Join-Path $tmp 'ext\lib\net462\Microsoft.Web.WebView2.Core.dll') '%ROOT%' -Force;" ^
  "Copy-Item (Join-Path $tmp 'ext\lib\net462\Microsoft.Web.WebView2.WinForms.dll') '%ROOT%' -Force;" ^
  "Copy-Item (Join-Path $tmp 'ext\runtimes\win-x64\native\WebView2Loader.dll') '%ROOT%' -Force;" ^
  "Remove-Item $tmp -Recurse -Force"

if %errorlevel% neq 0 (
    echo [ERROR] 下载 WebView2 依赖失败，请检查网络连接。
    exit /b 1
)

:build
if not exist "%ROOT%dist" mkdir "%ROOT%dist"

"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /utf8output ^
  /out:"%ROOT%dist\GeminiUsageTray.exe" ^
  /r:System.dll ^
  /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll ^
  /r:System.Web.Extensions.dll ^
  /r:"%ROOT%Microsoft.Web.WebView2.Core.dll" ^
  /r:"%ROOT%Microsoft.Web.WebView2.WinForms.dll" ^
  /resource:"%ROOT%Microsoft.Web.WebView2.Core.dll",Microsoft.Web.WebView2.Core.dll ^
  /resource:"%ROOT%Microsoft.Web.WebView2.WinForms.dll",Microsoft.Web.WebView2.WinForms.dll ^
  /resource:"%ROOT%WebView2Loader.dll",WebView2Loader.dll ^
  "%ROOT%src\Program.cs"

if %errorlevel% equ 0 (
    echo [OK] Single-file EXE built: %ROOT%dist\GeminiUsageTray.exe
) else (
    echo [ERROR] Build failed with code %errorlevel%
    exit /b %errorlevel%
)
