# OSM Desktop（Windows 硬解浮窗播放器壳）

基于 **.NET 8 + WebView2 + libmpv (D3D11VA)** 的轻量级 OneStop Media 桌面壳。

## 核心机制

- **主窗口（WebView2）**：直接加载 OSM Web 前台与管理后台，无需重写任何业务页面。
- **关闭「浮窗播放」**：走 OSM 原生 Web 全页播放器与服务端转码兜底（含 EAC3 预检与 3 秒无音频解码自动仅转音频）。
- **启用「浮窗播放」**：通过 `window.osmDesktop` 桥接调用同进程原生 `libmpv` 窗口：
  - 默认 `vo=gpu` + `gpu-api=d3d11` + `hwdec=auto-safe`，本机显卡硬解 HEVC/AV1/HDR 与全音频直出（EAC3/AC3/TrueHD/DTS/ASS/PGS），零服务端转码；
  - 右下角浮窗绑定为主窗口 Owned Window，浏览 OSM 前后台始终浮于页面之上，切换其他软件自动随主窗口退后（支持一键图钉全局置顶）；
  - 双击视频或点击全屏可零断流切换全屏与右下角浮窗。

## 快捷键

- `Ctrl + Shift + L`：切换 OSM 服务器地址
- `F5`：刷新页面 · `F12`：打开开发者工具
- 播放窗内：`Space` 暂停/继续 · `←/→` 快退/快进 10 秒 · `↑/↓` 或滚轮调音量 · `F`/双击 全屏 · `Esc` 退出全屏

## 本地构建

```powershell
dotnet build src\OsmDesktop\OsmDesktop.csproj -c Release
# 打包绿色版（加 -SelfContained 可内置 .NET 运行时）
powershell -File tools\Build.ps1 -SelfContained
```
