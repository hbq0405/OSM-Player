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

## macOS 版

`src/OsmMac` 是 macOS 菜单栏挂件（Swift，无主窗口），与 Windows 版使用同一套桥接协议：

- 本机 `127.0.0.1:48621` 的 `/health`、`/state`、`/play`、`/command`、`/pair`（含 CORS 与 Private Network 预检）；
- `osm-player://play?data=…` 协议唤起与 `/api/tv/Sessions/Playing` 直报进度；
- 服务端中继 `/api/tv/DesktopPlayer/Events`（SSE）与 `/Report`；
- 自动跳过片头/片尾（`skipMode=1`）、外挂字幕、音轨/内嵌字幕序号、播完/上一集/下一集/关闭事件。

播放由内置的官方 mpv（`tools/mpv-macos.lock.json` 锁定版本与 SHA-256）以独立窗口完成，VideoToolbox 硬解，使用 mpv 自带控制条。快捷键在 mpv 默认键位基础上增加：`<` / `>` 上一集/下一集，`Enter` 跳过片头片尾（自动跳片尾倒计时中按 Enter 取消），`q` 或关闭窗口结束播放。画面右键是中文菜单（上一集/下一集、跳过片头片尾、音轨、字幕、倍速、全屏、结束播放），控制条左下角的音轨/字幕按钮点击后弹出轨道列表。

蓝光 ISO 原盘（BDMV）直接播放：边下边播、不落盘、不转码，自动选择正片并带章节；按 `B` 或右键「蓝光原盘」可切换标题（正片分支、花絮），并按盘内语言选择音轨和字幕。不支持 AACS / BD+ 加密盘和 BD-J 交互菜单；DVD 镜像仍由 mpv 直接打开。

暂未移植：弹幕、BIF 进度缩略图、MV 联动音轨、自动更新和品牌浮层。

安装：下载 `OSM-Player-macos-arm64.zip`（Apple 芯片）或 `OSM-Player-macos-x86_64.zip`（Intel），解压后把 `OSM-Player.app` 拖进「应用程序」并打开一次以注册 `osm-player://`。需要 macOS 15 及以上。包只做了 ad-hoc 签名、未公证，首次打开如被拦截，可在「系统设置 → 隐私与安全性」中点「仍要打开」，或执行：

```bash
xattr -dr com.apple.quarantine /Applications/OSM-Player.app
```

本地构建（需要 Xcode 命令行工具）：

```bash
tools/build-mac.sh --arch arm64     # 或 --arch x86_64；产物在 dist/
```
