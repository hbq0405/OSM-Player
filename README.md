# OSM Player（浏览器极简硬解浮窗挂件）

专为浏览器端 OneStop Media 打造的 Windows **无主窗、托盘常驻、极简显卡硬解浮窗挂件**（.NET 8 + 原生 `libmpv` / D3D11VA，**不含任何浏览器套壳**）。

## 使用方式

1. 双击运行 `OSM-Player.exe`（常驻右下角系统托盘，右键可勾选「开机自动启动」）。
2. 照常使用 **Chrome / Edge** 浏览 OSM 前台与后台：
   - **关闭「浮窗播放」**：走 OSM 原生 Web 全页播放器 + 服务端转码兜底；
   - **开启「浮窗播放」**：OSM 网页自动探测本机 `http://127.0.0.1:48621/health`，直接唤起极简右下角 `libmpv` 显卡硬解浮窗（HEVC 10bit / AV1 / HDR / EAC3 / AC3 / TrueHD / DTS / ASS / PGS 全直出，零服务端转码），同时在浏览器里自由逛前台与后台；
   - 若本机未运行挂件（手机、Mac 或未安装的电脑），网页自动静默回落到原 Web 浮窗播放。

## 浮窗快捷键

- `Space` 暂停/继续 · `←/→` 快退/快进 10 秒 · `↑/↓` 或滚轮调音量 · `F` / 双击画面 全屏 · `Esc` 退出全屏
- 双击顶部标题栏：复位回屏幕右下角 · 点击「顶」：切换窗口置顶

## 本地构建

```powershell
dotnet build src\OsmDesktop\OsmDesktop.csproj -c Release
powershell -File tools\Build.ps1 -SelfContained
```
