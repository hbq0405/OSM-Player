# OSM Player（OneStop Media 浏览器极简硬解浮窗挂件）

仓库地址：<https://github.com/hbq0405/OSM-Player>

专为浏览器端 OneStop Media 打造的 Windows **无主窗、托盘常驻、极简显卡硬解浮窗挂件**（.NET 8 + 原生 `libmpv` / D3D11VA，不含任何浏览窗口）。

## 特性

- **外网 302 直链 + 本机显卡硬解**：支持 HEVC 10bit / AV1 / HDR 色调映射 / EAC3 / AC3 / TrueHD / DTS / ASS / PGS，直接跟随网盘 302 直链（透传标准浏览器 UA），零服务端转码、零服务端上行带宽占用；
- **内网 HTTP + 外网 HTTPS 双通道**：
  - 外网 HTTPS / `localhost`：通过本机 `127.0.0.1:48621` 静默双向同步；
  - 内网纯 HTTP（如 `http://192.168.x.x`）：通过已注册的 `osm-player://` 协议直接唤起，并由挂件直报 `/api/tv/Sessions/Playing` 播放进度；
- **GitHub 自动更新 + 离线手动安装**：
  - 托盘后台静默检查 GitHub Releases 新版本，支持一键下载校验 SHA-256 并自动重启更新；
  - 发布包内置 `mpv-2.dll` 与 .NET 运行时，无法直连 GitHub 的电脑也可手动下载离线包解压即用。

## 快捷键

- `Space` 暂停/继续 · `←/→` 快退/快进 10 秒 · `↑/↓` 或滚轮调音量 · `F` / 双击画面 全屏 · `Esc` 退出全屏
- 双击顶部标题栏：复位到右下角 · 点击「顶」：切换窗口置顶

## 本地构建

```powershell
powershell -File tools\Get-LibMpv.ps1
powershell -File tools\Build.ps1 -SelfContained
```
