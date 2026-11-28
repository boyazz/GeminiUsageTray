@echo off
setlocal

set "ROOT=%~dp0"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] .NET Framework 4.x compiler not found: %CSC%
    exit /b 1
)

if not exist "%ROOT%Microsoft.Web.WebView2.Core.dll" goto :fetch_deps
if not exist "%ROOT%Microsoft.Web.WebView2.WinForms.dll" goto :fetch_deps
if not exist "%ROOT%WebView2Loader.dll" goto :fetch_deps
goto :build

:fetch_deps
echo [INFO] Downloading Microsoft.Web.WebView2 from NuGet...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; $tmp=Join-Path '%ROOT%' 'nuget_tmp'; New-Item -ItemType Directory -Force -Path $tmp | Out-Null; $zip=Join-Path $tmp 'webview2.zip'; Invoke-WebRequest -Uri 'https://www.nuget.org/api/v2/package/Microsoft.Web.WebView2/1.0.2903.40' -OutFile $zip -UseBasicParsing; Expand-Archive -Path $zip -DestinationPath (Join-Path $tmp 'ext') -Force; Copy-Item (Join-Path $tmp 'ext\lib\net462\Microsoft.Web.WebView2.Core.dll') '%ROOT%' -Force; Copy-Item (Join-Path $tmp 'ext\lib\net462\Microsoft.Web.WebView2.WinForms.dll') '%ROOT%' -Force; Copy-Item (Join-Path $tmp 'ext\runtimes\win-x64\native\WebView2Loader.dll') '%ROOT%' -Force; Remove-Item $tmp -Recurse -Force"

if %errorlevel% neq 0 (
    echo [ERROR] Failed to download WebView2 dependencies.
    exit /b 1
)

:build
if not exist "%ROOT%dist" mkdir "%ROOT%dist"

set "APP_VER="
for /f "tokens=2 delims==" %%a in ('findstr /C:"const string APP_VERSION" "%ROOT%src\Program.cs"') do (
    for /f "tokens=1 delims=; " %%b in ("%%a") do set "APP_VER=%%~b"
)
if "%APP_VER%"=="" set "APP_VER=v1.0.0"

set "OUT_EXE=%ROOT%dist\GeminiUsageTray-%APP_VER%.exe"

"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /utf8output ^
  /out:"%OUT_EXE%" ^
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
    echo [OK] Single-file EXE built: %OUT_EXE%
) else (
    echo [ERROR] Build failed with code %errorlevel%
    exit /b %errorlevel%
)
