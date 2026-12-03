using System.Diagnostics;

namespace OsmDesktop;

internal readonly record struct LinkedCue(double Position, double VideoGain);

internal sealed class LinkedAudioSyncController : IDisposable
{
    private const double FadeDurationSeconds = 0.24;
    private const double SoftSyncDeadzoneSeconds = 0.08;
    private const double HardSeekThresholdSeconds = 0.85;
    private const int SeekCooldownMs = 1200;
    private const int PostSeekSettleMs = 650;

    private readonly AppSettings _settings;
    private readonly Action<string, int> _showOsd;
    private readonly Action _stateChanged;

    private MpvPlayer? _audio;
    private string _loadedUrl = "";
    private Dictionary<string, string>? _headers;
    private string? _userAgent;
    private double _audioDuration;
    private bool _sharedTimeline;
    private List<double[]> _segments = new();

    private double _videoGain = 1.0;
    private double _targetVideoGain = 1.0;
    private long _lastTickStamp;
    private long _lastSeekStamp;
    private double _appliedVideoVol = -1;
    private bool _appliedVideoMuted;
    private double _appliedAudioVol = -1;
    private bool _appliedAudioMuted = true;
    private double _appliedAudioSpeed = 1.0;
    private bool _failed;
    private bool _disposed;

    public bool Available { get; private set; }
    public bool Enabled { get; private set; }
    public bool Busy { get; private set; }
    public bool Ready { get; private set; }
    public bool Active { get; private set; }
    public int HardSeekCount { get; private set; }
    public string AudioCodec => _audio?.AudioCodec ?? "";
    public int AudioChannels => _audio?.AudioChannels ?? 0;
    public int AudioSampleRate => _audio?.AudioSampleRate ?? 0;

    public LinkedAudioSyncController(AppSettings settings, Action<string, int> showOsd, Action stateChanged)
    {
        _settings = settings;
        _showOsd = showOsd;
        _stateChanged = stateChanged;
    }

    public static LinkedCue? EvaluateCue(IReadOnlyList<double[]> segments, bool sharedTimeline, double at)
    {
        if (double.IsNaN(at) || double.IsInfinity(at) || at < 0) return null;
        if (sharedTimeline) return new LinkedCue(at, 0.0);
        if (segments.Count == 0) return null;

        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.Length < 3) continue;
            var start = seg[0];
            var end = seg[1];
            var video = seg[2];
            if (at >= video && at < video + (end - start))
                return new LinkedCue(at - video + start, 0.0);
        }

        for (var i = 1; i < segments.Count; i++)
        {
            var prev = segments[i - 1];
            var next = segments[i];
            if (prev.Length < 3 || next.Length < 3) continue;
            var start = prev[0];
            var end = prev[1];
            var video = prev[2];
            var nextStart = next[0];
            var nextVideo = next[2];
            var videoEnd = video + (end - start);
            if (at < videoEnd || at >= nextVideo) continue;

            var videoGap = nextVideo - videoEnd;
            var musicGap = nextStart - end;
            if (musicGap <= 0 || Math.Abs(musicGap - videoGap) > 0.002) return null;

            var edge = Math.Min(at - videoEnd, nextVideo - at);
            var pos = end + (at - videoEnd) * musicGap / videoGap;
            var gain = 0.4 * Math.Min(1.0, edge / 0.18);
            return new LinkedCue(pos, gain);
        }

        return null;
    }

    public void Reset(MpvPlayer? video, double masterVolume, bool masterMuted)
    {
        Available = false;
        Enabled = false;
        Busy = false;
        Ready = false;
        Active = false;
        HardSeekCount = 0;
        _failed = false;
        _loadedUrl = "";
        _headers = null;
        _userAgent = null;
        _audioDuration = 0;
        _sharedTimeline = false;
        _segments.Clear();
        _videoGain = 1.0;
        _targetVideoGain = 1.0;
        _lastTickStamp = 0;
        _lastSeekStamp = 0;
        _appliedVideoVol = -1;
        _appliedAudioVol = -1;
        _appliedAudioSpeed = 1.0;

        _audio?.Stop();
        ApplyOutputVolumes(video, masterVolume, masterMuted, force: true);
        _stateChanged();
    }

    public void SetEnabledByUser(bool enabled, MpvPlayer? video, double masterVolume, bool masterMuted)
    {
        if (!Available) return;
        if (!enabled)
        {
            Enabled = false;
            Busy = false;
            RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
            _showOsd("已切回 MV 原声", 1600);
            _stateChanged();
            return;
        }

        _failed = false;
        Enabled = true;
        if (Ready && !string.IsNullOrWhiteSpace(_loadedUrl))
        {
            Busy = false;
            _showOsd("已切换至音乐原声", 1800);
            Tick(video, masterVolume, masterMuted);
        }
        else
        {
            Busy = true;
            _showOsd("正在准备音乐原声…", 2600);
        }
        _stateChanged();
    }

    public void ApplyCommand(BridgeMessage msg, MpvPlayer? video, double masterVolume, bool masterMuted)
    {
        if (_disposed) return;

        if (msg.LinkedAudioAvailable.HasValue)
            Available = msg.LinkedAudioAvailable.Value;

        var status = (msg.LinkedAudioStatus ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(msg.Notice))
            _showOsd(msg.Notice!, status is "preparing" or "aligning" ? 3000 : 2200);

        if (status is "preparing" or "aligning")
        {
            Enabled = msg.LinkedAudioEnabled ?? true;
            Busy = true;
            _stateChanged();
            return;
        }

        if (status is "unavailable" or "error")
        {
            Enabled = false;
            Busy = false;
            Ready = false;
            RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
            _stateChanged();
            return;
        }

        if (status == "ready" && !string.IsNullOrWhiteSpace(msg.Url))
        {
            _failed = false;
            Busy = false;
            _sharedTimeline = msg.LinkedAudioSharedTimeline == true;
            _segments = msg.LinkedAudioSegments?.Where(s => s is { Length: >= 3 }).ToList() ?? new List<double[]>();
            _audioDuration = msg.Duration > 0 ? msg.Duration : 0;
            _headers = msg.Headers;
            _userAgent = msg.UserAgent;
            Ready = _sharedTimeline || _segments.Count > 0;
            Enabled = (msg.LinkedAudioEnabled ?? true) && Ready;

            if (Ready && !string.Equals(_loadedUrl, msg.Url, StringComparison.Ordinal))
            {
                EnsureAudioEngine();
                _loadedUrl = msg.Url!;
                var initialCue = video != null ? EvaluateCue(_segments, _sharedTimeline, video.CurrentTime) : null;
                var startAt = initialCue?.Position ?? 0;
                _audio!.SetVolumeSilent(0, true);
                _appliedAudioVol = 0;
                _appliedAudioMuted = true;
                _appliedAudioSpeed = video?.Speed ?? 1.0;
                _lastSeekStamp = Stopwatch.GetTimestamp();
                _audio.Load(_loadedUrl, _headers, startAt, _appliedAudioSpeed, _userAgent);
                if (!Enabled || (video?.Paused ?? true))
                    _audio.SetPaused(true);
            }
            else if (!Enabled)
            {
                RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
            }

            if (Enabled)
                Tick(video, masterVolume, masterMuted);

            _stateChanged();
            return;
        }

        Busy = false;
        if (msg.LinkedAudioEnabled.HasValue)
        {
            Enabled = msg.LinkedAudioEnabled.Value;
            if (!Enabled)
                RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
        }
        _stateChanged();
    }

    public void Tick(MpvPlayer? video, double masterVolume, bool masterMuted)
    {
        if (_disposed || video == null) return;

        var now = Stopwatch.GetTimestamp();
        var dt = _lastTickStamp > 0 ? (double)(now - _lastTickStamp) / Stopwatch.Frequency : 0.05;
        dt = Math.Clamp(dt, 0.005, 0.25);
        _lastTickStamp = now;

        if (!Enabled || !Ready || _failed || _audio == null)
        {
            if (Active || _videoGain < 0.999)
                RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
            else
                ApplyOutputVolumes(video, masterVolume, masterMuted);
            return;
        }

        if (video.Seeking || video.Paused || video.Buffering)
        {
            if (!_audio.Paused) _audio.SetPaused(true);
            if (video.Seeking)
                RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
            else
                ApplyOutputVolumes(video, masterVolume, masterMuted);
            return;
        }

        var cue = EvaluateCue(_segments, _sharedTimeline, video.CurrentTime);
        if (cue == null)
        {
            FadeBackToVideoAudio(video, dt, masterVolume, masterMuted);
            return;
        }

        var audioDur = _audio.Duration > 0 ? _audio.Duration : _audioDuration;
        if (audioDur > 0 && cue.Value.Position >= audioDur - 0.05)
        {
            FadeBackToVideoAudio(video, dt, masterVolume, masterMuted);
            return;
        }

        if (!_audio.FileIsLoaded || _audio.Buffering || _audio.Seeking)
        {
            ApplyOutputVolumes(video, masterVolume, masterMuted);
            return;
        }

        var targetPos = cue.Value.Position;
        // Positive signedDrift means audio is behind video (needs to speed up slightly).
        var signedDrift = targetPos - _audio.CurrentTime;
        var absDrift = Math.Abs(signedDrift);
        var msSinceSeek = _lastSeekStamp > 0 ? (now - _lastSeekStamp) * 1000.0 / Stopwatch.Frequency : SeekCooldownMs + 1;

        // Hard seek ONLY for real jumps (user scrubbed/skipped or initial misalignment > 0.85s).
        if (absDrift > HardSeekThresholdSeconds)
        {
            if (msSinceSeek >= SeekCooldownMs)
            {
                if (Active)
                    RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
                _lastSeekStamp = now;
                HardSeekCount++;
                // Lead slightly (+0.08s) to compensate for async seek latency while video keeps advancing.
                _audio.SeekAbsolute(Math.Max(0, targetPos + 0.08 * video.Speed), exact: true);
                if (_audio.Paused) _audio.SetPaused(false);
            }
            return;
        }

        // Start audio engine if still paused before fading in.
        if (_audio.Paused)
        {
            ApplyAudioSpeed(video.Speed);
            _audio.SetPaused(false);
            return;
        }

        // Wait briefly after a hard seek so time-pos settles cleanly before judging soft sync.
        if (msSinceSeek >= PostSeekSettleMs)
        {
            var desiredSpeed = video.Speed;
            if (absDrift > SoftSyncDeadzoneSeconds)
            {
                // Smooth PLL speed nudge (±5% max) pulls audio into exact lock with zero stutter or seek!
                var factor = Math.Clamp(1.0 + signedDrift * 0.12, 0.95, 1.05);
                desiredSpeed = Math.Clamp(video.Speed * factor, 0.25, 4.0);
            }
            ApplyAudioSpeed(desiredSpeed);
        }

        if (!Active)
        {
            Active = true;
            _videoGain = 1.0;
            _stateChanged();
        }

        _targetVideoGain = cue.Value.VideoGain;
        StepFade(dt);
        ApplyOutputVolumes(video, masterVolume, masterMuted);
    }

    private void ApplyAudioSpeed(double speed)
    {
        if (_audio == null) return;
        if (Math.Abs(speed - _appliedAudioSpeed) >= 0.008)
        {
            _appliedAudioSpeed = speed;
            _audio.SetSpeedSilent(speed);
        }
    }

    public void ApplyOutputVolumes(MpvPlayer? video, double masterVolume, bool masterMuted, bool force = false)
    {
        var baseVol = masterMuted ? 0.0 : Math.Clamp(masterVolume, 0, 150);
        var videoGain = Active ? Math.Clamp(_videoGain, 0.0, 1.0) : 1.0;

        if (video != null)
        {
            var vidVol = Math.Round(baseVol * videoGain, 1);
            var vidMute = masterMuted || (Active && videoGain <= 0.005);
            if (force || Math.Abs(vidVol - _appliedVideoVol) >= 0.4 || vidMute != _appliedVideoMuted)
            {
                video.SetVolumeSilent(vidVol, vidMute);
                _appliedVideoVol = vidVol;
                _appliedVideoMuted = vidMute;
            }
        }

        if (_audio != null)
        {
            var audVol = Active ? Math.Round(baseVol * (1.0 - videoGain), 1) : 0.0;
            var audMute = !Active || masterMuted || videoGain >= 0.995;
            if (force || Math.Abs(audVol - _appliedAudioVol) >= 0.4 || audMute != _appliedAudioMuted)
            {
                _audio.SetVolumeSilent(audVol, audMute);
                _appliedAudioVol = audVol;
                _appliedAudioMuted = audMute;
            }
        }
    }

    private void FadeBackToVideoAudio(MpvPlayer video, double dt, double masterVolume, bool masterMuted)
    {
        if (Active && _audio != null && !_audio.Paused && !_audio.EofReached)
        {
            _targetVideoGain = 1.0;
            StepFade(dt);
            if (_videoGain >= 0.995)
                RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
            else
                ApplyOutputVolumes(video, masterVolume, masterMuted);
        }
        else
        {
            RestoreVideoAudioImmediate(video, masterVolume, masterMuted);
        }
    }

    private void RestoreVideoAudioImmediate(MpvPlayer? video, double masterVolume, bool masterMuted)
    {
        var wasActive = Active;
        Active = false;
        _videoGain = 1.0;
        _targetVideoGain = 1.0;
        if (_audio != null && !_audio.Paused)
            _audio.SetPaused(true);
        ApplyOutputVolumes(video, masterVolume, masterMuted, force: true);
        if (wasActive) _stateChanged();
    }

    private void StepFade(double dt)
    {
        var step = dt / FadeDurationSeconds;
        if (_videoGain < _targetVideoGain)
            _videoGain = Math.Min(_targetVideoGain, _videoGain + step);
        else if (_videoGain > _targetVideoGain)
            _videoGain = Math.Max(_targetVideoGain, _videoGain - step);
    }

    private void EnsureAudioEngine()
    {
        if (_audio != null) return;
        _audio = new MpvPlayer(0, _settings.AllowInsecureTls, initialVolume: 0, audioOnly: true);
        _audio.PlaybackError += _ =>
        {
            if (_disposed) return;
            _failed = true;
            Enabled = false;
            Active = false;
            _videoGain = 1.0;
            _targetVideoGain = 1.0;
            _showOsd("音乐原声无法播放，已恢复 MV 原声", 2600);
            _stateChanged();
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _audio?.Dispose();
        _audio = null;
    }
}
