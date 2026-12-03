using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;

namespace OsmDesktop;

/// <summary>
/// Manages OSM danmaku window fetching, caching, settings and drives the GPU Direct2D/DirectComposition
/// <see cref="DanmakuOverlayForm"/> (decoupled from libmpv's 23.976fps video frame cadence).
/// </summary>
internal sealed class DanmakuOverlayController : IDisposable
{
    private const int WindowMs = 120000;

    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly System.Windows.Forms.Timer _fetchTimer;
    private readonly DanmakuOverlayForm _overlayForm;
    private readonly Dictionary<int, List<DanmakuCue>> _pages = new();

    private MpvPlayer? _mpv;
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
    private bool _disposed;

    public bool Enabled => _settings.DanmakuEnabled;
    public bool ServiceAvailable => _serviceAvailable;
    public string StatusNotice { get; private set; } = "";
    public string Backend => _overlayForm.Backend;
    public double RenderedFps => _overlayForm.RenderedFps;

    public DanmakuOverlayController(AppSettings settings)
    {
        _settings = settings;
        _overlayForm = new DanmakuOverlayForm(settings);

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
        _overlayForm.SetMpv(mpv);
        _apiOrigin = (command.ApiOrigin ?? "").Trim().TrimEnd('/');
        _itemId = (command.ItemId ?? "").Trim();
        _sessionId = (command.SessionId ?? "").Trim();
        _token = command.Token ?? "";
        if (string.IsNullOrEmpty(_token) && command.Headers != null && command.Headers.TryGetValue("X-Emby-Token", out var headerTok))
            _token = headerTok ?? "";
        _serviceAvailable = command.DanmakuAvailable ?? !string.IsNullOrEmpty(_apiOrigin);

        if (_settings.DanmakuEnabled)
            StartFetching();
    }

    public void SyncToHost(Form owner, Rectangle videoScreenBounds, Form? aboveForm)
    {
        if (_disposed) return;
        if (!_settings.DanmakuEnabled || _mpv == null || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId))
        {
            _overlayForm.HideOverlay();
            return;
        }
        _overlayForm.SyncToHost(owner, videoScreenBounds, aboveForm);
    }

    public void HideOverlay()
    {
        if (_disposed) return;
        _overlayForm.HideOverlay();
    }

    public void SetAccentColor(Color color)
    {
        if (_disposed) return;
        _overlayForm.SetAccentColor(color);
    }

    public void SetEnabled(bool enabled)
    {
        _settings.DanmakuEnabled = enabled;
        _settings.Save();
        if (enabled)
        {
            _retryAfter = DateTime.MinValue;
            _firstLoad = true;
            _overlayForm.InvalidateStyle();
            StartFetching();
            _mpv?.ShowOsd("弹幕：已开启");
        }
        else
        {
            StopFetching();
            _overlayForm.HideOverlay();
            _mpv?.ShowOsd("弹幕：已关闭");
        }
    }

    public void InvalidateLayout()
    {
        if (_disposed) return;
        _overlayForm.InvalidateStyle();
    }

    public void Reset()
    {
        StopFetching();
        _pages.Clear();
        _overlayForm.ClearCues();
        _overlayForm.HideOverlay();
        _firstLoad = true;
        _currentBase = -1;
        _retryAfter = DateTime.MinValue;
        StatusNotice = "";
    }

    private void StartFetching()
    {
        if (_mpv == null || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId)) return;
        _fetchTimer.Start();
        MaybeFetchWindow();
    }

    private void StopFetching()
    {
        _fetchTimer.Stop();
        CancelInflight();
    }

    private void CancelInflight()
    {
        try { _inflight?.Cancel(); } catch { }
        try { _inflight?.Dispose(); } catch { }
        _inflight = null;
        _inflightBase = -1;
    }

    private void MaybeFetchWindow()
    {
        if (!_settings.DanmakuEnabled || _mpv == null || string.IsNullOrEmpty(_apiOrigin) || string.IsNullOrEmpty(_itemId))
            return;

        var nowMs = Math.Max(0, _mpv.CurrentTime * 1000.0);
        var baseStart = (int)(Math.Floor(nowMs / WindowMs) * WindowMs);
        if (baseStart != _currentBase)
        {
            _currentBase = baseStart;
            PrunePages(baseStart);
            PushMergedCues();
        }

        var target = !_pages.ContainsKey(baseStart)
            ? baseStart
            : (nowMs >= baseStart + WindowMs - 40000 && !_pages.ContainsKey(baseStart + WindowMs))
                ? baseStart + WindowMs
                : -1;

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
                    var color = item.TryGetProperty("color", out var cl) ? cl.GetInt32() : 0xffffff;
                    if (time < 0 || time > 604800000 || (mode != 1 && mode != 4 && mode != 5 && mode != 6)) continue;
                    if (text.Length > 120) text = text[..120];
                    cues.Add(new DanmakuCue(time, mode, color & 0xffffff, text.Replace('\r', ' ').Replace('\n', ' ')));
                }
            }
            cues.Sort((a, b) => a.Time.CompareTo(b.Time));

            _serviceAvailable = true;
            _pages[targetStart] = cues;
            PrunePages(baseStart);
            PushMergedCues();

            if (_firstLoad)
            {
                _firstLoad = false;
                StatusNotice = cues.Count > 0 ? $"已加载 {cues.Count} 条弹幕" : "当前时段暂无弹幕";
                _mpv?.ShowOsd(cues.Count > 0 ? $"弹幕已就绪（{cues.Count} 条）" : "已连接弹幕，当前时段暂无弹幕", 2000);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by seek or reset.
        }
        catch
        {
            _retryAfter = DateTime.UtcNow.AddSeconds(15);
            if (_firstLoad) { _firstLoad = false; _mpv?.ShowOsd("弹幕连接失败", 2000); }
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

    private void PrunePages(int baseStart)
    {
        var remove = _pages.Keys.Where(k => k < baseStart - WindowMs || k > baseStart + WindowMs).ToList();
        foreach (var k in remove) _pages.Remove(k);
    }

    private void PushMergedCues()
    {
        var merged = new List<DanmakuCue>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in _pages.Values)
        {
            foreach (var cue in page)
            {
                var key = $"{cue.Time:0}/{cue.Mode}/{cue.Color}/{cue.Text}";
                if (seen.Add(key)) merged.Add(cue);
            }
        }
        merged.Sort((a, b) => a.Time.CompareTo(b.Time));
        _overlayForm.SetCues(merged);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopFetching();
        _fetchTimer.Dispose();
        _overlayForm.Dispose();
        _http.Dispose();
    }
}
