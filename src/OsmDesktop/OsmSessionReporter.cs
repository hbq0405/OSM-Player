using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class OsmSessionReporter : IDisposable
{
    private readonly HttpClient _http;
    private BridgeMessage? _active;
    private bool _started;
    private DateTime _lastProgress = DateTime.MinValue;

    public OsmSessionReporter(bool allowInsecureTls)
    {
        var handler = new HttpClientHandler();
        if (allowInsecureTls)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    public void Begin(BridgeMessage command)
    {
        if (!command.DirectReport || string.IsNullOrWhiteSpace(command.ApiOrigin) || string.IsNullOrWhiteSpace(command.ItemId))
        {
            _active = null;
            _started = false;
            return;
        }
        _active = command;
        _started = false;
        _lastProgress = DateTime.MinValue;
    }

    public void OnTick(double currentTime, double duration, bool paused)
    {
        if (_active == null) return;
        if (!_started && !paused)
        {
            _started = true;
            _lastProgress = DateTime.UtcNow;
            _ = PostEventAsync("", currentTime, duration, paused, false);
            return;
        }
        if (_started && (DateTime.UtcNow - _lastProgress).TotalSeconds >= 10)
        {
            _lastProgress = DateTime.UtcNow;
            _ = PostEventAsync("/Progress", currentTime, duration, paused, false);
        }
    }

    public void Stop(double currentTime, double duration, bool completed)
    {
        var target = _active;
        _active = null;
        _started = false;
        if (target == null) return;
        _ = PostEventForAsync(target, "/Stopped", currentTime, duration, true, completed);
    }

    private Task PostEventAsync(string suffix, double currentTime, double duration, bool paused, bool completed)
    {
        var target = _active;
        return target == null ? Task.CompletedTask : PostEventForAsync(target, suffix, currentTime, duration, paused, completed);
    }

    private async Task PostEventForAsync(BridgeMessage target, string suffix, double currentTime, double duration, bool paused, bool completed)
    {
        try
        {
            var origin = target.ApiOrigin!.TrimEnd('/');
            var url = $"{origin}/api/tv/Sessions/Playing{suffix}";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("X-Emby-Client", "OSM Player");
            req.Headers.TryAddWithoutValidation("X-Emby-Device-Name", Environment.MachineName);
            req.Headers.TryAddWithoutValidation("X-Emby-Device-Id", $"osm-player-{Environment.MachineName}");
            req.Headers.TryAddWithoutValidation("X-Emby-Version", "0.1.0");
            if (target.Headers != null)
            {
                foreach (var kv in target.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }

            var payload = new Dictionary<string, object?>
            {
                ["ItemId"] = target.ItemId,
                ["MediaSourceId"] = target.MediaSourceId ?? "",
                ["PlaySessionId"] = target.SessionId ?? "",
                ["TranscodeSessionId"] = "",
                ["PositionTicks"] = (long)Math.Round(Math.Max(0, currentTime) * 1e7),
                ["RunTimeTicks"] = (long)Math.Round(Math.Max(0, duration) * 1e7),
                ["AudioStreamIndex"] = target.AudioStreamIndex ?? -1,
                ["SubtitleStreamIndex"] = target.SubtitleStreamIndex ?? -1,
                ["IsPaused"] = paused,
                ["PlayMethod"] = "DirectPlay",
                ["CanSeek"] = true,
                ["DanmakuActive"] = false,
            };
            if (suffix == "/Stopped")
                payload["PlayedToCompletion"] = completed;

            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var _ = await _http.SendAsync(req);
        }
        catch
        {
            // Never disrupt local playback on transient network/reporting errors.
        }
    }

    public void Dispose() => _http.Dispose();
}
