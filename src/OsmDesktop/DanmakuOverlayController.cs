using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class DanmakuOverlayController : IDisposable
{
    private const int OverlayId = 1;
    private const int CanvasWidth = 1280;
    private const int CanvasHeight = 720;
    private const int WindowMs = 120000;

    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly System.Windows.Forms.Timer _renderTimer;
    private readonly Dictionary<int, List<DanmakuCue>> _pages = new();
    private readonly List<PlacedDanmaku> _placed = new();

    private MpvPlayer? _mpv;
    private string _apiOrigin = "";
    private string _itemId = "";
    private string _sessionId = "";
    private string _token = "";
    private bool _serviceAvailable;
    private bool _dirty = true;
    private bool _firstLoad = true;
    private bool _overlayHasContent;
    private int _currentBase = -1;
    private DateTime _retryAfter = DateTime.MinValue;
    private CancellationTokenSource? _inflight;
    private int _inflightBase = -1;
    private int _fetchTick;

    public bool Enabled => _settings.DanmakuEnabled;
    public bool ServiceAvailable => _serviceAvailable;
    public string StatusNotice { get; private set; } = "";

    public DanmakuOverlayController(AppSettings settings)
    {
        _settings = settings;
        var handler = new HttpClientHandler();
        if (settings.AllowInsecureTls)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };

        _renderTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _renderTimer.Tick += (_, _) => RenderTick();
    }

    public void Attach(MpvPlayer mpv, BridgeMessage command)
    {
        Reset();
        _mpv = mpv;
        _apiOrigin = (command.ApiOrigin ?? "").Trim().TrimEnd('/');
        _itemId = (command.ItemId ?? "").Trim();
        _sessionId = (command.SessionId ?? "").Trim();
        _token = command.Token ?? "";
        if (string.IsNullOrEmpty(_token) && command.Headers != null && command.Headers.TryGetValue("X-Emby-Token", out var headerTok))
            _token = headerTok ?? "";
        _serviceAvailable = command.DanmakuAvailable ?? !string.IsNullOrEmpty(_apiOrigin);

        if (_settings.DanmakuEnabled)
            StartLoop();
    }

    public void SetEnabled(bool enabled)
    {
        _settings.DanmakuEnabled = enabled;
        _settings.Save();
        if (enabled)
        {
            _retryAfter = DateTime.MinValue;
            _firstLoad = true;
            StartLoop();
            _mpv?.ShowOsd("弹幕：已开启");
        }
        else
        {
            StopLoop(clearOverlay: true);
            _mpv?.ShowOsd("弹幕：已关闭");
        }
    }

    public void InvalidateLayout()
    {
        _dirty = true;
    }

    public void Reset()
    {
        StopLoop(clearOverlay: true);
        _pages.Clear();
        _placed.Clear();
        _dirty = true;
        _firstLoad = true;
        _currentBase = -1;
        _retryAfter = DateTime.MinValue;
        StatusNotice = "";
    }

    private void StartLoop()
    {
        if (_mpv == null || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId)) return;
        _renderTimer.Start();
        MaybeFetchWindow();
    }

    private void StopLoop(bool clearOverlay)
    {
        _renderTimer.Stop();
        CancelInflight();
        if (clearOverlay && _overlayHasContent)
        {
            _mpv?.ClearOsdOverlay(OverlayId);
            _overlayHasContent = false;
        }
    }

    private void CancelInflight()
    {
        try { _inflight?.Cancel(); } catch { }
        try { _inflight?.Dispose(); } catch { }
        _inflight = null;
        _inflightBase = -1;
    }

    private void RenderTick()
    {
        if (!_settings.DanmakuEnabled || _mpv == null) return;

        if (++_fetchTick >= 15)
        {
            _fetchTick = 0;
            MaybeFetchWindow();
        }

        if (_dirty)
            RebuildLayout();

        var nowMs = Math.Max(0, _mpv.CurrentTime * 1000.0);
        var lifeMs = 8000.0 / Math.Clamp(_settings.DanmakuSpeed, 0.5, 2.0);
        var fontSize = Math.Clamp(_settings.DanmakuFontSize, 12, 42);
        var lineHeight = fontSize + 10;
        var alphaByte = Math.Clamp(255 - (int)Math.Round(Math.Clamp(_settings.DanmakuOpacity, 10, 100) * 2.55), 0, 255);
        var alphaHex = alphaByte.ToString("X2", CultureInfo.InvariantCulture);
        var themeAssColor = _settings.DanmakuThemeColor ? ToAssColor(PlayerTheme.Accent) : null;

        var sb = new StringBuilder(1024);
        var rendered = 0;

        for (var i = 0; i < _placed.Count; i++)
        {
            var entry = _placed[i];
            if (entry.Start > nowMs) break;
            var elapsed = nowMs - entry.Start;
            if (elapsed < 0 || elapsed >= lifeMs) continue;

            var fraction = elapsed / lifeMs;
            double x;
            double y;
            int align;
            if (entry.Cue.Mode == 4)
            {
                align = 2;
                x = CanvasWidth / 2.0;
                y = CanvasHeight - 64 - (entry.Lane * lineHeight);
            }
            else if (entry.Cue.Mode == 5)
            {
                align = 8;
                x = CanvasWidth / 2.0;
                y = 14 + (entry.Lane * lineHeight);
            }
            else if (entry.Cue.Mode == 6)
            {
                align = 7;
                x = -entry.Width + (CanvasWidth + entry.Width) * fraction;
                y = 14 + (entry.Lane * lineHeight);
            }
            else
            {
                align = 7;
                x = CanvasWidth - (CanvasWidth + entry.Width) * fraction;
                y = 14 + (entry.Lane * lineHeight);
            }

            var colorHex = themeAssColor ?? ToAssColor(entry.Cue.Color);
            sb.Append("{\\an").Append(align)
              .Append("\\pos(").Append(x.ToString("0.0", CultureInfo.InvariantCulture)).Append(',').Append(y.ToString("0.0", CultureInfo.InvariantCulture)).Append(')')
              .Append("\\fnMicrosoft YaHei\\b1\\fs").Append(fontSize)
              .Append("\\c&H").Append(colorHex).Append('&')
              .Append("\\1a&H").Append(alphaHex).Append('&')
              .Append("\\3c&H000000&\\3a&H").Append(alphaHex).Append('&')
              .Append("\\bord1.6\\shad0.8}")
              .Append(EscapeAss(entry.Cue.Text))
              .Append('\n');

            if (++rendered >= 90) break;
        }

        if (rendered > 0)
        {
            _mpv.SetOsdOverlay(OverlayId, sb.ToString(), CanvasWidth, CanvasHeight);
            _overlayHasContent = true;
        }
        else if (_overlayHasContent)
        {
            _mpv.ClearOsdOverlay(OverlayId);
            _overlayHasContent = false;
        }
    }

    private void MaybeFetchWindow()
    {
        if (!_settings.DanmakuEnabled || _mpv == null || _mpv.Paused || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId))
            return;

        var nowMs = Math.Max(0, (int)(_mpv.CurrentTime * 1000.0));
        var baseStart = (nowMs / WindowMs) * WindowMs;
        if (_currentBase != baseStart)
        {
            _currentBase = baseStart;
            _retryAfter = DateTime.MinValue;
        }

        var staleKeys = _pages.Keys.Where(k => k < baseStart - WindowMs || k > baseStart + WindowMs).ToList();
        if (staleKeys.Count > 0)
        {
            foreach (var k in staleKeys) _pages.Remove(k);
            _dirty = true;
        }

        if (_inflight != null && _inflightBase != baseStart)
            CancelInflight();

        var target = !_pages.ContainsKey(baseStart)
            ? baseStart
            : (nowMs >= baseStart + WindowMs - 40000 && !_pages.ContainsKey(baseStart + WindowMs))
                ? baseStart + WindowMs
                : -1;

        if (target < 0 || _inflight != null || DateTime.UtcNow < _retryAfter) return;
        _ = FetchWindowAsync(baseStart, target);
    }

    private async Task FetchWindowAsync(int baseStart, int targetStart)
    {
        var cts = new CancellationTokenSource();
        _inflight = cts;
        _inflightBase = baseStart;
        var origin = _apiOrigin;
        var itemId = _itemId;
        var sessionId = _sessionId;
        var token = _token;

        if (_firstLoad)
        {
            StatusNotice = "正在拉取弹幕…";
            _mpv?.ShowOsd("正在拉取弹幕…", 1800);
        }

        try
        {
            var url = $"{origin}/api/tv/Items/{Uri.EscapeDataString(itemId)}/Danmaku?local=true&session={Uri.EscapeDataString(sessionId)}&start={targetStart}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(token))
                req.Headers.TryAddWithoutValidation("X-Emby-Token", token);

            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode)
            {
                _retryAfter = DateTime.UtcNow.AddSeconds(15);
                if (_firstLoad) { _firstLoad = false; _mpv?.ShowOsd("弹幕服务暂时不可用", 2200); }
                return;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            if (cts.IsCancellationRequested || _inflight != cts) return;

            var root = doc.RootElement;
            var enabled = root.TryGetProperty("enabled", out var en) && en.GetBoolean();
            var status = root.TryGetProperty("status", out var st) ? (st.GetString() ?? "") : "";
            if (!enabled)
            {
                _serviceAvailable = false;
                StatusNotice = "服务端未开启弹幕服务";
                _mpv?.ShowOsd("请在 OSM 后台增强功能中启用弹幕服务", 2800);
                _retryAfter = DateTime.UtcNow.AddSeconds(30);
                return;
            }
            if (status is "busy" or "unavailable" or "stale")
            {
                _retryAfter = DateTime.UtcNow.AddSeconds(status == "stale" ? 1 : 12);
                if (_firstLoad) _mpv?.ShowOsd(status == "busy" ? "弹幕服务繁忙，稍后重试" : "弹幕拉取失败，稍后重试", 2200);
                return;
            }
            if (status == "unmatched")
            {
                if (_firstLoad) _mpv?.ShowOsd("未匹配到该影片弹幕", 2400);
                _firstLoad = false;
                _retryAfter = DateTime.UtcNow.AddSeconds(20);
                return;
            }

            var cues = new List<DanmakuCue>();
            if (root.TryGetProperty("comments", out var comments) && comments.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in comments.EnumerateArray())
                {
                    if (cues.Count >= 3000) break;
                    var text = item.TryGetProperty("text", out var t) ? (t.GetString() ?? "").Trim() : "";
                    if (string.IsNullOrEmpty(text)) continue;
                    var time = item.TryGetProperty("time", out var tm) ? tm.GetDouble() : -1;
                    var mode = item.TryGetProperty("mode", out var md) ? md.GetInt32() : 1;
                    var color = item.TryGetProperty("color", out var cl) ? (cl.GetInt32() & 0xffffff) : 0xffffff;
                    if (time < 0 || mode is not (1 or 4 or 5 or 6)) continue;
                    cues.Add(new DanmakuCue(time, mode, color, text));
                }
            }

            _pages[targetStart] = cues;
            _dirty = true;
            if (targetStart == baseStart)
            {
                if (_firstLoad)
                    _mpv?.ShowOsd(cues.Count > 0 ? $"已加载 {cues.Count} 条弹幕" : "当前时段暂无弹幕", 1800);
                _firstLoad = false;
                StatusNotice = "";
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            _retryAfter = DateTime.UtcNow.AddSeconds(15);
            if (_firstLoad) { _firstLoad = false; _mpv?.ShowOsd("弹幕拉取失败，稍后重试", 2200); }
        }
        finally
        {
            if (_inflight == cts)
            {
                _inflight = null;
                _inflightBase = -1;
            }
            cts.Dispose();
        }
    }

    private void RebuildLayout()
    {
        _dirty = false;
        _placed.Clear();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<DanmakuCue>();
        foreach (var page in _pages.Values)
        {
            foreach (var cue in page)
            {
                var key = $"{(int)cue.Time}|{cue.Mode}|{cue.Color}|{cue.Text}";
                if (seen.Add(key))
                    all.Add(cue);
            }
        }
        all.Sort((a, b) => a.Time.CompareTo(b.Time));

        var fontSize = Math.Clamp(_settings.DanmakuFontSize, 12, 42);
        var lineHeight = fontSize + 10;
        var lanes = Math.Max(1, Math.Min(Math.Clamp(_settings.DanmakuRows, 1, 16), (int)((CanvasHeight * 0.78 - 14) / lineHeight)));
        var density = Math.Clamp(_settings.DanmakuDensity, 10, 100);
        var life = 8000.0 / Math.Clamp(_settings.DanmakuSpeed, 0.5, 2.0);
        var spacing = Math.Max(60.0, Math.Min(220.0, 900.0 / lanes));

        var previous = new PlacedDanmaku?[lanes];
        double last = -1000;
        var nextLane = 0;

        foreach (var cue in all)
        {
            var hash = StableHash(cue.Text, (int)cue.Time);
            if ((uint)hash % 100 >= density) continue;

            var width = EstimateTextWidth(cue.Text, fontSize);
            var desired = Math.Max(cue.Time, last + spacing);
            var best = double.PositiveInfinity;
            var chosen = 0;

            for (var offset = 0; offset < lanes; offset++)
            {
                var lane = (nextLane + offset) % lanes;
                var old = previous[lane];
                var start = desired;
                if (old != null)
                {
                    if ((cue.Mode == 1 || cue.Mode == 6) && old.Cue.Mode == cue.Mode)
                    {
                        var priorSpeed = (CanvasWidth + old.Width) / life;
                        var newSpeed = (CanvasWidth + width) / life;
                        start = Math.Max(start, old.Start + Math.Ceiling((old.Width + 20) / priorSpeed));
                        start = Math.Max(start, old.Start + life - Math.Floor((CanvasWidth - 20) / newSpeed));
                    }
                    else
                    {
                        start = Math.Max(start, old.Start + life);
                    }
                }
                if (start < best)
                {
                    best = start;
                    chosen = lane;
                }
            }

            if (best - cue.Time > 1500) continue;
            var placed = new PlacedDanmaku(cue, best, width, chosen);
            _placed.Add(placed);
            previous[chosen] = placed;
            last = best;
            nextLane = (chosen + 1) % lanes;
        }
    }

    private static double EstimateTextWidth(string text, int fontSize)
    {
        double w = 0;
        foreach (var ch in text)
            w += ch <= 0x7f ? fontSize * 0.56 : fontSize * 1.02;
        return Math.Max(fontSize, w);
    }

    private static int StableHash(string text, int time)
    {
        unchecked
        {
            var h = time;
            foreach (var ch in text) h = h * 31 + ch;
            return h;
        }
    }

    private static string ToAssColor(Color color) =>
        $"{color.B:X2}{color.G:X2}{color.R:X2}";

    private static string ToAssColor(int rgb)
    {
        var r = (rgb >> 16) & 0xff;
        var g = (rgb >> 8) & 0xff;
        var b = rgb & 0xff;
        return $"{b:X2}{g:X2}{r:X2}";
    }

    private static string EscapeAss(string text) =>
        text.Replace("\\", "\\\\").Replace("{", "\\{").Replace("}", "\\}").Replace("\r", "").Replace("\n", " ");

    public void Dispose()
    {
        StopLoop(clearOverlay: true);
        _renderTimer.Dispose();
        _http.Dispose();
    }

    private sealed record DanmakuCue(double Time, int Mode, int Color, string Text);
    private sealed record PlacedDanmaku(DanmakuCue Cue, double Start, double Width, int Lane);
}
