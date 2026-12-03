using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

/// <summary>
/// High-smoothness libmpv ASS danmaku renderer:
/// - Dedicated DWM VSync (`DwmFlush`) background render thread (60–120 FPS locked to display refresh, zero UI-thread jitter).
/// - Continuous Stopwatch PLL clock interpolation anchored to libmpv's `time-pos` (eliminates 23.976fps video staircase judder).
/// - 1920x1080 high-precision canvas with `0.00` subpixel coordinates, pre-baked ASS style fragments, binary-searched cue window,
///   and zero-CPU idle skip while paused or empty.
/// </summary>
internal sealed class DanmakuOverlayController : IDisposable
{
    private const int OverlayId = 1;
    private const int CanvasWidth = 1920;
    private const int CanvasHeight = 1080;
    private const int WindowMs = 120000;
    private const double BaseLifeMs = 9200.0; // Comfortable Bilibili-like scroll speed across 1920px canvas
    private const double MinFrameIntervalMs = 7.5; // Cap at ~120 FPS on 144/240/360 Hz displays

    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly System.Windows.Forms.Timer _fetchTimer;
    private readonly Dictionary<int, List<DanmakuCue>> _pages = new();
    private readonly object _pagesLock = new();

    private volatile MpvPlayer? _mpv;
    private volatile LayoutSnapshot _layout = LayoutSnapshot.Empty;
    private volatile bool _layoutDirty = true;
    private volatile bool _forceRedraw = true;
    private volatile bool _disposed;

    private Thread? _renderThread;
    private CancellationTokenSource? _renderCts;

    private string _apiOrigin = "";
    private string _itemId = "";
    private string _sessionId = "";
    private string _token = "";
    private bool _serviceAvailable;
    private bool _firstLoad = true;
    private int _currentBase = -1;
    private DateTime _retryAfter = DateTime.MinValue;
    private CancellationTokenSource? _inflight;
    private int _inflightBase = -1;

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

        _fetchTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _fetchTimer.Tick += (_, _) => MaybeFetchWindow();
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
            _layoutDirty = true;
            _forceRedraw = true;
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
        _layoutDirty = true;
        _forceRedraw = true;
    }

    public void Reset()
    {
        StopLoop(clearOverlay: true);
        lock (_pagesLock)
            _pages.Clear();
        _layout = LayoutSnapshot.Empty;
        _layoutDirty = true;
        _forceRedraw = true;
        _firstLoad = true;
        _currentBase = -1;
        _retryAfter = DateTime.MinValue;
        StatusNotice = "";
    }

    private void StartLoop()
    {
        if (_mpv == null || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId)) return;
        _fetchTimer.Start();
        MaybeFetchWindow();
        StartRenderThread();
    }

    private void StopLoop(bool clearOverlay)
    {
        _fetchTimer.Stop();
        CancelInflight();
        StopRenderThread();
        if (clearOverlay)
            _mpv?.ClearOsdOverlay(OverlayId);
    }

    private void StartRenderThread()
    {
        if (_renderThread != null && _renderThread.IsAlive) return;
        var cts = new CancellationTokenSource();
        _renderCts = cts;
        _renderThread = new Thread(() => VsyncRenderLoop(cts.Token))
        {
            Name = "OSM-danmaku-vsync",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _renderThread.Start();
    }

    private void StopRenderThread()
    {
        var cts = _renderCts;
        _renderCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { _renderThread?.Join(400); } catch { }
            try { cts.Dispose(); } catch { }
        }
        _renderThread = null;
    }

    private void CancelInflight()
    {
        try { _inflight?.Cancel(); } catch { }
        try { _inflight?.Dispose(); } catch { }
        _inflight = null;
        _inflightBase = -1;
    }

    private void VsyncRenderLoop(CancellationToken ct)
    {
        var sb = new StringBuilder(4096);
        var overlayHasContent = false;
        var hasClock = false;
        double smoothMs = 0;
        long lastFrameTicks = Stopwatch.GetTimestamp();
        long lastRenderTicks = 0;
        double lastRenderedMs = -1;
        var tickFreqMs = Stopwatch.Frequency / 1000.0;

        while (!ct.IsCancellationRequested && !_disposed)
        {
            // Lock directly to Windows DWM compositor VSync for tear-free 60/90/120Hz motion.
            if (DwmFlush() != 0)
                Thread.Sleep(16);

            if (ct.IsCancellationRequested || _disposed) break;

            var nowTicks = Stopwatch.GetTimestamp();
            if (lastRenderTicks != 0 && (nowTicks - lastRenderTicks) / tickFreqMs < MinFrameIntervalMs)
                continue;

            var mpv = _mpv;
            if (!_settings.DanmakuEnabled || mpv == null)
            {
                if (overlayHasContent && mpv != null)
                {
                    mpv.ClearOsdOverlay(OverlayId);
                    overlayHasContent = false;
                }
                Thread.Sleep(32);
                continue;
            }

            if (_layoutDirty)
            {
                RebuildLayout();
                _forceRedraw = true;
            }

            var layout = _layout;
            var entries = layout.Entries;
            if (entries.Length == 0)
            {
                if (overlayHasContent)
                {
                    mpv.ClearOsdOverlay(OverlayId);
                    overlayHasContent = false;
                }
                lastFrameTicks = nowTicks;
                Thread.Sleep(24);
                continue;
            }

            var (anchorSec, anchorTicks) = mpv.GetClockAnchor();
            var speed = Math.Clamp(mpv.Speed, 0.25, 4.0);
            var pausedOrStalled = mpv.Paused || mpv.Buffering || mpv.Seeking || !mpv.FileIsLoaded;

            if (pausedOrStalled)
            {
                smoothMs = Math.Max(0, anchorSec * 1000.0);
                hasClock = true;
                lastFrameTicks = nowTicks;

                // While paused, skip redundant osd-overlay updates unless time/settings changed.
                if (!_forceRedraw && Math.Abs(smoothMs - lastRenderedMs) < 0.5)
                    continue;
            }
            else
            {
                var targetMs = anchorTicks > 0
                    ? Math.Max(0, anchorSec * 1000.0 + ((nowTicks - anchorTicks) / tickFreqMs) * speed)
                    : Math.Max(0, mpv.CurrentTime * 1000.0);

                if (!hasClock)
                {
                    smoothMs = targetMs;
                    hasClock = true;
                }
                else
                {
                    var dtMs = Math.Clamp((nowTicks - lastFrameTicks) / tickFreqMs, 0.0, 120.0) * speed;
                    smoothMs += dtMs;

                    // Phase-locked loop: snap instantly on seek/jump (>250ms), smoothly converge small clock drift (8%).
                    var drift = targetMs - smoothMs;
                    if (Math.Abs(drift) > 250.0)
                        smoothMs = targetMs;
                    else
                        smoothMs += drift * 0.08;
                }
                lastFrameTicks = nowTicks;
            }

            var lifeMs = layout.LifeMs;
            var startFloor = smoothMs - lifeMs;
            var firstIdx = LowerBoundByStart(entries, startFloor);

            sb.Clear();
            var rendered = 0;

            for (var i = firstIdx; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Start > smoothMs) break;
                var elapsed = smoothMs - entry.Start;
                if (elapsed < 0 || elapsed >= lifeMs) continue;

                double x;
                if (entry.IsStatic)
                {
                    x = entry.StaticX;
                }
                else
                {
                    var fraction = elapsed / lifeMs;
                    x = entry.StartX + entry.DeltaX * fraction;
                }

                sb.Append(entry.AssHead)
                  .Append(x.ToString("0.00", CultureInfo.InvariantCulture))
                  .Append(',')
                  .Append(entry.YText)
                  .Append(entry.AssTail);

                if (++rendered >= 100) break;
            }

            _forceRedraw = false;
            lastRenderTicks = nowTicks;
            lastRenderedMs = smoothMs;

            if (rendered > 0)
            {
                mpv.SetOsdOverlay(OverlayId, sb.ToString(), CanvasWidth, CanvasHeight);
                overlayHasContent = true;
            }
            else if (overlayHasContent)
            {
                mpv.ClearOsdOverlay(OverlayId);
                overlayHasContent = false;
            }
        }
    }

    private static int LowerBoundByStart(PlacedDanmaku[] entries, double minStart)
    {
        var lo = 0;
        var hi = entries.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (entries[mid].Start < minStart) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private void MaybeFetchWindow()
    {
        var mpv = _mpv;
        if (!_settings.DanmakuEnabled || mpv == null || mpv.Paused || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId))
            return;

        var nowMs = Math.Max(0, (int)(mpv.CurrentTime * 1000.0));
        var baseStart = (nowMs / WindowMs) * WindowMs;
        if (_currentBase != baseStart)
        {
            _currentBase = baseStart;
            _retryAfter = DateTime.MinValue;
        }

        int target;
        lock (_pagesLock)
        {
            var staleKeys = _pages.Keys.Where(k => k < baseStart - WindowMs || k > baseStart + WindowMs).ToList();
            if (staleKeys.Count > 0)
            {
                foreach (var k in staleKeys) _pages.Remove(k);
                _layoutDirty = true;
            }

            target = !_pages.ContainsKey(baseStart)
                ? baseStart
                : (nowMs >= baseStart + WindowMs - 40000 && !_pages.ContainsKey(baseStart + WindowMs))
                    ? baseStart + WindowMs
                    : -1;
        }

        if (_inflight != null && _inflightBase != baseStart)
            CancelInflight();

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

            lock (_pagesLock)
                _pages[targetStart] = cues;
            _layoutDirty = true;
            _forceRedraw = true;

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
        _layoutDirty = false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<DanmakuCue>();
        lock (_pagesLock)
        {
            foreach (var page in _pages.Values)
            {
                foreach (var cue in page)
                {
                    var key = $"{(int)cue.Time}|{cue.Mode}|{cue.Color}|{cue.Text}";
                    if (seen.Add(key))
                        all.Add(cue);
                }
            }
        }

        if (all.Count == 0)
        {
            _layout = LayoutSnapshot.Empty;
            return;
        }

        all.Sort((a, b) => a.Time.CompareTo(b.Time));

        // Scale user's 720p-based font size setting proportionally onto the crisp 1920x1080 canvas.
        var baseFont = Math.Clamp(_settings.DanmakuFontSize, 12, 42);
        var fontSize = (int)Math.Round(baseFont * 1.5);
        var lineHeight = fontSize + 15;
        var lanes = Math.Max(1, Math.Min(Math.Clamp(_settings.DanmakuRows, 1, 16), (int)((CanvasHeight * 0.78 - 22) / lineHeight)));
        var density = Math.Clamp(_settings.DanmakuDensity, 10, 100);
        var life = BaseLifeMs / Math.Clamp(_settings.DanmakuSpeed, 0.5, 2.0);
        var spacing = Math.Max(60.0, Math.Min(220.0, 900.0 / lanes));

        var alphaByte = Math.Clamp(255 - (int)Math.Round(Math.Clamp(_settings.DanmakuOpacity, 10, 100) * 2.55), 0, 255);
        var alphaHex = alphaByte.ToString("X2", CultureInfo.InvariantCulture);
        var themeAssColor = _settings.DanmakuThemeColor ? ToAssColor(PlayerTheme.Accent) : null;

        var previous = new PlacedDanmaku?[lanes];
        double last = -1000;
        var nextLane = 0;
        var placedList = new List<PlacedDanmaku>(Math.Min(all.Count, 2048));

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
                    if ((cue.Mode == 1 || cue.Mode == 6) && old.Mode == cue.Mode)
                    {
                        var priorSpeed = (CanvasWidth + old.Width) / life;
                        var newSpeed = (CanvasWidth + width) / life;
                        start = Math.Max(start, old.Start + Math.Ceiling((old.Width + 32) / priorSpeed));
                        start = Math.Max(start, old.Start + life - Math.Floor((CanvasWidth - 32) / newSpeed));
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

            int align;
            bool isStatic;
            double staticX = 0, startX = 0, deltaX = 0, y;

            if (cue.Mode == 4)
            {
                align = 2;
                isStatic = true;
                staticX = CanvasWidth / 2.0;
                y = CanvasHeight - 96 - (chosen * lineHeight);
            }
            else if (cue.Mode == 5)
            {
                align = 8;
                isStatic = true;
                staticX = CanvasWidth / 2.0;
                y = 22 + (chosen * lineHeight);
            }
            else if (cue.Mode == 6)
            {
                align = 7;
                isStatic = false;
                startX = -width;
                deltaX = CanvasWidth + width;
                y = 22 + (chosen * lineHeight);
            }
            else
            {
                align = 7;
                isStatic = false;
                startX = CanvasWidth;
                deltaX = -(CanvasWidth + width);
                y = 22 + (chosen * lineHeight);
            }

            var colorHex = themeAssColor ?? ToAssColor(cue.Color);
            var assHead = $"{{\\an{align}\\q2\\pos(";
            var yText = y.ToString("0.0", CultureInfo.InvariantCulture);
            var assTail = $")\\fnMicrosoft YaHei\\b1\\fs{fontSize}\\c&H{colorHex}&\\1a&H{alphaHex}&\\3c&H000000&\\3a&H{alphaHex}&\\bord1.8\\shad0.9\\blur0.4}}{EscapeAss(cue.Text)}\n";

            var placed = new PlacedDanmaku(cue.Mode, best, width, isStatic, staticX, startX, deltaX, assHead, yText, assTail);
            placedList.Add(placed);
            previous[chosen] = placed;
            last = best;
            nextLane = (chosen + 1) % lanes;
        }

        // Ensure entries are sorted strictly by Start for fast O(log N) binary search in the VSync loop.
        placedList.Sort((a, b) => a.Start.CompareTo(b.Start));
        _layout = new LayoutSnapshot(placedList.ToArray(), life);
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
        if (_disposed) return;
        _disposed = true;
        StopLoop(clearOverlay: true);
        _fetchTimer.Dispose();
        _http.Dispose();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private sealed record DanmakuCue(double Time, int Mode, int Color, string Text);

    private sealed record PlacedDanmaku(
        int Mode,
        double Start,
        double Width,
        bool IsStatic,
        double StaticX,
        double StartX,
        double DeltaX,
        string AssHead,
        string YText,
        string AssTail);

    private sealed record LayoutSnapshot(PlacedDanmaku[] Entries, double LifeMs)
    {
        public static readonly LayoutSnapshot Empty = new(Array.Empty<PlacedDanmaku>(), BaseLifeMs);
    }
}
