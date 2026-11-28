# GeminiUsageTray

> Windows 10/11 (x64) | 当前版本：`v1.1.0` | 单文件体积：约 840 KB | 开源协议：MIT

一款轻量级的 Windows 系统托盘工具，用于实时监控并显示 Google Gemini 的剩余使用额度（当前窗口余量 & 每周限额余量）以及对应的重置时间。

---

## 核心特性

* **单文件免安装**：基于 Windows 原生 `.NET Framework` + `Edge WebView2` 编译，无需配置 Python 或其他运行环境，双击即用。
* **托盘数字实时显示**：直接将剩余额度百分比绘制为任务栏托盘图标，并根据余量自动变色：
  * 绿色：`>= 50%`（充足）
  * 橙色：`20% ~ 49%`（注意）
  * 红色：`< 20%`（告急）
* **完整余量与重置时间**：鼠标悬停托盘图标即可查看**当前窗口余量 + 重置时间**、**每周限额余量 + 重置时间**以及最近刷新时间。
* **一次登录，持久在线**：调用系统原生 Edge WebView2 内核加载 Gemini 官方用量页（`gemini.google.com/usage`），登录态仅保存在本机，无需反复登录。
* **灵活控制**：支持自定义自动刷新间隔（1 / 3 / 5 / 10 / 30 分钟）、手动立即刷新、开机静默自启，以及关闭窗口自动最小化到托盘。
* **多平台测速 OTA 在线升级**：支持启动后与后台定时自动检查新版本（也可右键手动检查），发现新版后自动并发测试 GitHub / GitCode / Gitee 节点下载速度，优先使用最快节点下载新版单文件并无缝切换运行。

---

## 快速开始

### 1. 下载运行
前往仓库右侧 **Releases** 页面下载最新版本的 `GeminiUsageTray-v1.1.0.exe`（文件名带版本号，方便区分不同版本），放到任意目录后双击运行即可。

> **系统要求**：Windows 10 / Windows 11（64 位），系统需已安装 Microsoft Edge WebView2 运行时（Windows 10/11 默认已自带）。

### 2. 首次登录与常驻
1. 首次启动会打开监控窗口并跳转到 Gemini 用量页面，请正常登录你的 Google 账号。
2. 页面显示出用量百分比后，点击窗口右上角 **×** 或顶部 **“最小化到托盘”**，程序即转入后台定时静默刷新。
3. 在 Windows 任务栏右下角点击 `^` 展开隐藏图标，将数字图标**直接拖到任务栏可见区域**即可常驻显示。

### 3. 托盘右键菜单
* **打开监控窗口 / 登录**（双击托盘图标同样生效）
* **立即刷新余量**
* **自动刷新间隔**：1 / 3 / 5（默认）/ 10 / 30 分钟
* **开机自动启动**：勾选后自动写入当前用户开机启动项（默认以 `--minimized` 静默启动）
* **检查更新**：手动检查新版本，发现新版后弹出多平台测速与一键下载升级窗口
* **关于**：查看当前版本号
* **退出**

---

## 隐私与安全说明

* 本程序**不包含任何第三方服务器通信、数据统计或遥测代码**。
* 所有登录与页面读取均在本地通过微软官方 Edge WebView2 组件直接访问 Google 官方页面完成。
* 登录缓存与运行时文件仅保存在本机 `%LOCALAPPDATA%\GeminiUsageTray\` 目录下，卸载时删除 `.exe` 及该目录即可彻底清理。

---

## 从源码编译

本项目无需安装 Visual Studio，仅依赖 Windows 系统自带的 `.NET Framework 4.x` 编译器（`csc.exe`）：

```bat
git clone https://github.com/boyazz/GeminiUsageTray.git
cd GeminiUsageTray
build.bat
```

`build.bat` 会在缺少依赖时自动从 NuGet 拉取 `Microsoft.Web.WebView2`，自动读取源码版本号并将所有依赖打包为单文件可执行程序，输出到 `dist\GeminiUsageTray-<版本号>.exe`。

---

## 常见问题

* **Windows SmartScreen 提示“未知发布者”？**
  个人开源工具未购买商业代码签名证书，首次运行可能弹出 SmartScreen 提示，点击 **“更多信息” -> “仍要运行”** 即可；如果不放心，也可直接查看源码并运行 `build.bat` 本地编译。
* **托盘显示 `--` 或长时间无数据？**
  请双击托盘图标检查是否需要重新登录 Google 账号，或确认当前网络环境可以正常访问 Gemini 网页版。
* **Google 页面改版导致无法提取数字怎么办？**
  欢迎提交 Issue 并附上用量页面的文字内容或截图，以便及时适配。

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。

---

## 仓库镜像

* GitHub: `https://github.com/boyazz/GeminiUsageTray`
* Gitee: `https://gitee.com/boyazz/GeminiUsageTray`
* GitCode: `https://gitcode.com/boyazz/GeminiUsageTray`
