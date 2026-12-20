using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace OsmDesktop;

internal sealed class MpvPlayer : IDisposable
{
    private readonly object _lock = new();
    private readonly object _clockLock = new();
    private double _clockAnchorSec;
    private long _clockAnchorStamp;
    private nint _handle;
    private Thread? _eventThread;
    private MpvBlurayStreamRegistry? _blurayStreams;
    private MpvHttpStreamRegistry? _httpStreams;
    private readonly List<string> _activeHttpSpecIds = new();
    private Dictionary<string, string>? _lastHeaders;
    private string _lastUserAgent = DefaultUserAgent;
    private volatile bool _disposing;

    public double CurrentTime { get; private set; }
    public double Duration { get; private set; }
    public bool Paused { get; private set; }
    public bool Buffering { get; private set; }
    public bool Seeking { get; private set; }
    public bool FileIsLoaded { get; private set; }
    public bool EofReached { get; private set; }
    public double Volume { get; private set; } = 100;
    public bool Muted { get; private set; }
    public double Speed { get; private set; } = 1.0;
    public int Rotation { get; private set; }
    public double SubtitleDelay { get; private set; }
    public double SubtitleScale { get; private set; } = 1.0;
    public string HwdecCurrent { get; private set; } = "";
    public string VideoCodec { get; private set; } = "";
    public string AudioCodec { get; private set; } = "";
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public double VideoAspect { get; private set; }
    public double VideoFps { get; private set; }

    public double DisplayAspectRatio
    {
        get
        {
            var raw = VideoAspect > 0.05
                ? VideoAspect
                : (VideoWidth > 0 && VideoHeight > 0 ? (double)VideoWidth / VideoHeight : 0);
            if (raw <= 0.05) return 0;
            return Rotation % 180 != 0 ? 1.0 / raw : raw;
        }
    }
    public long DroppedFrames { get; private set; }
    public long CacheSpeedBytesPerSec { get; private set; }
    public int AudioChannels { get; private set; }
    public int AudioSampleRate { get; private set; }
    public string ActiveAid { get; private set; } = "auto";
    public string ActiveSid { get; private set; } = "auto";
    public IReadOnlyList<MpvTrackInfo> Tracks { get; private set; } = Array.Empty<MpvTrackInfo>();

    public event Action? StateChanged;
    public event Action? FileLoaded;
    public event Action? TracksChanged;
    public event Action? PlaybackEnded;
    public event Action<string>? PlaybackError;

    private bool _eofFiredForCurrentFile;
    private long _fileGeneration;
    private long _executedLoadGen;
    private long _activePlaylistEntryId;
    private bool _awaitingStartFile;
    private bool _unpauseOnFileLoaded;

    private const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

    private static readonly string? LogPath = Environment.GetEnvironmentVariable("OSM_DESKTOP_LOG");
    private static void Log(string msg)
    {
        if (string.IsNullOrEmpty(LogPath)) return;
        try { File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}"); } catch { }
    }

    public MpvPlayer(nint windowHandle, bool allowInsecureTls = true, double initialVolume = 100, bool audioOnly = false)
    {
        Log($"ctor start wid={windowHandle} audioOnly={audioOnly}");
        MpvInterop.EnsureInitialized();
        Log("EnsureInitialized ok");

        _handle = MpvInterop.mpv_create();
        Log($"mpv_create handle={_handle}");
        if (_handle == 0)
            throw new InvalidOperationException("无法创建 libmpv 实例（mpv_create 返回空指针）");

        if (audioOnly)
        {
            SetOption("vo", "null");
            SetOption("vid", "no");
            SetOption("hr-seek", "yes");
            SetOption("audio-buffer", "0.5");
            SetOption("cache-pause-initial", "yes");
            SetOption("cache-pause-wait", "0.8");
            SetOption("demuxer-readahead-secs", "300");
        }
        else
        {
            SetOption("wid", windowHandle.ToInt64().ToString(CultureInfo.InvariantCulture));
            SetOption("vo", "gpu");
            SetOption("gpu-api", "d3d11");
            SetOption("hwdec", "auto-safe");
            SetOption("tone-mapping", "auto");
            SetOption("sub-auto", "no");
            SetOption("sid", "no");
            SetOption("sub-font-size", "46");
            SetOption("osd-font-size", "26");
            SetOption("osd-duration", "1600");
            SetOption("demuxer-readahead-secs", "60");
            SetOption("input-cursor", "no");
            SetOption("window-dragging", "no");
        }

        SetOption("keep-open", "yes");
        SetOption("keep-open-pause", "no");
        SetOption("reset-on-next-file", "pause");
        SetOption("osc", "no");
        SetOption("osd-bar", "no");
        SetOption("input-default-bindings", "no");
        SetOption("input-vo-keyboard", "no");
        SetOption("cursor-autohide", "no");
        SetOption("cache", "yes");
        SetOption("demuxer-max-bytes", audioOnly ? "128MiB" : "256MiB");
        SetOption("demuxer-max-back-bytes", audioOnly ? "64MiB" : "64MiB");
        // The pinned mpv enables curl by default. Its established reads have no
        // timeout and ignore stream-lavf-o, leaving a stalled response buffering
        // indefinitely. Use lavf for non-wrapped streams, and omit reconnect_streamed
        // because ffmpeg treats clean EOF on chunked 200 responses (e.g. Web.vtt)
        // as an error and loops reconnecting forever.
        SetOption("curl-enabled", "no");
        SetOption("network-timeout", "20");
        SetOption("stream-lavf-o", "reconnect=1,reconnect_delay_max=2");
        SetOption("audio-channels", "auto-safe");
        SetOption("tls-verify", allowInsecureTls ? "no" : "yes");
        SetOption("volume", Math.Clamp(initialVolume, 0, 150).ToString("0", CultureInfo.InvariantCulture));
        SetOption("volume-max", "150");
        SetOption("user-agent", DefaultUserAgent);

        Log("calling mpv_initialize");
        var init = MpvInterop.mpv_initialize(_handle);
        Log($"mpv_initialize={init}");
        if (init < 0)
        {
            var msg = MpvInterop.ErrorText(init);
            MpvInterop.mpv_terminate_destroy(_handle);
            _handle = 0;
            throw new InvalidOperationException($"libmpv 初始化失败：{msg} ({init})");
        }

        Volume = Math.Clamp(initialVolume, 0, 150);

        _httpStreams = new MpvHttpStreamRegistry(allowInsecureTls);
        var httpRc = _httpStreams.RegisterOn(_handle);
        Log($"mpv_stream_cb_add_ro(osmhttp)={httpRc}");

        if (!audioOnly)
        {
            _blurayStreams = new MpvBlurayStreamRegistry();
            var rc = _blurayStreams.RegisterOn(_handle);
            Log($"mpv_stream_cb_add_ro(osmbd)={rc}");
        }

        Observe("time-pos", MpvInterop.MpvFormatDouble);
        Observe("duration", MpvInterop.MpvFormatDouble);
        Observe("pause", MpvInterop.MpvFormatFlag);
        Observe("paused-for-cache", MpvInterop.MpvFormatFlag);
        Observe("seeking", MpvInterop.MpvFormatFlag);
        Observe("eof-reached", MpvInterop.MpvFormatFlag);
        Observe("volume", MpvInterop.MpvFormatDouble);
        Observe("mute", MpvInterop.MpvFormatFlag);
        Observe("speed", MpvInterop.MpvFormatDouble);
        Observe("audio-codec-name", MpvInterop.MpvFormatString);
        Observe("audio-params/channel-count", MpvInterop.MpvFormatInt64);
        Observe("audio-params/samplerate", MpvInterop.MpvFormatInt64);

        if (!audioOnly)
        {
            Observe("video-rotate", MpvInterop.MpvFormatInt64);
            Observe("sub-delay", MpvInterop.MpvFormatDouble);
            Observe("sub-scale", MpvInterop.MpvFormatDouble);
            Observe("aid", MpvInterop.MpvFormatString);
            Observe("sid", MpvInterop.MpvFormatString);
            Observe("hwdec-current", MpvInterop.MpvFormatString);
            Observe("video-codec", MpvInterop.MpvFormatString);
            Observe("video-params/w", MpvInterop.MpvFormatInt64);
            Observe("video-params/h", MpvInterop.MpvFormatInt64);
            Observe("video-params/aspect", MpvInterop.MpvFormatDouble);
            Observe("estimated-vf-fps", MpvInterop.MpvFormatDouble);
            Observe("frame-drop-count", MpvInterop.MpvFormatInt64);
            Observe("cache-speed", MpvInterop.MpvFormatInt64);
            Observe("track-list/count", MpvInterop.MpvFormatInt64);
        }

        _eventThread = new Thread(EventLoop)
        {
            Name = "OSM-libmpv-events",
            IsBackground = true
        };
        _eventThread.Start();
    }

    private void SetOption(string name, string value)
    {
        if (_handle == 0) return;
        MpvInterop.mpv_set_option_string(_handle, MpvInterop.ToUtf8Null(name), MpvInterop.ToUtf8Null(value));
    }

    private void Observe(string name, int format)
    {
        if (_handle == 0) return;
        MpvInterop.mpv_observe_property(_handle, 0, MpvInterop.ToUtf8Null(name), format);
    }

    public (double MediaSeconds, long StopwatchTicks) GetClockAnchor()
    {
        lock (_clockLock)
            return (_clockAnchorSec, _clockAnchorStamp);
    }

    private void UpdateClockAnchor(double seconds)
    {
        var stamp = Stopwatch.GetTimestamp();
        lock (_clockLock)
        {
            _clockAnchorSec = Math.Max(0, seconds);
            _clockAnchorStamp = stamp;
        }
    }

    public void Load(string url, Dictionary<string, string>? headers = null, double startTime = 0, double? speed = null, string? userAgent = null)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            var gen = Interlocked.Increment(ref _fileGeneration);
            _awaitingStartFile = true;
            _unpauseOnFileLoaded = true;
            _activePlaylistEntryId = 0;
            _eofFiredForCurrentFile = false;
            FileIsLoaded = false;
            EofReached = false;
            Seeking = false;
            CurrentTime = Math.Max(0, startTime);
            UpdateClockAnchor(CurrentTime);
            Duration = 0;
            Buffering = true;
            Paused = false;
            HwdecCurrent = "";
            VideoCodec = "";
            AudioCodec = "";
            VideoWidth = 0;
            VideoHeight = 0;
            VideoAspect = 0;
            CacheSpeedBytesPerSec = 0;
            AudioChannels = 0;

            var effectiveUa = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim();
            _lastUserAgent = effectiveUa;
            _lastHeaders = headers is { Count: > 0 }
                ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
                : null;
            CommandAsyncLocked("set", "user-agent", effectiveUa);

            if (headers is { Count: > 0 })
            {
                var formatted = string.Join(",", headers
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    .Select(kv => $"{kv.Key.Trim()}: {kv.Value.Trim()}"));
                CommandAsyncLocked("set", "http-header-fields", formatted);
            }
            else
            {
                CommandAsyncLocked("set", "http-header-fields", "");
            }

            CommandAsyncLocked("set", "start", startTime > 0.2 ? startTime.ToString("0.###", CultureInfo.InvariantCulture) : "none");
            CommandAsyncLocked("set", "sid", "no");
            if (speed is > 0.2 and <= 4.0)
            {
                Speed = speed.Value;
                CommandAsyncLocked("set", "speed", speed.Value.ToString("0.###", CultureInfo.InvariantCulture));
            }

            CancelActiveHttpSpecsLocked();
            var targetUrl = url;
            if (_httpStreams != null && MpvHttpStreamRegistry.ShouldWrapUrl(url))
            {
                targetUrl = _httpStreams.RegisterUrl(url, headers, effectiveUa, out var specId);
                _activeHttpSpecIds.Add(specId);
            }

            Log($"Load gen={gen} url={url} target={targetUrl}");
            CommandAsyncLocked((ulong)gen, "loadfile", targetUrl, "replace");
            CommandAsyncLocked("set", "pause", "no");
            Log("Load CommandAsyncLocked returned");
        }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            Interlocked.Increment(ref _fileGeneration);
            _awaitingStartFile = false;
            _unpauseOnFileLoaded = false;
            _activePlaylistEntryId = 0;
            _eofFiredForCurrentFile = true;
            FileIsLoaded = false;
            EofReached = false;
            Seeking = false;
            Buffering = false;
            Paused = true;
            CancelActiveHttpSpecsLocked();
            CommandAsyncLocked("stop");
        }
        StateChanged?.Invoke();
    }

    public void SetPaused(bool paused)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            _unpauseOnFileLoaded = !paused && _awaitingStartFile;
            Paused = paused;
            CommandAsyncLocked("set", "pause", paused ? "yes" : "no");
        }
    }

    public void TogglePause() => SetPaused(!Paused);

    public void SeekAbsolute(double seconds, bool exact = false)
    {
        var target = Math.Max(0, seconds);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            _eofFiredForCurrentFile = false;
            CommandAsyncLocked("seek", target.ToString("0.###", CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute");
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            _eofFiredForCurrentFile = false;
            CommandAsyncLocked("seek", deltaSeconds.ToString("0.###", CultureInfo.InvariantCulture), "relative");
        }
        ShowOsd(deltaSeconds >= 0 ? $"快进 {deltaSeconds:0} 秒" : $"快退 {Math.Abs(deltaSeconds):0} 秒");
    }

    public void SetVolumeSilent(double volume, bool muted)
    {
        var clamped = Math.Clamp(volume, 0, 150);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyDoubleLocked("volume", clamped);
            SetPropertyFlagLocked("mute", muted);
        }
    }

    public void SetSpeedSilent(double speed)
    {
        var clamped = Math.Clamp(speed, 0.25, 4.0);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyDoubleLocked("speed", clamped);
        }
        Speed = clamped;
    }

    public void SetVolume(double volume)
    {
        var clamped = Math.Clamp(Math.Round(volume), 0, 150);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyDoubleLocked("volume", clamped);
            if (clamped > 0 && Muted) SetPropertyFlagLocked("mute", false);
        }
        Volume = clamped;
        ShowOsd($"音量 {clamped:0}%");
    }

    public void ToggleMute()
    {
        var next = !Muted;
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyFlagLocked("mute", next);
        }
        Muted = next;
        ShowOsd(next ? "已静音" : $"音量 {Volume:0}%");
    }

    public void Rotate90()
    {
        var next = (Rotation + 90) % 360;
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyStringLocked("video-rotate", next.ToString(CultureInfo.InvariantCulture));
        }
        Rotation = next;
        ShowOsd($"画面旋转 {next}°");
    }

    public void AdjustSubtitleDelay(double deltaSeconds)
    {
        SetSubtitleDelay(Math.Round(SubtitleDelay + deltaSeconds, 2));
    }

    public void SetSubtitleDelay(double seconds)
    {
        var clamped = Math.Clamp(Math.Round(seconds, 2), -600, 600);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyDoubleLocked("sub-delay", clamped);
        }
        SubtitleDelay = clamped;
        var sign = clamped > 0 ? "+" : "";
        ShowOsd(clamped == 0 ? "字幕偏移已归零" : $"字幕偏移 {sign}{clamped:0.0} 秒");
    }

    public void SetSubtitleScale(double scale)
    {
        var clamped = Math.Clamp(Math.Round(scale, 2), 0.5, 2.0);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyDoubleLocked("sub-scale", clamped);
        }
        SubtitleScale = clamped;
        ShowOsd($"字幕大小 {Math.Round(clamped * 100)}%");
    }

    public void SetSpeed(double speed)
    {
        var clamped = Math.Clamp(speed, 0.25, 4.0);
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyDoubleLocked("speed", clamped);
        }
        Speed = clamped;
        ShowOsd($"倍速 {clamped:0.##}×");
    }

    public void SetAudioTrack(string aid)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyStringLocked("aid", string.IsNullOrWhiteSpace(aid) ? "auto" : aid);
        }
        RefreshTracks();
    }

    public void SetSubtitleTrack(string sid)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyStringLocked("sid", string.IsNullOrWhiteSpace(sid) ? "no" : sid);
        }
        RefreshTracks();
    }

    public void AddExternalSubtitle(string url, string title, string language, bool select)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            var targetUrl = url;
            if (_httpStreams != null && MpvHttpStreamRegistry.ShouldWrapUrl(url))
            {
                targetUrl = _httpStreams.RegisterUrl(url, _lastHeaders, _lastUserAgent, out var specId);
                _activeHttpSpecIds.Add(specId);
            }
            CommandAsyncLocked(
                "sub-add",
                targetUrl,
                select ? "select" : "auto",
                string.IsNullOrWhiteSpace(title) ? "外挂字幕" : title,
                string.IsNullOrWhiteSpace(language) ? "" : language);
        }
        RefreshTracks();
    }

    private void CancelActiveHttpSpecsLocked()
    {
        if (_httpStreams != null)
        {
            foreach (var id in _activeHttpSpecIds)
                _httpStreams.CancelSpec(id);
        }
        _activeHttpSpecIds.Clear();
    }

    public void ReloadSubtitleTrack(string? sid = null)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            if (string.IsNullOrWhiteSpace(sid))
                CommandAsyncLocked("sub-reload");
            else
                CommandAsyncLocked("sub-reload", sid);
        }
    }

    public void ShowOsd(string text, int durationMs = 1500)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            CommandAsyncLocked("show-text", text, durationMs.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void SetCursorAutohide(bool enabled)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            SetPropertyStringLocked("cursor-autohide", enabled ? "always" : "no");
        }
    }

    public void SetOsdOverlay(int id, string assEvents, int resX = 1280, int resY = 720)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            CommandAsyncLocked(
                "osd-overlay",
                id.ToString(CultureInfo.InvariantCulture),
                "ass-events",
                assEvents,
                resX.ToString(CultureInfo.InvariantCulture),
                resY.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void ClearOsdOverlay(int id)
    {
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            CommandAsyncLocked("osd-overlay", id.ToString(CultureInfo.InvariantCulture), "none", "");
        }
    }

    public void RefreshTracks()
    {
        string? raw;
        lock (_lock)
        {
            if (_handle == 0 || _disposing) return;
            raw = GetPropertyStringLocked("track-list");
        }
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            var parsed = JsonSerializer.Deserialize<List<MpvTrackInfo>>(raw) ?? new List<MpvTrackInfo>();
            Tracks = parsed;
            TracksChanged?.Invoke();
        }
        catch
        {
            // Ignore transient malformed track-list reads.
        }
    }

    private void SetPropertyStringLocked(string name, string value)
    {
        MpvInterop.mpv_set_property_string(_handle, MpvInterop.ToUtf8Null(name), MpvInterop.ToUtf8Null(value));
    }

    private void SetPropertyDoubleLocked(string name, double value)
    {
        var v = value;
        MpvInterop.mpv_set_property(_handle, MpvInterop.ToUtf8Null(name), MpvInterop.MpvFormatDouble, ref v);
    }

    private void SetPropertyFlagLocked(string name, bool value)
    {
        var v = value ? 1 : 0;
        MpvInterop.mpv_set_property(_handle, MpvInterop.ToUtf8Null(name), MpvInterop.MpvFormatFlag, ref v);
    }

    private string? GetPropertyStringLocked(string name)
    {
        var ptr = MpvInterop.mpv_get_property_string(_handle, MpvInterop.ToUtf8Null(name));
        if (ptr == 0) return null;
        try { return MpvInterop.PtrToUtf8(ptr); }
        finally { MpvInterop.mpv_free(ptr); }
    }

    private void CommandAsyncLocked(params string[] args) => CommandAsyncLocked(0, args);

    private void CommandAsyncLocked(ulong replyUserdata, params string[] args)
    {
        var ptrs = new nint[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var utf8 = MpvInterop.ToUtf8Null(args[i]);
                var mem = Marshal.AllocHGlobal(utf8.Length);
                Marshal.Copy(utf8, 0, mem, utf8.Length);
                ptrs[i] = mem;
            }
            ptrs[args.Length] = 0;
            MpvInterop.mpv_command_async(_handle, replyUserdata, ptrs);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != 0) Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }

    private void EventLoop()
    {
        while (!_disposing)
        {
            nint handle;
            lock (_lock) handle = _handle;
            if (handle == 0) break;

            var evPtr = MpvInterop.mpv_wait_event(handle, 0.25);
            if (evPtr == 0) continue;

            var ev = Marshal.PtrToStructure<MpvInterop.MpvEvent>(evPtr);
            switch (ev.EventId)
            {
                case MpvInterop.MpvEventNone:
                    break;

                case MpvInterop.MpvEventShutdown:
                    return;

                case MpvInterop.MpvEventCommandReply:
                    if (ev.ReplyUserdata != 0)
                    {
                        string? loadErr = null;
                        lock (_lock)
                        {
                            var replyGen = (long)ev.ReplyUserdata;
                            if (replyGen > _executedLoadGen)
                                _executedLoadGen = replyGen;
                            if (replyGen == Volatile.Read(ref _fileGeneration) && ev.Error < 0)
                            {
                                _awaitingStartFile = false;
                                _unpauseOnFileLoaded = false;
                                Buffering = false;
                                loadErr = $"播放失败：{MpvInterop.ErrorText(ev.Error)}";
                            }
                        }
                        if (loadErr != null)
                        {
                            PlaybackError?.Invoke(loadErr);
                            StateChanged?.Invoke();
                        }
                    }
                    break;

                case MpvInterop.MpvEventStartFile:
                {
                    var startEntryId = ev.Data != 0 ? Marshal.ReadInt64(ev.Data) : 0;
                    var accepted = false;
                    lock (_lock)
                    {
                        if (!_awaitingStartFile || _executedLoadGen >= Volatile.Read(ref _fileGeneration))
                        {
                            _activePlaylistEntryId = startEntryId;
                            _awaitingStartFile = false;
                            _eofFiredForCurrentFile = false;
                            FileIsLoaded = false;
                            EofReached = false;
                            Buffering = true;
                            accepted = true;
                        }
                    }
                    if (accepted) StateChanged?.Invoke();
                    break;
                }

                case MpvInterop.MpvEventFileLoaded:
                {
                    var accepted = false;
                    lock (_lock)
                    {
                        if (!_awaitingStartFile)
                        {
                            Buffering = false;
                            FileIsLoaded = true;
                            EofReached = false;
                            if (_unpauseOnFileLoaded)
                            {
                                _unpauseOnFileLoaded = false;
                                Paused = false;
                                CommandAsyncLocked("set", "pause", "no");
                            }
                            accepted = true;
                        }
                    }
                    if (accepted)
                    {
                        RefreshTracks();
                        FileLoaded?.Invoke();
                        StateChanged?.Invoke();
                    }
                    break;
                }

                case MpvInterop.MpvEventEndFile:
                {
                    var stale = false;
                    var fireEnded = false;
                    string? errMsg = null;
                    MpvInterop.MpvEventEndFileData end = default;
                    var hasData = ev.Data != 0;
                    if (hasData)
                        end = Marshal.PtrToStructure<MpvInterop.MpvEventEndFileData>(ev.Data);

                    lock (_lock)
                    {
                        if (_awaitingStartFile || (hasData && _activePlaylistEntryId != 0 && end.PlaylistEntryId != 0 && end.PlaylistEntryId != _activePlaylistEntryId))
                        {
                            stale = true;
                        }
                        else
                        {
                            Buffering = false;
                            if (hasData)
                            {
                                if (end.Reason == MpvInterop.MpvEndFileReasonError)
                                {
                                    errMsg = $"播放失败：{MpvInterop.ErrorText(end.Error)}";
                                }
                                else if (end.Reason == MpvInterop.MpvEndFileReasonEof && !_eofFiredForCurrentFile)
                                {
                                    _eofFiredForCurrentFile = true;
                                    fireEnded = true;
                                }
                            }
                        }
                    }

                    if (!stale)
                    {
                        if (errMsg != null) PlaybackError?.Invoke(errMsg);
                        else if (fireEnded) PlaybackEnded?.Invoke();
                        StateChanged?.Invoke();
                    }
                    break;
                }

                case MpvInterop.MpvEventPropertyChange:
                    if (ev.Data != 0)
                        HandlePropertyChange(Marshal.PtrToStructure<MpvInterop.MpvEventProperty>(ev.Data));
                    break;
            }
        }
    }

    private void HandlePropertyChange(MpvInterop.MpvEventProperty prop)
    {
        var name = MpvInterop.PtrToUtf8(prop.Name);
        var notify = true;
        bool awaitingStart;
        lock (_lock) awaitingStart = _awaitingStartFile;

        switch (name)
        {
            case "time-pos" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                if (awaitingStart) { notify = false; break; }
                CurrentTime = Marshal.PtrToStructure<double>(prop.Data);
                UpdateClockAnchor(CurrentTime);
                break;
            case "duration" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                if (awaitingStart) { notify = false; break; }
                Duration = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "pause" when prop.Format == MpvInterop.MpvFormatFlag && prop.Data != 0:
                if (awaitingStart) { notify = false; break; }
                Paused = Marshal.ReadInt32(prop.Data) != 0;
                break;
            case "paused-for-cache" when prop.Format == MpvInterop.MpvFormatFlag && prop.Data != 0:
                if (awaitingStart) { notify = false; break; }
                Buffering = Marshal.ReadInt32(prop.Data) != 0;
                break;
            case "seeking" when prop.Format == MpvInterop.MpvFormatFlag && prop.Data != 0:
                if (awaitingStart) { notify = false; break; }
                Seeking = Marshal.ReadInt32(prop.Data) != 0;
                break;
            case "eof-reached" when prop.Format == MpvInterop.MpvFormatFlag && prop.Data != 0:
            {
                if (awaitingStart) { notify = false; break; }
                var reached = Marshal.ReadInt32(prop.Data) != 0;
                var fireEnded = false;
                lock (_lock)
                {
                    if (_awaitingStartFile) { notify = false; break; }
                    EofReached = reached;
                    if (reached && FileIsLoaded && !_eofFiredForCurrentFile)
                    {
                        _eofFiredForCurrentFile = true;
                        fireEnded = true;
                    }
                }
                if (fireEnded)
                    PlaybackEnded?.Invoke();
                break;
            }
            case "volume" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                Volume = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "mute" when prop.Format == MpvInterop.MpvFormatFlag && prop.Data != 0:
                Muted = Marshal.ReadInt32(prop.Data) != 0;
                break;
            case "speed" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                Speed = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "video-rotate" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                Rotation = ((int)Marshal.ReadInt64(prop.Data) % 360 + 360) % 360;
                break;
            case "sub-delay" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                SubtitleDelay = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "sub-scale" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                SubtitleScale = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "aid" when prop.Format == MpvInterop.MpvFormatString && prop.Data != 0:
                ActiveAid = MpvInterop.PtrToUtf8(Marshal.ReadIntPtr(prop.Data));
                RefreshTracks();
                break;
            case "sid" when prop.Format == MpvInterop.MpvFormatString && prop.Data != 0:
                ActiveSid = MpvInterop.PtrToUtf8(Marshal.ReadIntPtr(prop.Data));
                RefreshTracks();
                break;
            case "hwdec-current" when prop.Format == MpvInterop.MpvFormatString && prop.Data != 0:
                HwdecCurrent = MpvInterop.PtrToUtf8(Marshal.ReadIntPtr(prop.Data));
                break;
            case "video-codec" when prop.Format == MpvInterop.MpvFormatString && prop.Data != 0:
                VideoCodec = MpvInterop.PtrToUtf8(Marshal.ReadIntPtr(prop.Data));
                break;
            case "audio-codec-name" when prop.Format == MpvInterop.MpvFormatString && prop.Data != 0:
                AudioCodec = MpvInterop.PtrToUtf8(Marshal.ReadIntPtr(prop.Data));
                break;
            case "video-params/w" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                VideoWidth = (int)Marshal.ReadInt64(prop.Data);
                break;
            case "video-params/h" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                VideoHeight = (int)Marshal.ReadInt64(prop.Data);
                break;
            case "video-params/aspect" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                VideoAspect = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "estimated-vf-fps" when prop.Format == MpvInterop.MpvFormatDouble && prop.Data != 0:
                VideoFps = Marshal.PtrToStructure<double>(prop.Data);
                break;
            case "frame-drop-count" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                DroppedFrames = Marshal.ReadInt64(prop.Data);
                break;
            case "cache-speed" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                CacheSpeedBytesPerSec = Math.Max(0, Marshal.ReadInt64(prop.Data));
                break;
            case "audio-params/channel-count" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                AudioChannels = (int)Marshal.ReadInt64(prop.Data);
                break;
            case "audio-params/samplerate" when prop.Format == MpvInterop.MpvFormatInt64 && prop.Data != 0:
                AudioSampleRate = (int)Marshal.ReadInt64(prop.Data);
                break;
            case "track-list/count":
                RefreshTracks();
                notify = false;
                break;
            default:
                notify = false;
                break;
        }

        if (notify) StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposing) return;
        _disposing = true;

        nint handle;
        lock (_lock) handle = _handle;

        if (handle != 0)
        {
            try { MpvInterop.mpv_wakeup(handle); } catch { }
        }

        try { _eventThread?.Join(1500); } catch { }

        lock (_lock)
        {
            if (_handle != 0)
            {
                var toDestroy = _handle;
                _handle = 0;
                try { MpvInterop.mpv_terminate_destroy(toDestroy); } catch { }
            }
        }
        _blurayStreams?.Dispose();
        _blurayStreams = null;
        _httpStreams?.Dispose();
        _httpStreams = null;
    }
}
