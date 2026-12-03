using Microsoft.Win32;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string AutoStartRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartName = "OSM-Player";

    private readonly AppSettings _settings;
    private readonly PlayerForm _player;
    private readonly ServerRelayClient _relay;
    private readonly LocalApiServer _server;
    private readonly GitHubUpdater _updater;
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _updateItem;
    private UpdateReleaseInfo? _availableUpdate;
    private bool _updating;

    public TrayApplicationContext(AppSettings settings, string? smokeMedia, string? smokeReport, BridgeMessage? initialCommand = null)
    {
        _settings = settings;
        _player = new PlayerForm(settings);
        _ = _player.Handle; // Create Win32 handle immediately so UI BeginInvoke works while hidden.

        _relay = new ServerRelayClient(settings, _player);
        _server = new LocalApiServer(_player, _relay, settings.ListenPort);
        _server.Start();

        _updater = new GitHubUpdater(settings);
        _icon = BuildTrayIcon();

        _statusItem = new ToolStripMenuItem($"OSM 浮窗挂件 v{GitHubUpdater.CurrentVersion.ToString(3)}") { Enabled = false };
        _relay.StatusChanged += () =>
        {
            if (!_player.IsDisposed && _player.IsHandleCreated)
                _player.BeginInvoke(UpdateTrayStatus);
        };

        _autoStartItem = new ToolStripMenuItem("开机自动启动")
        {
            Checked = IsAutoStartEnabled(),
            CheckOnClick = true
        };
        _autoStartItem.Click += (_, _) => SetAutoStart(_autoStartItem.Checked);

        _updateItem = new ToolStripMenuItem("检查更新 (GitHub)");
        _updateItem.Click += async (_, _) => await OnUpdateMenuClickAsync();

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());

        var snapItem = new ToolStripMenuItem("重置到右下角");
        snapItem.Click += (_, _) => _player.SnapToBottomRight();
        menu.Items.Add(snapItem);

        var stopItem = new ToolStripMenuItem("停止并隐藏浮窗");
        stopItem.Click += (_, _) => _player.StopAndHide(notifyWeb: true);
        menu.Items.Add(stopItem);

        menu.Items.Add(_autoStartItem);
        menu.Items.Add(_updateItem);

        var manualItem = new ToolStripMenuItem("打开发布页（手动下载）");
        manualItem.Click += (_, _) => OpenUrl(_updater.ReleasesPageUrl);
        menu.Items.Add(manualItem);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitThread();
        menu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = $"OSM 浮窗硬解挂件 (127.0.0.1:{settings.ListenPort})",
            ContextMenuStrip = menu,
            Visible = string.IsNullOrWhiteSpace(smokeMedia)
        };
        _trayIcon.DoubleClick += (_, _) =>
        {
            if (_player.Visible) _player.Activate();
        };

        if (!string.IsNullOrWhiteSpace(smokeMedia))
        {
            _ = RunSmokeAsync(smokeMedia, smokeReport);
        }
        else
        {
            _relay.StartSavedServers();
            if (initialCommand != null)
            {
                _relay.MaybePairFromCommand(initialCommand);
                if (initialCommand.Type.Equals("pair", StringComparison.OrdinalIgnoreCase))
                {
                    _trayIcon.ShowBalloonTip(3500, "OSM 浮窗挂件配对成功", "已完成同源信令配对，后续在浏览器播放不再弹出确认框。", ToolTipIcon.Info);
                }
                else if (!string.IsNullOrWhiteSpace(initialCommand.Url))
                {
                    _player.Play(initialCommand);
                }
            }
            UpdateTrayStatus();

            if (settings.AutoCheckUpdates)
                _ = CheckUpdateSilentlyAsync();
        }
    }

    private void UpdateTrayStatus()
    {
        var count = _relay.ConnectedCount;
        var suffix = count > 0 ? $" · 已配对 {count} 站（零弹窗）" : $" · 127.0.0.1:{_settings.ListenPort}";
        _statusItem.Text = $"OSM 浮窗挂件 v{GitHubUpdater.CurrentVersion.ToString(3)}{suffix}";
    }

    private async Task CheckUpdateSilentlyAsync()
    {
        await Task.Delay(3000);
        var release = await _updater.CheckForUpdateAsync();
        if (release == null || _player.IsDisposed) return;
        _availableUpdate = release;
        _player.BeginInvoke(() =>
        {
            _updateItem.Text = $"发现新版本 {release.TagName} · 点击自动更新";
            _trayIcon.ShowBalloonTip(4000, "OSM 浮窗挂件有新版本", $"发现 {release.TagName}，右键托盘图标可一键更新并重启。", ToolTipIcon.Info);
        });
    }

    private async Task OnUpdateMenuClickAsync()
    {
        if (_updating) return;
        _updating = true;
        try
        {
            var release = _availableUpdate;
            if (release == null)
            {
                _updateItem.Text = "正在检查更新…";
                release = await _updater.CheckForUpdateAsync();
                if (release == null)
                {
                    _updateItem.Text = "检查更新 (GitHub)";
                    _trayIcon.ShowBalloonTip(3000, "OSM 浮窗挂件", "当前已是最新版本，或暂时无法连接 GitHub（支持从发布页手动安装）。", ToolTipIcon.Info);
                    return;
                }
                _availableUpdate = release;
            }

            _updateItem.Text = $"正在下载 {release.TagName}…";
            await _updater.DownloadAndApplyUpdateAsync(release);
            ExitThread();
        }
        catch (Exception ex)
        {
            _updateItem.Text = "检查更新 (GitHub)";
            _trayIcon.ShowBalloonTip(4000, "自动更新失败", $"{ex.Message} 可点击「打开发布页」手动更新。", ToolTipIcon.Warning);
        }
        finally
        {
            _updating = false;
        }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async Task RunSmokeAsync(string mediaPath, string? reportPath)
    {
        var started = DateTime.UtcNow;
        var fullPath = Path.GetFullPath(mediaPath);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_settings.ListenPort}/") };

        using var preflightReq = new HttpRequestMessage(HttpMethod.Options, "/play");
        preflightReq.Headers.Add("Origin", "https://osm.example.com");
        preflightReq.Headers.Add("Access-Control-Request-Private-Network", "true");
        using var preflightRes = await http.SendAsync(preflightReq);
        var pnaAllowed = preflightRes.Headers.TryGetValues("Access-Control-Allow-Private-Network", out var pnaVals)
            && pnaVals.Contains("true");

        var healthJson = await http.GetStringAsync("/health");
        var healthOk = healthJson.Contains("\"libmpv\"", StringComparison.Ordinal);

        var playBody = JsonSerializer.Serialize(new BridgeMessage
        {
            Type = "play",
            SessionId = "smoke-http-1",
            ItemId = "smoke-item",
            Title = Path.GetFileName(fullPath),
            Url = fullPath,
            StartTime = 0,
            HasPrev = false,
            HasNext = false
        });
        using var playRes = await http.PostAsync("/play", new StringContent(playBody, System.Text.Encoding.UTF8, "application/json"));
        var playOk = playRes.IsSuccessStatusCode;

        double maxTime = 0;
        string hwdec = "", videoCodec = "", audioCodec = "";
        int videoW = 0, videoH = 0, audioCh = 0;
        bool visible = false, topMost = false, framelessMini = false, trueFullscreenVideo100Pct = false, returnedMini = false;

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
            var stateJson = await http.GetStringAsync("/state?sessionId=smoke-http-1");
            using var doc = JsonDocument.Parse(stateJson);
            var st = doc.RootElement.GetProperty("state");
            maxTime = Math.Max(maxTime, st.GetProperty("currentTime").GetDouble());
            var engine = _player.Engine;
            if (engine != null)
            {
                if (!string.IsNullOrEmpty(engine.HwdecCurrent)) hwdec = engine.HwdecCurrent;
                if (!string.IsNullOrEmpty(engine.VideoCodec)) videoCodec = engine.VideoCodec;
                if (!string.IsNullOrEmpty(engine.AudioCodec)) audioCodec = engine.AudioCodec;
                if (engine.VideoWidth > 0) videoW = engine.VideoWidth;
                if (engine.VideoHeight > 0) videoH = engine.VideoHeight;
                if (engine.AudioChannels > 0) audioCh = engine.AudioChannels;
            }

            if (maxTime >= 0.6 && videoW > 0 && audioCh > 0)
            {
                visible = _player.Visible;
                topMost = _player.TopMost;
                framelessMini = _player.VideoHostBounds.Top == 0 && _player.VideoHostBounds.Left == 0 && _player.VideoHostBounds.Width == _player.ClientSize.Width;

                var scr = Screen.FromControl(_player).Bounds;
                _player.SetFullscreen(true);
                await Task.Delay(300);
                trueFullscreenVideo100Pct = _player.IsFullscreen
                    && _player.Bounds == scr
                    && _player.VideoHostBounds.Width == scr.Width
                    && _player.VideoHostBounds.Height == scr.Height;

                _player.SetFullscreen(false);
                await Task.Delay(250);
                returnedMini = !_player.IsFullscreen && _player.Visible && _player.VideoHostBounds.Top == 0;
                break;
            }
        }

        using var stopRes = await http.PostAsync("/command",
            new StringContent("{\"type\":\"stop\",\"sessionId\":\"smoke-http-1\"}", System.Text.Encoding.UTF8, "application/json"));
        var stopOk = stopRes.IsSuccessStatusCode && !_player.Visible;

        var report = new
        {
            ok = pnaAllowed && healthOk && playOk && stopOk && maxTime >= 0.6 && videoW > 0 && audioCh > 0 && visible && topMost && framelessMini && trueFullscreenVideo100Pct && returnedMini,
            elapsedMs = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            pnaAllowed,
            healthOk,
            playOk,
            stopOk,
            maxTime = Math.Round(maxTime, 3),
            videoCodec,
            audioCodec,
            hwdec,
            videoWidth = videoW,
            videoHeight = videoH,
            audioChannels = audioCh,
            visible,
            topMost,
            framelessMini,
            trueFullscreenVideo100Pct,
            returnedMini
        };

        if (!string.IsNullOrWhiteSpace(reportPath))
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

        Environment.ExitCode = report.ok ? 0 : 1;
        ExitThread();
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, false);
            return key?.GetValue(AutoStartName) != null;
        }
        catch { return false; }
    }

    private static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, true);
            if (key == null) return;
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(AutoStartName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AutoStartName, false);
            }
        }
        catch { }
    }

    private static Icon BuildTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var bg = new SolidBrush(Color.FromArgb(24, 160, 88));
        g.FillEllipse(bg, 2, 2, 28, 28);
        using var fg = new SolidBrush(Color.White);
        g.FillPolygon(fg, new[] { new Point(13, 10), new Point(13, 22), new Point(23, 16) });
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void ExitThreadCore()
    {
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _updater.Dispose();
        _server.Dispose();
        _relay.Dispose();
        _player.Shutdown();
        _player.Dispose();
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
