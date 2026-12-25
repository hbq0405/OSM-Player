using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsmDesktop;

internal sealed class LocalApiServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly PlayerForm _player;
    private readonly ServerRelayClient _relay;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _eventsLock = new();
    private readonly List<PlayerEventRecord> _events = new();
    private long _nextSeq;
    private Task? _loop;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public int Port { get; }
    public event Action? ExplicitPairSucceeded;

    public LocalApiServer(PlayerForm player, ServerRelayClient relay, int port)
    {
        _player = player;
        _relay = relay;
        Port = port;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _player.ActionRequested += RecordAction;
    }

    public void Start()
    {
        _listener.Start();
        _loop = Task.Run(() => ServeLoopAsync(_cts.Token));
    }

    private void RecordAction(string type, string sessionId)
    {
        lock (_eventsLock)
        {
            _events.Add(new PlayerEventRecord(++_nextSeq, type, sessionId));
            if (_events.Count > 64)
                _events.RemoveRange(0, _events.Count - 64);
        }
    }

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleContextAsync(ctx), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            ApplyCorsHeaders(req, res);
            if (req.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            var path = req.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? "";
            if (path == "/health" && req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                var healthInfo = await OnUiAsync(() => new
                {
                    playing = _player.IsPlayingActive,
                    danmakuBackend = _player.DanmakuBackend,
                    danmakuFps = _player.DanmakuFps
                });
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    engine = "libmpv",
                    platform = "windows",
                    version = GitHubUpdater.CurrentVersion.ToString(3),
                    healthInfo.playing,
                    healthInfo.danmakuBackend,
                    healthInfo.danmakuFps
                });
                return;
            }

            if (path == "/state" && req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                var sessionId = req.QueryString["sessionId"] ?? "";
                long.TryParse(req.QueryString["after"], out var afterSeq);
                var snapshot = await OnUiAsync(() => _player.CurrentSnapshot());
                List<PlayerEventRecord> pending;
                lock (_eventsLock)
                {
                    pending = _events
                        .Where(ev => ev.Seq > afterSeq && (string.IsNullOrEmpty(sessionId) || ev.SessionId == sessionId))
                        .ToList();
                }
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    state = snapshot,
                    events = pending
                });
                return;
            }

            if ((path == "/play" || path == "/command" || path == "/pair") && req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var message = JsonSerializer.Deserialize<BridgeMessage>(body, JsonOptions);
                if (message == null)
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "invalid_json" });
                    return;
                }

                if (path == "/pair" || message.Type.Equals("pair", StringComparison.OrdinalIgnoreCase))
                {
                    var paired = await OnUiAsync(() =>
                    {
                        var ok = _relay.MaybePairFromCommand(message, forceRestart: true);
                        if (ok)
                            ExplicitPairSucceeded?.Invoke();
                        return ok;
                    });
                    await WriteJsonAsync(res, 200, new { ok = true, paired });
                    return;
                }

                if (path == "/play" || message.Type.Equals("play", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(message.Url))
                    {
                        await WriteJsonAsync(res, 400, new { ok = false, error = "missing_url" });
                        return;
                    }
                    message.Type = "play";
                    await OnUiAsync(() =>
                    {
                        _relay.MaybePairFromCommand(message);
                        _player.Play(message);
                        return true;
                    });
                    await WriteJsonAsync(res, 200, new { ok = true, sessionId = message.SessionId ?? "" });
                    return;
                }

                await OnUiAsync(() => { _player.UpdateControls(message); return true; });
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            await WriteJsonAsync(res, 404, new { ok = false, error = "not_found" });
        }
        catch (Exception ex)
        {
            try { await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message }); } catch { }
        }
    }

    private Task<T> OnUiAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_player.IsDisposed || !_player.IsHandleCreated)
        {
            tcs.SetResult(func());
            return tcs.Task;
        }
        _player.BeginInvoke(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private static void ApplyCorsHeaders(HttpListenerRequest req, HttpListenerResponse res)
    {
        var origin = req.Headers["Origin"];
        res.Headers["Access-Control-Allow-Origin"] = string.IsNullOrWhiteSpace(origin) ? "*" : origin;
        res.Headers["Vary"] = "Origin";
        res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        res.Headers["Access-Control-Allow-Private-Network"] = "true";
        res.Headers["Cache-Control"] = "no-store";
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public void Dispose()
    {
        _player.ActionRequested -= RecordAction;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        try { _loop?.Wait(500); } catch { }
        _cts.Dispose();
    }

    private sealed record PlayerEventRecord(
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("sessionId")] string SessionId);
}
