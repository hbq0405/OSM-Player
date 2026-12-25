using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class ServerRelayClient : IDisposable
{
    private readonly AppSettings _settings;
    private readonly PlayerForm? _player;
    private readonly HttpClient _http;
    private readonly object _lock = new();
    private readonly Dictionary<string, (CancellationTokenSource Cts, string Token)> _workers = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer? _stateTimer;
    private PairedServerEntry? _activeSource;
    private volatile bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public int ConnectedCount
    {
        get
        {
            lock (_lock) return _workers.Count;
        }
    }

    public event Action? StatusChanged;

    public ServerRelayClient(AppSettings settings, PlayerForm player)
        : this(settings, player, handler: null)
    {
    }

    internal ServerRelayClient(AppSettings settings, PlayerForm? player, HttpMessageHandler? handler)
    {
        _settings = settings;
        _player = player;

        if (handler != null)
        {
            _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        }
        else
        {
            var defaultHandler = new HttpClientHandler();
            if (settings.AllowInsecureTls)
                defaultHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            _http = new HttpClient(defaultHandler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        }

        if (_player != null)
        {
            _player.ActionRequested += OnPlayerAction;
            _stateTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            _stateTimer.Tick += (_, _) => PushCurrentStateIfActive();
            _stateTimer.Start();
        }
    }

    public void StartSavedServers()
    {
        foreach (var entry in _settings.PairedServers.ToList())
            EnsureWorker(entry);
    }

    public bool PairAndConnect(string apiOrigin, string clientId, string token, bool forceRestart = true)
    {
        var origin = (apiOrigin ?? "").Trim().TrimEnd('/');
        var cid = (clientId ?? "").Trim();
        var tok = (token ?? "").Trim();
        if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(tok))
            return false;

        var entry = new PairedServerEntry { ApiOrigin = origin, ClientId = cid, Token = tok };
        _settings.UpsertPairedServer(origin, cid, tok);
        _activeSource = entry;
        EnsureWorker(entry, forceRestart: forceRestart);
        return true;
    }

    public bool MaybePairFromCommand(BridgeMessage command, bool forceRestart = false)
    {
        var token = command.Token;
        if (string.IsNullOrWhiteSpace(token) && command.Headers != null)
        {
            foreach (var kv in command.Headers)
            {
                if (kv.Key.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase))
                {
                    token = kv.Value;
                    break;
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(command.ApiOrigin) &&
            !string.IsNullOrWhiteSpace(command.ClientId) &&
            !string.IsNullOrWhiteSpace(token))
        {
            return PairAndConnect(command.ApiOrigin!, command.ClientId!, token!, forceRestart: forceRestart);
        }
        return false;
    }

    private void EnsureWorker(PairedServerEntry entry, bool forceRestart = false)
    {
        if (_disposed) return;
        var key = $"{entry.ApiOrigin}|{entry.ClientId}";
        CancellationTokenSource? oldCts = null;
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_disposed) return;
            if (_workers.TryGetValue(key, out var existing))
            {
                if (!forceRestart && string.Equals(existing.Token, entry.Token, StringComparison.Ordinal))
                    return;
                oldCts = existing.Cts;
            }
            cts = new CancellationTokenSource();
            _workers[key] = (cts, entry.Token);
        }
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
        }
        StatusChanged?.Invoke();
        _ = Task.Run(() => RunWorkerLoopAsync(key, entry, cts));
    }

    private async Task RunWorkerLoopAsync(string key, PairedServerEntry entry, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var delayMs = 1500;
        var ver = Uri.EscapeDataString(GitHubUpdater.CurrentVersion.ToString(3));

        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    var url = $"{entry.ApiOrigin.TrimEnd('/')}/api/tv/DesktopPlayer/Events?ClientId={Uri.EscapeDataString(entry.ClientId)}&Version={ver}&X-Emby-Token={Uri.EscapeDataString(entry.Token)}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    req.Headers.TryAddWithoutValidation("X-Emby-Token", entry.Token);

                    using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (res.StatusCode == HttpStatusCode.Unauthorized || res.StatusCode == HttpStatusCode.Forbidden)
                    {
                        // Stop spinning on expired token until browser re-pairs.
                        return;
                    }
                    res.EnsureSuccessStatusCode();
                    delayMs = 1500;

                    await using var stream = await res.Content.ReadAsStreamAsync(ct);
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    string eventName = "";
                    var dataBuilder = new StringBuilder();

                    while (!ct.IsCancellationRequested && !_disposed)
                    {
                        using var lineTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        lineTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                        var line = await reader.ReadLineAsync(lineTimeout.Token);
                        if (line == null) break;
                        if (line.Length == 0)
                        {
                            if (eventName == "command" && dataBuilder.Length > 0)
                            {
                                HandleIncomingCommand(entry, dataBuilder.ToString());
                            }
                            eventName = "";
                            dataBuilder.Clear();
                            continue;
                        }
                        if (line.StartsWith(':')) continue;
                        if (line.StartsWith("event:", StringComparison.Ordinal))
                            eventName = line[6..].Trim();
                        else if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            if (dataBuilder.Length > 0) dataBuilder.Append('\n');
                            dataBuilder.Append(line[5..].TrimStart());
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }
                catch
                {
                    try { await Task.Delay(delayMs, ct); } catch { return; }
                    delayMs = Math.Min(delayMs * 2, 10000);
                }
            }
        }
        finally
        {
            var removed = false;
            lock (_lock)
            {
                if (_workers.TryGetValue(key, out var current) && ReferenceEquals(current.Cts, cts))
                {
                    _workers.Remove(key);
                    removed = true;
                }
            }
            try { cts.Dispose(); } catch { }
            if (removed && !_disposed)
                StatusChanged?.Invoke();
        }
    }

    private void HandleIncomingCommand(PairedServerEntry source, string json)
    {
        try
        {
            var msg = JsonSerializer.Deserialize<BridgeMessage>(json, JsonOptions);
            if (msg == null || string.IsNullOrWhiteSpace(msg.Type)) return;

            if (_player == null || _player.IsDisposed || !_player.IsHandleCreated) return;
            _player.BeginInvoke(() =>
            {
                if (msg.Type.Equals("play", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(msg.Url))
                {
                    _activeSource = source;
                    _player.Play(msg);
                    PushCurrentStateIfActive();
                }
                else
                {
                    _player.UpdateControls(msg);
                }
            });
        }
        catch { }
    }

    private void OnPlayerAction(string type, string sessionId)
    {
        var source = _activeSource;
        if (source == null || _player == null || _disposed) return;
        var state = _player.CurrentSnapshot();
        _ = PostReportAsync(source, state, type, sessionId);
        if (type == "closed") _activeSource = null;
    }

    private void PushCurrentStateIfActive()
    {
        var source = _activeSource;
        if (source == null || _player == null || _disposed || !_player.IsPlayingActive) return;
        var state = _player.CurrentSnapshot();
        _ = PostReportAsync(source, state, null, null);
    }

    private async Task PostReportAsync(PairedServerEntry source, PlayerSnapshot state, string? eventType, string? sessionId)
    {
        var maxAttempts = string.IsNullOrEmpty(eventType) ? 1 : 3;
        var url = $"{source.ApiOrigin.TrimEnd('/')}/api/tv/DesktopPlayer/Report";
        var payload = new Dictionary<string, object?>
        {
            ["ClientId"] = source.ClientId,
            ["State"] = state,
            ["Event"] = string.IsNullOrEmpty(eventType) ? null : new { type = eventType, sessionId = sessionId ?? "" }
        };
        var body = JsonSerializer.Serialize(payload);

        for (var attempt = 0; attempt < maxAttempts && !_disposed; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.TryAddWithoutValidation("X-Emby-Token", source.Token);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var res = await _http.SendAsync(req, cts.Token);
                if (res.IsSuccessStatusCode ||
                    res.StatusCode == HttpStatusCode.Unauthorized ||
                    res.StatusCode == HttpStatusCode.Forbidden)
                {
                    return;
                }
            }
            catch
            {
                // Retry below for critical player actions like ended/next/prev.
            }

            if (attempt + 1 < maxAttempts && !_disposed)
            {
                try { await Task.Delay(attempt == 0 ? 350 : 900); } catch { return; }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_player != null)
            _player.ActionRequested -= OnPlayerAction;
        if (_stateTimer != null)
        {
            _stateTimer.Stop();
            _stateTimer.Dispose();
        }
        List<CancellationTokenSource> toCancel;
        lock (_lock)
        {
            toCancel = _workers.Values.Select(v => v.Cts).ToList();
            _workers.Clear();
        }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); } catch { }
        }
        _http.Dispose();
    }
}
