using Microsoft.Win32;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string AutoStartRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartName = "OSM-Player";
    private static readonly TimeSpan PeriodicCheckInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PlayTriggeredCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MenuOpenCooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailedRetryCooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PairBalloonCooldown = TimeSpan.FromSeconds(3);

    private readonly AppSettings _settings;
    private readonly PlayerForm _player;
    private readonly ServerRelayClient _relay;
    private readonly LocalApiServer _server;
    private readonly GitHubUpdater _updater;
    private readonly UpdateToastForm _updateToast;
    private readonly System.Windows.Forms.Timer _updateCheckTimer;
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _defaultFullscreenItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _updateItem;
    private UpdateReleaseInfo? _availableUpdate;
    private string? _promptedTag;
    private bool _checkingUpdate;
    private bool _updating;
    private DateTime _lastPairBalloonUtc = DateTime.MinValue;

    public TrayApplicationContext(AppSettings settings, string? smokeMedia, string? smokeReport, BridgeMessage? initialCommand = null)
    {
        _settings = settings;
        _player = new PlayerForm(settings);
        _ = _player.Handle; // Create Win32 handle immediately so UI BeginInvoke works while hidden.

        _relay = new ServerRelayClient(settings, _player);
        _server = new LocalApiServer(_player, _relay, settings.ListenPort);
        _server.Start();

        _updater = new GitHubUpdater(settings);
        _updateToast = new UpdateToastForm();
        _updateToast.UpdateClicked += () => _ = OnUpdateMenuClickAsync();

        _player.UpdateRequested += () => _ = OnUpdateMenuClickAsync();
        _player.PlaybackStarted += OnPlaybackStarted;

        _updateCheckTimer = new System.Windows.Forms.Timer
        {
            Interval = (int)PeriodicCheckInterval.TotalMilliseconds
        };
        _updateCheckTimer.Tick += (_, _) => _ = CheckUpdateSilentlyAsync(initialDelayMs: 0, allowRetry: false);

        _icon = LoadOsmReelIcon();
        _player.Icon = _icon;
        _updateToast.Icon = _icon;

        _statusItem = new ToolStripMenuItem($"OSM 浮窗挂件 v{GitHubUpdater.CurrentVersion.ToString(3)}") { Enabled = false };
        _relay.StatusChanged += () =>
        {
            if (!_player.IsDisposed && _player.IsHandleCreated)
                _player.BeginInvoke(UpdateTrayStatus);
        };

        _defaultFullscreenItem = new ToolStripMenuItem("默认全屏")
        {
            Checked = settings.DefaultFullscreen,
            CheckOnClick = true
        };
        _defaultFullscreenItem.Click += (_, _) =>
        {
            _settings.DefaultFullscreen = _defaultFullscreenItem.Checked;
            _settings.Save();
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
        menu.Opening += (_, _) =>
        {
            _defaultFullscreenItem.Checked = _settings.DefaultFullscreen;
            if (!_settings.AutoCheckUpdates || _updating || _checkingUpdate || _availableUpdate != null) return;
            if (DateTime.UtcNow - _updater.LastCheckUtc >= MenuOpenCooldown)
                _ = CheckUpdateSilentlyAsync(initialDelayMs: 0, allowRetry: false);
        };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());

        var snapItem = new ToolStripMenuItem("重置到右下角");
        snapItem.Click += (_, _) => _player.SnapToBottomRight();
        menu.Items.Add(snapItem);

        var stopItem = new ToolStripMenuItem("停止并隐藏浮窗");
        stopItem.Click += (_, _) => _player.StopAndHide(notifyWeb: true);
        menu.Items.Add(stopItem);

        menu.Items.Add(_defaultFullscreenItem);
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
            Text = FormatTrayTooltip(null),
            ContextMenuStrip = menu,
            Visible = string.IsNullOrWhiteSpace(smokeMedia)
        };
        _trayIcon.DoubleClick += (_, _) =>
        {
            if (_player.Visible) _player.Activate();
        };
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (_availableUpdate != null && !_updating)
                _ = OnUpdateMenuClickAsync();
        };
        _server.ExplicitPairSucceeded += NotifyPairSucceeded;

        if (string.IsNullOrWhiteSpace(smokeMedia) && IsAutoStartEnabled())
            SetAutoStart(true); // Keep auto-start path synced if user moved OSM-Player.exe.

        if (!string.IsNullOrWhiteSpace(smokeMedia))
        {
            _ = RunSmokeAsync(smokeMedia, smokeReport);
        }
        else
        {
            _relay.StartSavedServers();
            if (initialCommand != null)
            {
                var isExplicitPair = initialCommand.Type.Equals("pair", StringComparison.OrdinalIgnoreCase);
                var paired = _relay.MaybePairFromCommand(initialCommand, forceRestart: isExplicitPair);
                if (isExplicitPair)
                {
                    if (paired)
                        NotifyPairSucceeded();
                }
                else if (!string.IsNullOrWhiteSpace(initialCommand.Url))
                {
                    _player.Play(initialCommand);
                }
            }
            UpdateTrayStatus();

            // Layer 2: Background cleanup of historical update packages and leftover temp archives.
            _ = CleanupOldUpdatePackagesOnStartupAsync();

            if (settings.AutoCheckUpdates)
            {
                _updateCheckTimer.Start();
                _ = CheckUpdateSilentlyAsync(initialDelayMs: 2000, allowRetry: true);
            }
        }
    }

    private async Task CleanupOldUpdatePackagesOnStartupAsync()
    {
        try
        {
            // Short delay avoids blocking startup and lets apply-update.ps1 finish its own handoff cleanup first.
            await Task.Delay(5000).ConfigureAwait(false);
            if (_player.IsDisposed || _updating) return;
            await Task.Run(() => _updater.CleanupOldUpdatePackages()).ConfigureAwait(false);
        }
        catch
        {
            // Startup cleanup is strictly best-effort and must never affect the tray host.
        }
    }

    private void OnPlaybackStarted()
    {
        if (!_settings.AutoCheckUpdates || _updating || _checkingUpdate) return;
        if (_availableUpdate != null)
        {
            _player.SetAvailableUpdate(_availableUpdate.TagName);
            return;
        }
        var elapsed = DateTime.UtcNow - _updater.LastCheckUtc;
        var cooldown = _updater.LastCheckSucceeded ? PlayTriggeredCooldown : FailedRetryCooldown;
        if (elapsed >= cooldown)
            _ = CheckUpdateSilentlyAsync(initialDelayMs: 1500, allowRetry: false);
    }

    private void UpdateTrayStatus()
    {
        var count = _relay.ConnectedCount;
        var suffix = count > 0 ? $" · 已配对 {count} 站（零弹窗）" : " · 就绪";
        _statusItem.Text = $"OSM 浮窗挂件 v{GitHubUpdater.CurrentVersion.ToString(3)}{suffix}";
    }

    private void NotifyPairSucceeded()
    {
        if (_player.IsDisposed) return;
        UpdateTrayStatus();
        if (!_trayIcon.Visible) return;

        var now = DateTime.UtcNow;
        if (now - _lastPairBalloonUtc < PairBalloonCooldown) return;
        _lastPairBalloonUtc = now;

        _trayIcon.ShowBalloonTip(
            3500,
            "OSM 浮窗挂件配对成功",
            "已完成同源信令配对，后续在浏览器播放不再弹出确认框。",
            ToolTipIcon.Info);
    }

    private static string FormatTrayTooltip(string? availableTag)
    {
        var cur = $"v{GitHubUpdater.CurrentVersion.ToString(3)}";
        var text = string.IsNullOrWhiteSpace(availableTag)
            ? $"OSM 浮窗硬解挂件 ({cur})"
            : $"OSM 浮窗硬解挂件 ({cur} · 有新版本 {availableTag})";
        return text.Length <= 63 ? text : text[..63];
    }

    private async Task CheckUpdateSilentlyAsync(int initialDelayMs, bool allowRetry)
    {
        if (_checkingUpdate || _updating) return;
        _checkingUpdate = true;
        try
        {
            if (initialDelayMs > 0)
                await Task.Delay(initialDelayMs);

            var retryDelays = allowRetry ? new[] { 0, 45_000, 120_000 } : new[] { 0 };
            UpdateReleaseInfo? release = null;
            for (var i = 0; i < retryDelays.Length; i++)
            {
                if (_player.IsDisposed || _updating) return;
                if (retryDelays[i] > 0)
                    await Task.Delay(retryDelays[i]);
                if (_player.IsDisposed || _updating) return;

                release = await _updater.CheckForUpdateAsync();
                if (release != null || _updater.LastCheckSucceeded)
                    break;
            }

            if (release == null || _player.IsDisposed) return;

            _availableUpdate = release;
            _player.BeginInvoke(() => NotifyAvailableUpdate(release));
        }
        catch
        {
            // Silent background check never crashes the tray host.
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    private void NotifyAvailableUpdate(UpdateReleaseInfo release)
    {
        if (_player.IsDisposed) return;

        _updateItem.Text = $"★ 发现新版本 {release.TagName} · 点击立即更新";
        _updateItem.Font = new Font(_updateItem.Font, FontStyle.Bold);
        _trayIcon.Text = FormatTrayTooltip(release.TagName);

        _player.SetAvailableUpdate(release.TagName);

        if (string.Equals(_promptedTag, release.TagName, StringComparison.OrdinalIgnoreCase))
            return;
        _promptedTag = release.TagName;

        _trayIcon.ShowBalloonTip(
            6000,
            $"OSM 浮窗挂件发现新版本 {release.TagName}",
            $"当前 v{GitHubUpdater.CurrentVersion.ToString(3)}，点击此提示或浮窗右上角按钮即可自动更新。",
            ToolTipIcon.Info);

        if (!_player.Visible)
            _updateToast.ShowForRelease(release.TagName, GitHubUpdater.CurrentVersion);
    }

    private async Task OnUpdateMenuClickAsync()
    {
        if (_updating) return;
        _updating = true;
        try
        {
            _updateToast.Hide();
            var release = _availableUpdate;
            if (release == null)
            {
                _updateItem.Text = "正在检查更新…";
                release = await _updater.CheckForUpdateAsync();
                if (release == null)
                {
                    _updateItem.Text = "检查更新 (GitHub)";
                    var msg = _updater.LastCheckSucceeded
                        ? $"当前 v{GitHubUpdater.CurrentVersion.ToString(3)} 已是最新版本。"
                        : $"暂时无法连接 GitHub（{_updater.LastError ?? "网络超时"}），支持从发布页手动安装。";
                    _trayIcon.ShowBalloonTip(3500, "OSM 浮窗挂件", msg, ToolTipIcon.Info);
                    return;
                }
                _availableUpdate = release;
            }

            _updateItem.Text = $"正在下载 {release.TagName}…";
            _player.SetUpdateDownloading(release.TagName);
            await _updater.DownloadAndApplyUpdateAsync(release);
            ExitThread();
        }
        catch (Exception ex)
        {
            _updateItem.Text = _availableUpdate != null
                ? $"★ 发现新版本 {_availableUpdate.TagName} · 重试更新"
                : "检查更新 (GitHub)";
            if (_availableUpdate != null)
                _player.SetAvailableUpdate(_availableUpdate.TagName);
            _trayIcon.ShowBalloonTip(4500, "自动更新失败", $"{ex.Message} 可点击「打开发布页」手动更新。", ToolTipIcon.Warning);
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
        var isHttpUrl = mediaPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || mediaPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var targetUrl = isHttpUrl ? mediaPath : Path.GetFullPath(mediaPath);
        using var http = Program.CreateLoopbackHttpClient(TimeSpan.FromSeconds(15));
        http.BaseAddress = new Uri($"http://127.0.0.1:{_settings.ListenPort}/");

        using var preflightReq = new HttpRequestMessage(HttpMethod.Options, "/play");
        preflightReq.Headers.Add("Origin", "https://osm.example.com");
        preflightReq.Headers.Add("Access-Control-Request-Private-Network", "true");
        using var preflightRes = await http.SendAsync(preflightReq);
        var pnaAllowed = preflightRes.Headers.TryGetValues("Access-Control-Allow-Private-Network", out var pnaVals)
            && pnaVals.Contains("true");

        var healthJson = await http.GetStringAsync("/health");
        var healthOk = healthJson.Contains("\"libmpv\"", StringComparison.Ordinal)
            && healthJson.Contains(GitHubUpdater.CurrentVersion.ToString(3), StringComparison.Ordinal);

        // Verify updater version & redirect parser
        var updaterParserOk = GitHubUpdater.ExtractTagFromRedirect("https://github.com/hbq0405/OSM-Player/releases/tag/v0.2.0") == "v0.2.0"
            && GitHubUpdater.TryParseNewerVersion("v9.9.9", GitHubUpdater.CurrentVersion, out _)
            && !GitHubUpdater.TryParseNewerVersion($"v{GitHubUpdater.CurrentVersion.ToString(3)}", GitHubUpdater.CurrentVersion, out _);

        var previewBifUrl = Environment.GetEnvironmentVariable("OSM_SMOKE_PREVIEW_BIF");
        var playBody = JsonSerializer.Serialize(new BridgeMessage
        {
            Type = "play",
            SessionId = "smoke-http-1",
            ItemId = "smoke-item",
            Title = isHttpUrl ? "Smoke Stream" : Path.GetFileName(targetUrl),
            Url = targetUrl,
            PreviewBifUrl = string.IsNullOrWhiteSpace(previewBifUrl) ? null : previewBifUrl,
            Headers = isHttpUrl ? new Dictionary<string, string> { ["X-Emby-Token"] = "smoke-secret-tok" } : null,
            StartTime = 0,
            HasPrev = false,
            HasNext = false
        });
        using var playRes = await http.PostAsync("/play", new StringContent(playBody, System.Text.Encoding.UTF8, "application/json"));
        var playOk = playRes.IsSuccessStatusCode;

        // Also exercise linkedAudio command when OSM_SMOKE_LINKED_AUDIO is set
        var linkedAudioPath = Environment.GetEnvironmentVariable("OSM_SMOKE_LINKED_AUDIO");
        var linkedAudioTested = false;
        var linkedAudioActiveSeen = false;
        if (!string.IsNullOrWhiteSpace(linkedAudioPath) && File.Exists(linkedAudioPath))
        {
            var laBody = JsonSerializer.Serialize(new BridgeMessage
            {
                Type = "linkedAudio",
                SessionId = "smoke-http-1",
                LinkedAudioAvailable = true,
                LinkedAudioEnabled = true,
                LinkedAudioStatus = "ready",
                Url = Path.GetFullPath(linkedAudioPath),
                LinkedAudioSharedTimeline = true,
                Notice = "已切换至音乐原声"
            });
            using var laRes = await http.PostAsync("/command", new StringContent(laBody, System.Text.Encoding.UTF8, "application/json"));
            linkedAudioTested = laRes.IsSuccessStatusCode;
        }

        double maxTime = 0, videoHostAspect = 0, videoSourceAspect = 0;
        string hwdec = "", videoCodec = "", audioCodec = "";
        int videoW = 0, videoH = 0, audioCh = 0;
        bool visible = false, topMost = false, framelessMini = false, aspectMatched = false, trueFullscreenVideo100Pct = false, returnedMini = false;
        var checkDefaultFullscreen = _settings.DefaultFullscreen;
        bool startedFullscreen = false;
        var checkFullscreenCursor = Environment.GetEnvironmentVariable("OSM_SMOKE_CHECK_FULLSCREEN_CURSOR") == "1";
        bool fullscreenCursorChecked = false, fullscreenOverlayHiddenAfterIdle = false, fullscreenCursorHiddenState = false, fullscreenCursorRestoredOnExit = false;
        bool cursorInsideFullscreen = false, fullscreenCursorHandleZeroWhileHidden = false, fullscreenCursorHandleNonZeroAfterRestore = false;
        long threadCursorVisible = -1, threadCursorHidden = -1, threadCursorAfterExit = -1;

        bool blurayDiscLoaded = false;
        int blurayPlaylistCount = 0, blurayChapterCount = 0;
        string blurayMainPlaylist = "";

        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
            var stateJson = await http.GetStringAsync("/state?sessionId=smoke-http-1");
            using var doc = JsonDocument.Parse(stateJson);
            var st = doc.RootElement.GetProperty("state");
            maxTime = Math.Max(maxTime, st.GetProperty("currentTime").GetDouble());
            if (st.TryGetProperty("linkedAudioActive", out var laProp) && laProp.GetBoolean())
                linkedAudioActiveSeen = true;

            if (_player.ActiveBlurayDisc != null)
            {
                blurayDiscLoaded = true;
                blurayPlaylistCount = _player.ActiveBlurayDisc.MenuPlaylists.Count;
                blurayMainPlaylist = _player.ActiveBlurayPlaylist?.FileName ?? "";
                blurayChapterCount = _player.ActiveBlurayPlaylist?.Chapters.Count ?? 0;
            }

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

            var linkedReady = !linkedAudioTested || (linkedAudioActiveSeen && maxTime >= 2.2);
            if (maxTime >= 0.8 && videoW > 0 && audioCh > 0 && linkedReady)
            {
                visible = _player.Visible;
                topMost = _player.TopMost && Win32WindowEffects.IsNativeTopMost(_player.Handle);
                videoSourceAspect = engine?.DisplayAspectRatio ?? ((double)videoW / videoH);
                var scr = Screen.FromControl(_player).Bounds;

                if (checkDefaultFullscreen)
                {
                    startedFullscreen = _player.IsFullscreen
                        && _player.Bounds == scr
                        && _player.VideoHostBounds.Width == scr.Width
                        && _player.VideoHostBounds.Height == scr.Height;
                    trueFullscreenVideo100Pct = startedFullscreen;
                }
                else
                {
                    framelessMini = _player.VideoHostBounds.Top == 0 && _player.VideoHostBounds.Left == 0 && _player.VideoHostBounds.Width == _player.ClientSize.Width;
                    videoHostAspect = _player.VideoHostBounds.Height > 0 ? (double)_player.VideoHostBounds.Width / _player.VideoHostBounds.Height : 0;
                    aspectMatched = videoSourceAspect > 0 && Math.Abs(videoHostAspect - videoSourceAspect) <= 0.08;

                    _player.SetFullscreen(true);
                    await Task.Delay(300);
                    trueFullscreenVideo100Pct = _player.IsFullscreen
                        && _player.Bounds == scr
                        && _player.VideoHostBounds.Width == scr.Width
                        && _player.VideoHostBounds.Height == scr.Height;
                }

                if (checkFullscreenCursor)
                {
                    fullscreenCursorChecked = true;
                    cursorInsideFullscreen = scr.Contains(Cursor.Position);
                    threadCursorVisible = GetCursor().ToInt64();
                    await Task.Delay(3100);
                    fullscreenOverlayHiddenAfterIdle = !_player.IsOverlayVisible;
                    fullscreenCursorHiddenState = _player.IsFullscreenCursorHidden;
                    threadCursorHidden = GetCursor().ToInt64();
                    fullscreenCursorHandleZeroWhileHidden = !cursorInsideFullscreen || threadCursorHidden == 0;
                }

                _player.SetFullscreen(false);
                await Task.Delay(checkDefaultFullscreen ? 350 : 250);
                returnedMini = !_player.IsFullscreen && _player.Visible && _player.VideoHostBounds.Top == 0;
                if (checkDefaultFullscreen)
                {
                    framelessMini = _player.VideoHostBounds.Top == 0 && _player.VideoHostBounds.Left == 0 && _player.VideoHostBounds.Width == _player.ClientSize.Width;
                    videoHostAspect = _player.VideoHostBounds.Height > 0 ? (double)_player.VideoHostBounds.Width / _player.VideoHostBounds.Height : 0;
                    aspectMatched = videoSourceAspect > 0 && Math.Abs(videoHostAspect - videoSourceAspect) <= 0.08;
                }
                if (checkFullscreenCursor)
                {
                    fullscreenCursorRestoredOnExit = !_player.IsFullscreenCursorHidden;
                    threadCursorAfterExit = GetCursor().ToInt64();
                    fullscreenCursorHandleNonZeroAfterRestore = !cursorInsideFullscreen || threadCursorAfterExit != 0;
                }

                // Re-enter fullscreen right before stop to verify closing directly from fullscreen leaves no shell behind.
                _player.SetFullscreen(true);
                await Task.Delay(150);
                break;
            }
        }

        var nextMediaPath = Environment.GetEnvironmentVariable("OSM_SMOKE_NEXT_MEDIA");
        var autoAdvanceTested = !string.IsNullOrWhiteSpace(nextMediaPath) && File.Exists(nextMediaPath);
        var autoAdvanceEndedSeen = false;
        var autoAdvanceNextPlaying = false;
        double autoAdvanceNextMaxTime = 0;
        if (autoAdvanceTested)
        {
            _player.SetFullscreen(false);
            var eofDeadline = DateTime.UtcNow.AddSeconds(8);
            long seenSeq = 0;
            while (DateTime.UtcNow < eofDeadline)
            {
                await Task.Delay(120);
                var stJson = await http.GetStringAsync($"/state?sessionId=smoke-http-1&after={seenSeq}");
                using var doc = JsonDocument.Parse(stJson);
                if (doc.RootElement.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ev in evs.EnumerateArray())
                    {
                        if (ev.TryGetProperty("seq", out var sq)) seenSeq = Math.Max(seenSeq, sq.GetInt64());
                        if (ev.TryGetProperty("type", out var tp) && tp.GetString() == "ended")
                            autoAdvanceEndedSeen = true;
                    }
                }
                if (autoAdvanceEndedSeen) break;
            }

            if (autoAdvanceEndedSeen)
            {
                var nextUrl = Path.GetFullPath(nextMediaPath!);
                var nextPlayBody = JsonSerializer.Serialize(new BridgeMessage
                {
                    Type = "play",
                    SessionId = "smoke-http-2",
                    ItemId = "smoke-item-2",
                    Title = Path.GetFileName(nextUrl),
                    Url = nextUrl,
                    StartTime = 0,
                    HasPrev = true,
                    HasNext = false
                });
                using var nextPlayRes = await http.PostAsync("/play", new StringContent(nextPlayBody, System.Text.Encoding.UTF8, "application/json"));
                if (nextPlayRes.IsSuccessStatusCode)
                {
                    var nextDeadline = DateTime.UtcNow.AddSeconds(8);
                    while (DateTime.UtcNow < nextDeadline)
                    {
                        await Task.Delay(120);
                        var stJson = await http.GetStringAsync("/state?sessionId=smoke-http-2");
                        using var doc = JsonDocument.Parse(stJson);
                        var st = doc.RootElement.GetProperty("state");
                        var sid = st.GetProperty("sessionId").GetString() ?? "";
                        var paused = st.GetProperty("paused").GetBoolean();
                        var cur = st.GetProperty("currentTime").GetDouble();
                        if (sid == "smoke-http-2")
                        {
                            autoAdvanceNextMaxTime = Math.Max(autoAdvanceNextMaxTime, cur);
                            if (!paused && autoAdvanceNextMaxTime >= 0.8)
                            {
                                autoAdvanceNextPlaying = true;
                                break;
                            }
                        }
                    }
                }
            }
        }

        var previewBifFrames = _player.PreviewBifFrameCount;
        var stopSessionId = autoAdvanceTested && autoAdvanceEndedSeen ? "smoke-http-2" : "smoke-http-1";
        using var stopRes = await http.PostAsync("/command",
            new StringContent($"{{\"type\":\"stop\",\"sessionId\":\"{stopSessionId}\"}}", System.Text.Encoding.UTF8, "application/json"));
        var stopOk = stopRes.IsSuccessStatusCode && !_player.Visible && !_player.IsOverlayVisible && !_player.IsFullscreen;

        var linkedHardSeeks = _player.LinkedAudioHardSeekCount;
        var ok = pnaAllowed && healthOk && updaterParserOk && playOk && stopOk
            && maxTime >= 0.8 && videoW > 0 && audioCh > 0 && visible && topMost && framelessMini && aspectMatched
            && trueFullscreenVideo100Pct && returnedMini
            && (!checkDefaultFullscreen || startedFullscreen)
            && (!fullscreenCursorChecked || (fullscreenOverlayHiddenAfterIdle && fullscreenCursorHiddenState && fullscreenCursorHandleZeroWhileHidden && fullscreenCursorRestoredOnExit && fullscreenCursorHandleNonZeroAfterRestore))
            && (!linkedAudioTested || (linkedAudioActiveSeen && linkedHardSeeks <= 1))
            && (!autoAdvanceTested || (autoAdvanceEndedSeen && autoAdvanceNextPlaying));

        var report = new
        {
            ok,
            elapsedMs = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            pnaAllowed,
            healthOk,
            updaterParserOk,
            playOk,
            stopOk,
            linkedAudioTested,
            linkedAudioActiveSeen,
            linkedHardSeeks,
            autoAdvanceTested,
            autoAdvanceEndedSeen,
            autoAdvanceNextPlaying,
            autoAdvanceNextMaxTime = Math.Round(autoAdvanceNextMaxTime, 3),
            maxTime = Math.Round(maxTime, 3),
            videoCodec,
            audioCodec,
            hwdec,
            videoWidth = videoW,
            videoHeight = videoH,
            videoSourceAspect = Math.Round(videoSourceAspect, 3),
            videoHostAspect = Math.Round(videoHostAspect, 3),
            aspectMatched,
            audioChannels = audioCh,
            visible,
            topMost,
            framelessMini,
            trueFullscreenVideo100Pct,
            returnedMini,
            checkDefaultFullscreen,
            startedFullscreen,
            fullscreenCursorChecked,
            cursorInsideFullscreen,
            fullscreenOverlayHiddenAfterIdle,
            fullscreenCursorHiddenState,
            fullscreenCursorHandleZeroWhileHidden,
            fullscreenCursorRestoredOnExit,
            fullscreenCursorHandleNonZeroAfterRestore,
            threadCursorVisible,
            threadCursorHidden,
            threadCursorAfterExit,
            blurayDiscLoaded,
            blurayPlaylistCount,
            blurayMainPlaylist,
            blurayChapterCount,
            previewBifFrames
        };

        if (!string.IsNullOrWhiteSpace(reportPath))
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

        Environment.ExitCode = report.ok ? 0 : 1;
        ExitThread();
    }

    [DllImport("user32.dll")]
    private static extern nint GetCursor();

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

    private static Icon LoadOsmReelIcon()
    {
        try
        {
            using var stream = typeof(TrayApplicationContext).Assembly.GetManifestResourceStream("OsmDesktop.osm-reel.ico");
            if (stream != null)
                return new Icon(stream, new Size(32, 32));
        }
        catch { }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return extracted;
            }
        }
        catch { }

        // Vector fallback: exact OSM film reel (etkn-logo.svg, #6377da)
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        var s = 32f / 24f;
        using var path = new GraphicsPath(FillMode.Alternate);
        path.AddEllipse(1.5f * s, 1.5f * s, 21f * s, 21f * s);
        foreach (var (cx, cy) in new[] { (12.0f, 6.55f), (17.18f, 10.32f), (15.20f, 16.41f), (8.80f, 16.41f), (6.82f, 10.32f) })
            path.AddEllipse((cx - 2.05f) * s, (cy - 2.05f) * s, 4.1f * s, 4.1f * s);
        path.AddEllipse(10.85f * s, 10.85f * s, 2.3f * s, 2.3f * s);
        using var brush = new SolidBrush(Color.FromArgb(0x63, 0x77, 0xda));
        g.FillPath(brush, path);
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void ExitThreadCore()
    {
        _updateCheckTimer.Stop();
        _updateCheckTimer.Dispose();
        _updateToast.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _server.ExplicitPairSucceeded -= NotifyPairSucceeded;
        _updater.Dispose();
        _server.Dispose();
        _relay.Dispose();
        _player.Shutdown();
        _player.Dispose();
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
