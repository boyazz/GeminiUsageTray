# 更新日志 (Changelog)

本项目遵循 [语义化版本 (Semantic Versioning)](https://semver.org/lang/zh-CN/) 规范。

## [v1.0.0] - 2026-11-28

### 新增
* 首个正式公开版本发布。
* 支持通过系统原生 Edge WebView2 内核加载 Gemini 官方用量页面，登录状态持久化保存在 `%LOCALAPPDATA%\GeminiUsageTray\UserData`。
* 动态绘制高清任务栏托盘数字图标，按剩余额度自动切换绿 / 橙 / 红三色提示。
* 托盘悬停提示与窗口顶部状态栏同步展示**当前窗口余量 + 重置时间**、**每周限额余量 + 重置时间**。
* 支持自定义自动刷新间隔（1 / 3 / 5 / 10 / 30 分钟）、手动立即刷新与单实例防重复启动。
* 支持一键开启/关闭开机自动启动（开机以 `--minimized` 参数静默最小化到托盘）。
* 内嵌 WebView2 托管与原生依赖，打包为单一免安装可执行文件（`GeminiUsageTray.exe`）。
