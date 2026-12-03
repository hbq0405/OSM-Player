using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace OsmDesktop;

internal sealed class MainForm : Form
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly AppSettings _settings;
    private readonly string? _overrideUrl;
    private readonly string? _smokeMediaPath;
    private readonly string? _smokeReportPath;
    private readonly WebView2 _webView;
    private readonly PlayerForm _playerForm;
    private bool _webReady;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public MainForm(AppSettings settings, string? overrideUrl, string? smokeMediaPath, string? smokeReportPath)
    {
        _settings = settings;
        _overrideUrl = overrideUrl;
        _smokeMediaPath = smokeMediaPath;
        _smokeReportPath = smokeReportPath;

        Text = "OneStop Media";
        BackColor = Color.FromArgb(16, 19, 18);
        KeyPreview = true;
        MinimumSize = new Size(880, 600);

        if (settings.WindowX >= 0 && settings.WindowY >= 0)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = ClampToScreen(new Rectangle(settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight));
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(settings.WindowWidth, settings.WindowHeight);
        }

        if (settings.WindowMaximized)
            WindowState = FormWindowState.Maximized;

        Program.Trace("MainForm ctor: creating WebView2");
        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(16, 19, 18)
        };
        Controls.Add(_webView);

        Program.Trace("MainForm ctor: creating PlayerForm");
        _playerForm = new PlayerForm(this, _settings);
        Program.Trace("MainForm ctor: done");
        _playerForm.StatePosted += PostToWeb;
        _playerForm.ActionRequested += (action, sessionId) =>
            PostToWeb(new { type = action, sessionId });

        Load += async (_, _) =>
        {
            Program.Trace("MainForm.Load start");
            await InitializeAsync();
        };
        FormClosing += OnClosing;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var dark = 1;
            DwmSetWindowAttribute(Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        }
        catch { }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Control && e.Shift && e.KeyCode == Keys.L)
        {
            e.Handled = true;
            ShowServerPicker();
        }
        else if (e.KeyCode == Keys.F5 && _webReady)
        {
            e.Handled = true;
            _webView.CoreWebView2.Reload();
        }
        else if (e.KeyCode == Keys.F12 && _webReady)
        {
            e.Handled = true;
            _webView.CoreWebView2.OpenDevToolsWindow();
        }
    }

    private async Task InitializeAsync()
    {
        if (!string.IsNullOrWhiteSpace(_smokeMediaPath))
        {
            await RunSmokeVerificationAsync(_smokeMediaPath);
            return;
        }

        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OSM-Desktop",
                "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = true;

            core.ServerCertificateErrorDetected += (_, args) =>
            {
                if (_settings.AllowInsecureTls)
                    args.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            };

            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
                    core.Navigate(uri.ToString());
            };

            core.WebMessageReceived += OnWebMessageReceived;

            await core.AddScriptToExecuteOnDocumentCreatedAsync(DesktopBridgeScript);
            _webReady = true;

            var targetUrl = AppSettings.NormalizeUrl(_overrideUrl);
            if (string.IsNullOrEmpty(targetUrl))
                targetUrl = AppSettings.NormalizeUrl(_settings.ServerUrl);

            if (!string.IsNullOrEmpty(targetUrl))
                core.Navigate(targetUrl);
            else
                ShowServerPicker();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"WebView2 初始化失败：{ex.Message}", "OSM Desktop", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var message = JsonSerializer.Deserialize<BridgeMessage>(e.WebMessageAsJson, JsonOptions);
            if (message == null || string.IsNullOrWhiteSpace(message.Type)) return;

            switch (message.Type)
            {
                case "configureServer":
                    var normalized = AppSettings.NormalizeUrl(message.ServerUrl);
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        _settings.ServerUrl = normalized;
                        _settings.Save();
                        _webView.CoreWebView2.Navigate(normalized);
                    }
                    break;

                case "openServerPicker":
                    ShowServerPicker();
                    break;

                case "play":
                    if (!string.IsNullOrWhiteSpace(message.Url))
                        _playerForm.Play(message);
                    break;

                case "pause":
                case "seek":
                case "volume":
                case "rate":
                case "fullscreen":
                case "stop":
                case "metadata":
                    _playerForm.UpdateControls(message);
                    break;
            }
        }
        catch
        {
            // Ignore malformed bridge payloads.
        }
    }

    private void PostToWeb(object payload)
    {
        if (!_webReady || IsDisposed || _webView.IsDisposed) return;
        try
        {
            var json = JsonSerializer.Serialize(payload);
            _webView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch { }
    }

    private void ShowServerPicker()
    {
        if (!_webReady) return;
        var saved = System.Net.WebUtility.HtmlEncode(_settings.ServerUrl);
        _webView.CoreWebView2.NavigateToString(ServerPickerHtml(saved));
    }

    private async Task RunSmokeVerificationAsync(string mediaPath)
    {
        Program.Trace($"RunSmoke start media={mediaPath}");
        var started = DateTime.UtcNow;
        var fullPath = Path.GetFullPath(mediaPath);
        _playerForm.Play(new BridgeMessage
        {
            Type = "play",
            SessionId = "smoke-session",
            ItemId = "smoke-item",
            Title = Path.GetFileName(fullPath),
            Url = fullPath,
            StartTime = 0,
            HasPrev = false,
            HasNext = false
        });

        double maxTime = 0;
        string hwdec = "", videoCodec = "", audioCodec = "";
        int videoW = 0, videoH = 0, audioCh = 0;
        bool miniAnchored = false;
        bool fullscreenWorked = false;
        bool returnedToMini = false;

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
            var engine = _playerForm.Engine;
            if (engine != null)
            {
                maxTime = Math.Max(maxTime, engine.CurrentTime);
                if (!string.IsNullOrEmpty(engine.HwdecCurrent)) hwdec = engine.HwdecCurrent;
                if (!string.IsNullOrEmpty(engine.VideoCodec)) videoCodec = engine.VideoCodec;
                if (!string.IsNullOrEmpty(engine.AudioCodec)) audioCodec = engine.AudioCodec;
                if (engine.VideoWidth > 0) videoW = engine.VideoWidth;
                if (engine.VideoHeight > 0) videoH = engine.VideoHeight;
                if (engine.AudioChannels > 0) audioCh = engine.AudioChannels;
            }

            if (maxTime >= 0.6 && videoW > 0 && audioCh > 0)
            {
                var client = RectangleToScreen(ClientRectangle);
                miniAnchored = _playerForm.Visible
                    && !_playerForm.IsFullscreen
                    && Math.Abs(_playerForm.Right - (client.Right - 16)) <= 8
                    && Math.Abs(_playerForm.Bottom - (client.Bottom - 16)) <= 8;

                _playerForm.SetFullscreen(true);
                await Task.Delay(250);
                fullscreenWorked = _playerForm.IsFullscreen && _playerForm.Bounds == Screen.FromControl(this).Bounds;

                _playerForm.SetFullscreen(false);
                await Task.Delay(250);
                returnedToMini = !_playerForm.IsFullscreen && _playerForm.Visible;
                break;
            }
        }

        var report = new
        {
            ok = maxTime >= 0.6 && videoW > 0 && audioCh > 0 && miniAnchored && fullscreenWorked && returnedToMini,
            elapsedMs = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            media = fullPath,
            maxTime = Math.Round(maxTime, 3),
            videoCodec,
            audioCodec,
            hwdec,
            videoWidth = videoW,
            videoHeight = videoH,
            audioChannels = audioCh,
            miniAnchored,
            fullscreenWorked,
            returnedToMini
        };

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (!string.IsNullOrWhiteSpace(_smokeReportPath))
            File.WriteAllText(_smokeReportPath, json);

        _playerForm.StopAndHide(notifyWeb: false);
        Environment.ExitCode = report.ok ? 0 : 1;
        Close();
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (WindowState == FormWindowState.Normal)
        {
            _settings.WindowX = Left;
            _settings.WindowY = Top;
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        _settings.WindowMaximized = WindowState == FormWindowState.Maximized;
        _settings.Save();
        _playerForm.Shutdown();
    }

    private static Rectangle ClampToScreen(Rectangle bounds)
    {
        var screen = Screen.FromRectangle(bounds).WorkingArea;
        var w = Math.Min(bounds.Width, screen.Width);
        var h = Math.Min(bounds.Height, screen.Height);
        var x = Math.Clamp(bounds.X, screen.Left, Math.Max(screen.Left, screen.Right - w));
        var y = Math.Clamp(bounds.Y, screen.Top, Math.Max(screen.Top, screen.Bottom - h));
        return new Rectangle(x, y, w, h);
    }

    private const string DesktopBridgeScript = """
        (() => {
          if (window.osmDesktop) return;
          const listeners = new Set();
          window.chrome?.webview?.addEventListener('message', event => {
            const payload = event.data;
            for (const fn of Array.from(listeners)) {
              try { fn(payload); } catch {}
            }
          });
          window.osmDesktop = Object.freeze({
            version: '0.1.0',
            platform: 'windows',
            engine: 'libmpv',
            floatingPlayer: true,
            send(message) {
              window.chrome?.webview?.postMessage(message);
            },
            subscribe(listener) {
              listeners.add(listener);
              return () => listeners.delete(listener);
            }
          });
        })();
        """;

    private static string ServerPickerHtml(string savedUrl) => $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8" />
        <title>OSM Desktop</title>
        <style>
          body { margin:0; min-height:100vh; display:grid; place-items:center; background:#101312; color:#eef2f1; font:14px/1.6 "Segoe UI",system-ui,sans-serif; }
          .card { width:min(440px,90vw); padding:32px; border-radius:16px; background:#171b1a; border:1px solid #2b3331; box-shadow:0 20px 50px #0008; }
          h1 { margin:0 0 8px; font-size:22px; }
          p { margin:0 0 20px; color:#9eaaa6; font-size:13px; }
          label { display:block; margin-bottom:8px; font-weight:600; }
          input { width:100%; box-sizing:border-box; padding:11px 12px; border-radius:10px; border:1px solid #34403d; background:#0f1211; color:#fff; font-size:14px; }
          input:focus { outline:2px solid #18a058; border-color:#18a058; }
          button { margin-top:16px; width:100%; padding:11px; border:0; border-radius:10px; background:#18a058; color:#fff; font-size:14px; font-weight:700; cursor:pointer; }
          button:hover { background:#1eb464; }
          .hint { margin-top:14px; font-size:12px; color:#7c8a85; }
        </style>
        </head>
        <body>
          <form class="card" id="f">
            <h1>连接 OneStop Media</h1>
            <p>输入你的 OSM 服务地址。开启「浮窗播放」时将自动调用本机显卡硬解（libmpv）右下角浮窗；关闭浮窗播放则使用网页端与服务端转码兜底。</p>
            <label for="u">服务器地址</label>
            <input id="u" type="url" placeholder="例如：http://192.168.1.10:8080" value="{{savedUrl}}" required autofocus />
            <button type="submit">连接并进入 OSM</button>
            <div class="hint">随时按 Ctrl + Shift + L 可切换服务器地址 · F5 刷新 · F12 调试</div>
          </form>
          <script>
            document.getElementById('f').addEventListener('submit', e => {
              e.preventDefault();
              const url = document.getElementById('u').value.trim();
              if (url) window.osmDesktop?.send({ type: 'configureServer', serverUrl: url });
            });
          </script>
        </body>
        </html>
        """;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
