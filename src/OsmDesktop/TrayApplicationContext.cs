using Microsoft.Win32;
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string AutoStartRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartName = "OSM-Player";

    private readonly AppSettings _settings;
    private readonly PlayerForm _player;
    private readonly LocalApiServer _server;
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _icon;
    private readonly ToolStripMenuItem _autoStartItem;

    public TrayApplicationContext(AppSettings settings, string? smokeMedia, string? smokeReport, BridgeMessage? initialCommand = null)
    {
        _settings = settings;
        _player = new PlayerForm(settings);
        _ = _player.Handle; // Create Win32 handle immediately so UI BeginInvoke works while hidden.

        _server = new LocalApiServer(_player, settings.ListenPort);
        _server.Start();

        _icon = BuildTrayIcon();
        _autoStartItem = new ToolStripMenuItem("开机自动启动")
        {
            Checked = IsAutoStartEnabled(),
            CheckOnClick = true
        };
        _autoStartItem.Click += (_, _) => SetAutoStart(_autoStartItem.Checked);

        var menu = new ContextMenuStrip();
        menu.Items.Add($"OSM 浮窗挂件 (127.0.0.1:{settings.ListenPort})").Enabled = false;
        menu.Items.Add(new ToolStripSeparator());

        var snapItem = new ToolStripMenuItem("重置到右下角");
        snapItem.Click += (_, _) => _player.SnapToBottomRight();
        menu.Items.Add(snapItem);

        var stopItem = new ToolStripMenuItem("停止并隐藏浮窗");
        stopItem.Click += (_, _) => _player.StopAndHide(notifyWeb: true);
        menu.Items.Add(stopItem);

        menu.Items.Add(_autoStartItem);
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
        else if (initialCommand != null && !string.IsNullOrWhiteSpace(initialCommand.Url))
        {
            _player.Play(initialCommand);
        }
    }

    private async Task RunSmokeAsync(string mediaPath, string? reportPath)
    {
        var started = DateTime.UtcNow;
        var fullPath = Path.GetFullPath(mediaPath);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_settings.ListenPort}/") };

        // 1. Verify CORS / PNA preflight + /health endpoint like Chrome does.
        using var preflightReq = new HttpRequestMessage(HttpMethod.Options, "/play");
        preflightReq.Headers.Add("Origin", "https://osm.example.com");
        preflightReq.Headers.Add("Access-Control-Request-Private-Network", "true");
        using var preflightRes = await http.SendAsync(preflightReq);
        var pnaAllowed = preflightRes.Headers.TryGetValues("Access-Control-Allow-Private-Network", out var pnaVals)
            && pnaVals.Contains("true");

        var healthJson = await http.GetStringAsync("/health");
        var healthOk = healthJson.Contains("\"libmpv\"", StringComparison.Ordinal);

        // 2. Trigger playback via HTTP POST /play just like the browser!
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
        bool visible = false, topMost = false, fullscreenWorked = false, returnedMini = false;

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
                _player.SetFullscreen(true);
                await Task.Delay(250);
                fullscreenWorked = _player.IsFullscreen;
                _player.SetFullscreen(false);
                await Task.Delay(250);
                returnedMini = !_player.IsFullscreen && _player.Visible;
                break;
            }
        }

        // 3. Stop via HTTP POST /command.
        using var stopRes = await http.PostAsync("/command",
            new StringContent("{\"type\":\"stop\",\"sessionId\":\"smoke-http-1\"}", System.Text.Encoding.UTF8, "application/json"));
        var stopOk = stopRes.IsSuccessStatusCode && !_player.Visible;

        var report = new
        {
            ok = pnaAllowed && healthOk && playOk && stopOk && maxTime >= 0.6 && videoW > 0 && audioCh > 0 && visible && topMost && fullscreenWorked && returnedMini,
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
            fullscreenWorked,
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
        _server.Dispose();
        _player.Shutdown();
        _player.Dispose();
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
