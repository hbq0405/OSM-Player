using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsmDesktop;

internal sealed class SubtitleTranslationController : IDisposable
{
    private readonly HttpClient _http;
    private readonly Action<Action> _uiInvoke;
    private readonly string _tempDir;

    private MpvPlayer? _mpv;
    private BridgeMessage? _command;
    private SubtitleTranslationPlan? _plan;
    private CancellationTokenSource? _cts;
    private readonly SortedDictionary<(long Start, long End), string> _cues = new();

    private string _srtPath = "";
    private string _lastWrittenSrt = "";
    private bool _enabled;
    private bool _disabledByServer;
    private bool _complete;
    private bool _trackAdded;
    private bool _fileLoaded;
    private bool _loading;
    private bool _loadingNoticeShown;
    private long _generation;
    private long _lastPositionMs = -1;
    private DateTime _lastRequestUtc = DateTime.MinValue;
    private DateTime _retryAfterUtc = DateTime.MinValue;

    public SubtitleTranslationController(bool allowInsecureTls, Action<Action> uiInvoke)
    {
        _uiInvoke = uiInvoke;
        var handler = new HttpClientHandler();
        if (allowInsecureTls)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _tempDir = Path.Combine(Path.GetTempPath(), "osm-desktop-subtitles");
    }

    public bool Available => _plan != null && !_disabledByServer;
    public bool Active => Available && _enabled;
    public string Label => string.IsNullOrWhiteSpace(_plan?.Label)
        ? $"{(_plan?.Mode == "convert" ? "繁简转换" : "实时翻译")}（{(_plan?.Target == "cht" ? "繁中" : "简中")}）"
        : _plan!.Label;

    private string TrackTitle => string.IsNullOrWhiteSpace(_plan?.Key)
        ? Label
        : $"{Label} [OSM-AI]";

    public bool IsManagedTrack(MpvTrackInfo track)
    {
        if (!track.External || string.IsNullOrWhiteSpace(track.Title)) return false;
        return string.Equals(track.Title.Trim(), TrackTitle, StringComparison.Ordinal);
    }

    public void Attach(MpvPlayer mpv, BridgeMessage command)
    {
        Reset();
        _mpv = mpv;
        _command = command;
        _plan = command.SubtitleTranslation;
        if (_plan == null
            || string.IsNullOrWhiteSpace(_plan.Key)
            || string.IsNullOrWhiteSpace(command.ApiOrigin)
            || string.IsNullOrWhiteSpace(command.ItemId)
            || string.IsNullOrWhiteSpace(command.MediaSourceId))
        {
            _plan = null;
            return;
        }

        _cts = new CancellationTokenSource();
        _enabled = command.SubtitleStreamIndex == -2;
        var safeKey = new string(_plan.Key.Take(16).Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrEmpty(safeKey)) safeKey = "live";
        Directory.CreateDirectory(_tempDir);
        _srtPath = Path.Combine(_tempDir, $"osm-ai-{safeKey}-{Environment.ProcessId}.srt");
    }

    public void OnFileLoaded()
    {
        _fileLoaded = true;
        if (!Active || _mpv == null) return;
        if (_cues.Count > 0)
        {
            SyncSrtToMpv(forceSelect: true);
        }
        else
        {
            _mpv.SetSubtitleTrack("no");
            if (!_loadingNoticeShown)
            {
                _loadingNoticeShown = true;
                _mpv.ShowOsd(_plan?.IsBitmap == true ? "正在识别并翻译图片字幕…" : "正在准备实时字幕翻译…", 2800);
            }
            if (!_loading && _cts != null && !_cts.IsCancellationRequested)
            {
                var startSec = _mpv.CurrentTime > 0 ? _mpv.CurrentTime : (_command?.StartTime ?? 0);
                _ = PollAsync(Math.Max(0, (long)Math.Round(startSec * 1000)), _generation, _cts.Token);
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (_plan == null || _disabledByServer)
        {
            _enabled = false;
            return;
        }
        _enabled = enabled;
        if (!enabled)
            return;

        if (_mpv != null && _fileLoaded)
        {
            var managedId = FindManagedTrackId();
            if (managedId != null)
            {
                _mpv.SetSubtitleTrack(managedId);
            }
            else if (_cues.Count > 0)
            {
                SyncSrtToMpv(forceSelect: true);
            }
            else
            {
                _mpv.SetSubtitleTrack("no");
                _mpv.ShowOsd(_plan.IsBitmap ? "正在识别并翻译图片字幕…" : "正在准备实时字幕翻译…", 2800);
            }
        }
        _lastRequestUtc = DateTime.MinValue;
        _retryAfterUtc = DateTime.MinValue;
    }

    public void OnTick(double currentTimeSec, bool seeking)
    {
        if (!Active || !_fileLoaded || _mpv == null || _cts == null || _cts.IsCancellationRequested || seeking)
            return;

        var subtitlePosSec = Math.Max(0, currentTimeSec - _mpv.SubtitleDelay);
        var posMs = (long)Math.Round(subtitlePosSec * 1000);
        var jumped = _lastPositionMs >= 0 && Math.Abs(posMs - _lastPositionMs) > 5000;
        _lastPositionMs = posMs;

        if (_complete && _trackAdded)
            return;

        var now = DateTime.UtcNow;
        if (_loading || now < _retryAfterUtc)
            return;

        var intervalMs = _cues.Count == 0 ? 1200 : 2000;
        if (jumped || (now - _lastRequestUtc).TotalMilliseconds >= intervalMs)
        {
            _ = PollAsync(posMs, _generation, _cts.Token);
        }
    }

    public void Reset()
    {
        _generation++;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _mpv = null;
        _command = null;
        _plan = null;
        _cues.Clear();
        _lastWrittenSrt = "";
        _enabled = false;
        _disabledByServer = false;
        _complete = false;
        _trackAdded = false;
        _fileLoaded = false;
        _loading = false;
        _loadingNoticeShown = false;
        _lastPositionMs = -1;
        _lastRequestUtc = DateTime.MinValue;
        _retryAfterUtc = DateTime.MinValue;
        CleanupSrtFile();
    }

    private void CleanupSrtFile()
    {
        var path = _srtPath;
        _srtPath = "";
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        try { if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp"); } catch { }
    }

    private async Task PollAsync(long positionMs, long gen, CancellationToken ct)
    {
        var cmd = _command;
        var plan = _plan;
        if (cmd == null || plan == null || ct.IsCancellationRequested) return;

        _loading = true;
        _lastRequestUtc = DateTime.UtcNow;
        try
        {
            var origin = cmd.ApiOrigin!.TrimEnd('/');
            var itemId = Uri.EscapeDataString(cmd.ItemId!);
            var sourceId = Uri.EscapeDataString(cmd.MediaSourceId!);
            var sessionId = Uri.EscapeDataString(cmd.SessionId ?? "");
            var url = $"{origin}/api/tv/Items/{itemId}/{sourceId}/SubtitleTranslation?PlaySessionId={sessionId}";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(cmd.UserAgent))
                req.Headers.TryAddWithoutValidation("User-Agent", cmd.UserAgent.Trim());
            req.Headers.TryAddWithoutValidation("X-Emby-Client", "OSM Player");
            req.Headers.TryAddWithoutValidation("X-Emby-Device-Name", Environment.MachineName);
            req.Headers.TryAddWithoutValidation("X-Emby-Device-Id", string.IsNullOrWhiteSpace(cmd.ClientId) ? $"osm-player-{Environment.MachineName}" : cmd.ClientId);
            req.Headers.TryAddWithoutValidation("X-Emby-Version", "0.2.16");
            var token = cmd.Token;
            if (string.IsNullOrWhiteSpace(token) && cmd.Headers != null)
                cmd.Headers.TryGetValue("X-Emby-Token", out token);
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.TryAddWithoutValidation("X-Emby-Token", token);
            if (cmd.Headers != null)
            {
                foreach (var kv in cmd.Headers)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    if (kv.Key.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase)
                        || kv.Key.Equals("X-Emby-Client", StringComparison.OrdinalIgnoreCase)
                        || kv.Key.Equals("X-Emby-Device-Name", StringComparison.OrdinalIgnoreCase)
                        || kv.Key.Equals("X-Emby-Device-Id", StringComparison.OrdinalIgnoreCase)
                        || kv.Key.Equals("X-Emby-Version", StringComparison.OrdinalIgnoreCase))
                        continue;
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }

            var body = new Dictionary<string, object?>
            {
                ["key"] = plan.Key,
                ["position"] = positionMs,
                ["cues"] = Array.Empty<object>(),
                ["server_extract"] = true,
            };
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                WriteDiag($"[HTTP-ERR] status={(int)resp.StatusCode} item={cmd.ItemId} source={cmd.MediaSourceId} pos={positionMs}");
                _uiInvoke(() =>
                {
                    if (gen == _generation)
                        _retryAfterUtc = DateTime.UtcNow.AddSeconds(3);
                });
                return;
            }

            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<TranslationResponse>(raw);
            if (parsed == null) return;
            WriteDiag($"[OK] item={cmd.ItemId} enabled={parsed.Enabled} complete={parsed.Complete} cues={parsed.Cues?.Count ?? 0} pos={positionMs}");

            _uiInvoke(() =>
            {
                if (gen != _generation || _cts == null || _cts.IsCancellationRequested) return;
                if (!parsed.Enabled)
                {
                    _disabledByServer = true;
                    _enabled = false;
                    return;
                }
                if (!string.IsNullOrWhiteSpace(parsed.Key) && !string.Equals(parsed.Key, plan.Key, StringComparison.Ordinal))
                {
                    _disabledByServer = true;
                    _enabled = false;
                    return;
                }
                _complete = parsed.Complete;
                var changed = false;
                if (parsed.Cues != null)
                {
                    foreach (var cue in parsed.Cues)
                    {
                        if (cue.End <= cue.Start || string.IsNullOrWhiteSpace(cue.Text))
                            continue;
                        var key = (cue.Start, cue.End);
                        var text = cue.Text.Trim();
                        if (!_cues.TryGetValue(key, out var existing) || !string.Equals(existing, text, StringComparison.Ordinal))
                        {
                            _cues[key] = text;
                            changed = true;
                        }
                    }
                }
                if ((changed || (_cues.Count > 0 && !_trackAdded)) && Active && _fileLoaded)
                {
                    SyncSrtToMpv(forceSelect: !_trackAdded);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Expected on session switch or stop.
        }
        catch
        {
            _uiInvoke(() =>
            {
                if (gen == _generation)
                    _retryAfterUtc = DateTime.UtcNow.AddSeconds(3);
            });
        }
        finally
        {
            _uiInvoke(() =>
            {
                if (gen == _generation)
                    _loading = false;
            });
        }
    }

    private string? FindManagedTrackId()
    {
        if (_mpv == null) return null;
        foreach (var track in _mpv.Tracks)
        {
            if (string.Equals(track.Type, "sub", StringComparison.OrdinalIgnoreCase) && IsManagedTrack(track))
                return track.Id.ToString(CultureInfo.InvariantCulture);
        }
        return null;
    }

    private void SyncSrtToMpv(bool forceSelect)
    {
        if (_mpv == null || string.IsNullOrWhiteSpace(_srtPath) || _cues.Count == 0)
            return;

        var srt = RenderSrt();
        if (string.IsNullOrWhiteSpace(srt))
            return;

        var contentChanged = !string.Equals(srt, _lastWrittenSrt, StringComparison.Ordinal);
        if (contentChanged)
        {
            try
            {
                Directory.CreateDirectory(_tempDir);
                var tmp = _srtPath + ".tmp";
                File.WriteAllText(tmp, srt, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                File.Move(tmp, _srtPath, overwrite: true);
                _lastWrittenSrt = srt;
            }
            catch
            {
                return;
            }
        }

        if (!_trackAdded)
        {
            _trackAdded = true;
            _mpv.AddExternalSubtitle(_srtPath, TrackTitle, "chi", select: Active);
        }
        else
        {
            var managedId = FindManagedTrackId();
            if (contentChanged)
                _mpv.ReloadSubtitleTrack(managedId);
            if (forceSelect && Active && managedId != null)
                _mpv.SetSubtitleTrack(managedId);
        }
    }

    private string RenderSrt()
    {
        var sb = new StringBuilder(_cues.Count * 64);
        var idx = 0;
        foreach (var kv in _cues)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            idx++;
            sb.Append(idx).Append("\r\n");
            sb.Append(FormatStamp(kv.Key.Start)).Append(" --> ").Append(FormatStamp(kv.Key.End)).Append("\r\n");
            sb.Append(kv.Value.Replace("\r\n", "\n").Replace("\n", "\r\n")).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    private static string FormatStamp(long ms)
    {
        if (ms < 0) ms = 0;
        var milli = ms % 1000;
        var totalSec = ms / 1000;
        var sec = totalSec % 60;
        var totalMin = totalSec / 60;
        var min = totalMin % 60;
        var hours = totalMin / 60;
        return $"{hours:00}:{min:00}:{sec:00},{milli:000}";
    }

    private static void WriteDiag(string line)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSM-Player");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "last-subtitle-translation.log");
            var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}";
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 128 * 1024)
                File.WriteAllText(path, text);
            else
                File.AppendAllText(path, text);
        }
        catch { }
    }

    public void Dispose()
    {
        Reset();
        _http.Dispose();
    }

    private sealed class TranslationResponse
    {
        [JsonPropertyName("Enabled")]
        public bool Enabled { get; set; }

        [JsonPropertyName("Key")]
        public string? Key { get; set; }

        [JsonPropertyName("Complete")]
        public bool Complete { get; set; }

        [JsonPropertyName("Cues")]
        public List<TranslatedCue>? Cues { get; set; }
    }

    private sealed class TranslatedCue
    {
        [JsonPropertyName("start")]
        public long Start { get; set; }

        [JsonPropertyName("end")]
        public long End { get; set; }

        [JsonPropertyName("text")]
        public string? Text { get; set; }
    }
}
