namespace OsmDesktop;

internal sealed class FullscreenHudForm : Form
{
    private readonly Panel _topRow;
    private readonly PictureBox _logoBox;
    private readonly Label _titleLabel;
    private readonly Button _skipButton;
    private readonly Label _codecBadge;
    private readonly MediaScrubberControl _scrubber;
    private Rectangle _lastScreenBounds;
    private Image? _titleLogo;
    private bool _keepTitleText;
    private readonly Label _currentLabel;
    private readonly Label _durationLabel;
    private readonly Button _prevButton;
    private readonly Button _back10Button;
    private readonly Button _playButton;
    private readonly Button _fwd10Button;
    private readonly Button _nextButton;
    private readonly Button _muteButton;
    private readonly VolumeSliderControl _volumeSlider;
    private readonly Button _musicButton;
    private readonly Button _danmakuButton;
    private readonly Button _audioButton;
    private readonly Button _subtitleButton;
    private readonly Button _speedButton;
    private readonly Button _rotateButton;
    private readonly Button _detailsButton;
    private readonly Button _exitFullscreenButton;

    public bool MenuOpen { get; set; }

    public event Action? PrevClicked;
    public event Action? NextClicked;
    public event Action? PlayPauseClicked;
    public event Action<double>? SeekDeltaRequested;
    public event Action<double>? SeekAbsoluteRequested;
    public event Action? MuteToggled;
    public event Action<double>? VolumeRequested;
    public event Action? LinkedAudioToggled;
    public event Action<Control>? DanmakuMenuRequested;
    public event Action<Control>? AudioMenuRequested;
    public event Action<Control>? SubtitleMenuRequested;
    public event Action<Control>? SpeedMenuRequested;
    public event Action? RotateClicked;
    public event Action? DetailsToggled;
    public event Action? SkipClicked;
    public event Action? ExitFullscreenClicked;
    public event Action? UserActivity;

    public FullscreenHudForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = PlayerTheme.Surface;
        ForeColor = PlayerTheme.TextPrimary;
        Opacity = 0.94;
        DoubleBuffered = true;
        Height = 118;
        Padding = new Padding(16, 10, 16, 10);

        _topRow = new Panel
        {
            Dock = DockStyle.Top,
            Height = 28,
            BackColor = PlayerTheme.Surface
        };

        var topRight = new Panel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            BackColor = PlayerTheme.Surface
        };

        _codecBadge = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            ForeColor = PlayerTheme.Accent,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleRight,
            Padding = new Padding(8, 4, 0, 0),
            Text = "libmpv"
        };

        _skipButton = PlayerTheme.MakeButton("跳过片头", "跳过当前片头/片尾", 0, 24, 8.5f, true, "Segoe UI");
        _skipButton.Dock = DockStyle.Right;
        _skipButton.BackColor = PlayerTheme.Accent;
        _skipButton.ForeColor = Color.White;
        _skipButton.Visible = false;
        _skipButton.Click += (_, _) => { UserActivity?.Invoke(); SkipClicked?.Invoke(); };

        topRight.Controls.Add(_skipButton);
        topRight.Controls.Add(_codecBadge);

        var titleStack = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = PlayerTheme.Surface
        };

        _logoBox = new PictureBox
        {
            Dock = DockStyle.Top,
            Height = 42,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Transparent,
            Visible = false
        };
        _logoBox.Paint += OnLogoPaint;

        _titleLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "OSM 硬解播放"
        };

        titleStack.Controls.Add(_titleLabel);
        titleStack.Controls.Add(_logoBox);

        _topRow.Controls.Add(titleStack);
        _topRow.Controls.Add(topRight);

        var timelineRow = new Panel
        {
            Dock = DockStyle.Top,
            Height = 36,
            BackColor = PlayerTheme.Surface,
            Padding = new Padding(0, 2, 0, 2)
        };

        _currentLabel = new Label
        {
            Dock = DockStyle.Left,
            Width = 64,
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Consolas", 9f),
            TextAlign = ContentAlignment.BottomLeft,
            Padding = new Padding(0, 0, 0, 2),
            Text = "00:00"
        };

        _durationLabel = new Label
        {
            Dock = DockStyle.Right,
            Width = 64,
            ForeColor = PlayerTheme.TextMuted,
            Font = new Font("Consolas", 9f),
            TextAlign = ContentAlignment.BottomRight,
            Padding = new Padding(0, 0, 0, 2),
            Text = "00:00"
        };

        _scrubber = new MediaScrubberControl
        {
            Dock = DockStyle.Fill,
            ShowChapterLabels = true
        };
        _scrubber.SeekRequested += sec => { UserActivity?.Invoke(); SeekAbsoluteRequested?.Invoke(sec); };

        timelineRow.Controls.Add(_scrubber);
        timelineRow.Controls.Add(_currentLabel);
        timelineRow.Controls.Add(_durationLabel);

        var buttonRow = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = PlayerTheme.Surface,
            Padding = new Padding(0, 4, 0, 0)
        };

        var leftFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            AutoSize = true,
            WrapContents = false,
            BackColor = PlayerTheme.Surface
        };

        _prevButton = PlayerTheme.MakeButton("⏮", "上一集", 32, 30, 10.5f);
        _prevButton.Click += (_, _) => { UserActivity?.Invoke(); PrevClicked?.Invoke(); };

        _back10Button = PlayerTheme.MakeButton("-10s", "快退 10 秒 (←)", 0, 30, 8.5f, true, "Segoe UI");
        _back10Button.Click += (_, _) => { UserActivity?.Invoke(); SeekDeltaRequested?.Invoke(-10); };

        _playButton = PlayerTheme.MakeButton("⏸", "播放 / 暂停 (Space)", 36, 30, 11.5f);
        _playButton.Click += (_, _) => { UserActivity?.Invoke(); PlayPauseClicked?.Invoke(); };

        _fwd10Button = PlayerTheme.MakeButton("+10s", "快进 10 秒 (→)", 0, 30, 8.5f, true, "Segoe UI");
        _fwd10Button.Click += (_, _) => { UserActivity?.Invoke(); SeekDeltaRequested?.Invoke(10); };

        _nextButton = PlayerTheme.MakeButton("⏭", "下一集", 32, 30, 10.5f);
        _nextButton.Click += (_, _) => { UserActivity?.Invoke(); NextClicked?.Invoke(); };

        _muteButton = PlayerTheme.MakeButton("🔊", "静音 (M)", 32, 30, 10f);
        _muteButton.Click += (_, _) => { UserActivity?.Invoke(); MuteToggled?.Invoke(); };

        _volumeSlider = new VolumeSliderControl();
        _volumeSlider.VolumeChanged += vol => { UserActivity?.Invoke(); VolumeRequested?.Invoke(vol); };

        leftFlow.Controls.AddRange([_prevButton, _back10Button, _playButton, _fwd10Button, _nextButton, _muteButton, _volumeSlider]);

        var rightFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            BackColor = PlayerTheme.Surface
        };

        _musicButton = PlayerTheme.MakeButton("♪ 音乐原声", "切换音乐原声 / MV 原声 (A)", 0, 30, 9f, true, "Segoe UI");
        _musicButton.Visible = false;
        _musicButton.Click += (_, _) => { UserActivity?.Invoke(); LinkedAudioToggled?.Invoke(); };

        _danmakuButton = PlayerTheme.MakeButton("弹幕", "弹幕开关与设置 (D)", 0, 30, 9f, true, "Segoe UI");
        _danmakuButton.Click += (_, _) => { UserActivity?.Invoke(); DanmakuMenuRequested?.Invoke(_danmakuButton); };

        _audioButton = PlayerTheme.MakeButton("音轨", "选择音轨", 0, 30, 9f, true, "Segoe UI");
        _audioButton.Click += (_, _) => { UserActivity?.Invoke(); AudioMenuRequested?.Invoke(_audioButton); };

        _subtitleButton = PlayerTheme.MakeButton("字幕", "选择字幕、偏移与大小", 0, 30, 9f, true, "Segoe UI");
        _subtitleButton.Click += (_, _) => { UserActivity?.Invoke(); SubtitleMenuRequested?.Invoke(_subtitleButton); };

        _speedButton = PlayerTheme.MakeButton("1×", "播放倍速 ([ / ])", 0, 30, 9f, true, "Segoe UI");
        _speedButton.Click += (_, _) => { UserActivity?.Invoke(); SpeedMenuRequested?.Invoke(_speedButton); };

        _rotateButton = PlayerTheme.MakeButton("↻ 旋转", "顺时针旋转 90° (R)", 0, 30, 9f, false, "Segoe UI");
        _rotateButton.Click += (_, _) => { UserActivity?.Invoke(); RotateClicked?.Invoke(); };

        _detailsButton = PlayerTheme.MakeButton("详情", "显示/隐藏硬解与流信息 (I)", 0, 30, 9f, false, "Segoe UI");
        _detailsButton.Click += (_, _) => { UserActivity?.Invoke(); DetailsToggled?.Invoke(); };

        _exitFullscreenButton = PlayerTheme.MakeButton("退出全屏", "返回右下角浮窗 (Esc / F)", 0, 30, 9f, true, "Segoe UI");
        _exitFullscreenButton.ForeColor = PlayerTheme.Accent;
        _exitFullscreenButton.Click += (_, _) => ExitFullscreenClicked?.Invoke();

        rightFlow.Controls.AddRange([_musicButton, _danmakuButton, _audioButton, _subtitleButton, _speedButton, _rotateButton, _detailsButton, _exitFullscreenButton]);

        buttonRow.Controls.Add(leftFlow);
        buttonRow.Controls.Add(rightFlow);

        Controls.Add(buttonRow);
        Controls.Add(timelineRow);
        Controls.Add(_topRow);

        MouseMove += (_, _) => UserActivity?.Invoke();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32WindowEffects.SetRoundedCorners(Handle, true);
    }

    public void SetChapters(IReadOnlyList<ChapterRegion>? chapters) => _scrubber.SetChapters(chapters);

    public void RefreshAccent()
    {
        _codecBadge.ForeColor = PlayerTheme.Accent;
        _exitFullscreenButton.ForeColor = PlayerTheme.Accent;
        _skipButton.BackColor = PlayerTheme.Accent;
        _scrubber.Invalidate();
        _volumeSlider.Invalidate();
    }

    public void SetTitleLogo(Image? logo, bool keepTitleText)
    {
        var previous = _titleLogo;
        _titleLogo = logo;
        _keepTitleText = keepTitleText;
        previous?.Dispose();

        var hasLogo = _titleLogo != null;
        _logoBox.Visible = hasLogo;
        _titleLabel.Visible = !hasLogo || _keepTitleText;

        if (!hasLogo)
        {
            _topRow.Height = 28;
            Height = 118;
        }
        else if (_keepTitleText)
        {
            _logoBox.Height = 40;
            _topRow.Height = 64;
            Height = 154;
        }
        else
        {
            _logoBox.Height = 46;
            _topRow.Height = 48;
            Height = 138;
        }

        _logoBox.Invalidate();
        if (_lastScreenBounds.Width > 0)
            PositionOnScreen(_lastScreenBounds);
    }

    private void OnLogoPaint(object? sender, PaintEventArgs e)
    {
        e.Graphics.Clear(PlayerTheme.Surface);
        if (_titleLogo == null || _titleLogo.Width <= 0 || _titleLogo.Height <= 0) return;
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var maxH = Math.Max(1, _logoBox.Height - 2);
        var maxW = Math.Max(1, Math.Min(_logoBox.Width, 360));
        var scale = Math.Min((float)maxW / _titleLogo.Width, (float)maxH / _titleLogo.Height);
        var drawW = Math.Max(1f, _titleLogo.Width * scale);
        var drawH = Math.Max(1f, _titleLogo.Height * scale);
        // Left-aligned matching DetailTitle.vue object-position: left bottom
        var y = Math.Max(0f, (_logoBox.Height - drawH) / 2f);
        e.Graphics.DrawImage(_titleLogo, 0f, y, drawW, drawH);
    }

    public void PositionOnScreen(Rectangle screenBounds)
    {
        _lastScreenBounds = screenBounds;
        var w = Math.Min(1160, Math.Max(680, screenBounds.Width - 64));
        var x = screenBounds.Left + (screenBounds.Width - w) / 2;
        var y = screenBounds.Bottom - Height - 22;
        Bounds = new Rectangle(x, y, w, Height);
    }

    public void UpdateState(
        string title,
        string codecBadge,
        double position,
        double duration,
        bool paused,
        bool muted,
        double volume,
        double speed,
        int rotation,
        bool danmakuEnabled,
        bool linkedAudioAvailable,
        bool linkedAudioEnabled,
        bool linkedAudioBusy,
        string? skipLabel,
        bool hasPrev,
        bool hasNext)
    {
        _titleLabel.Text = title;
        _codecBadge.Text = codecBadge;
        _scrubber.SetProgress(position, duration);
        _currentLabel.Text = PlayerTheme.FormatTime(position);
        _durationLabel.Text = PlayerTheme.FormatTime(duration);
        _playButton.Text = paused ? "▶" : "⏸";
        _muteButton.Text = muted || volume <= 0 ? "🔇" : "🔊";
        _volumeSlider.SetVolume(muted ? 0 : volume);
        _speedButton.Text = $"{speed:0.##}×";
        _rotateButton.Text = rotation > 0 ? $"↻ {rotation}°" : "↻ 旋转";
        _musicButton.Visible = linkedAudioAvailable;
        if (linkedAudioAvailable)
        {
            _musicButton.Text = linkedAudioBusy ? "♪ 对齐中…" : linkedAudioEnabled ? "♪ 音乐原声" : "♪ 原声";
            _musicButton.ForeColor = linkedAudioEnabled ? PlayerTheme.Accent : PlayerTheme.TextPrimary;
        }
        _danmakuButton.ForeColor = danmakuEnabled ? PlayerTheme.Accent : PlayerTheme.TextPrimary;
        _danmakuButton.Text = danmakuEnabled ? "弹幕·开" : "弹幕";
        _skipButton.Visible = !string.IsNullOrEmpty(skipLabel);
        if (!string.IsNullOrEmpty(skipLabel))
        {
            _skipButton.Text = skipLabel;
            _skipButton.BackColor = PlayerTheme.Accent;
        }
        _prevButton.Visible = hasPrev;
        _nextButton.Visible = hasNext;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _titleLogo?.Dispose();
            _titleLogo = null;
        }
        base.Dispose(disposing);
    }
}

internal sealed class PlaybackDetailsForm : Form
{
    private readonly Label _body;

    public PlaybackDetailsForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(20, 24, 23);
        ForeColor = PlayerTheme.TextPrimary;
        Opacity = 0.92;
        Width = 300;
        Height = 166;
        Padding = new Padding(14, 12, 14, 12);

        _body = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Consolas", 9f),
            AutoEllipsis = true
        };
        Controls.Add(_body);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32WindowEffects.SetRoundedCorners(Handle, true);
    }

    public void UpdateDetails(MpvPlayer mpv, Rectangle anchorBounds, LinkedAudioSyncController? linkedAudio = null)
    {
        var hw = string.IsNullOrWhiteSpace(mpv.HwdecCurrent) || mpv.HwdecCurrent == "no" ? "软解" : mpv.HwdecCurrent.ToUpperInvariant();
        var fps = mpv.VideoFps > 0 ? $"{mpv.VideoFps:0.##} fps" : "—";
        var usingLinked = linkedAudio is { Active: true } && !string.IsNullOrWhiteSpace(linkedAudio.AudioCodec);
        var audioCodec = usingLinked ? $"音乐原声 {linkedAudio!.AudioCodec}" : mpv.AudioCodec;
        var audioCh = usingLinked && linkedAudio!.AudioChannels > 0 ? linkedAudio.AudioChannels : mpv.AudioChannels;
        var audioSrVal = usingLinked && linkedAudio!.AudioSampleRate > 0 ? linkedAudio.AudioSampleRate : mpv.AudioSampleRate;
        var sr = audioSrVal > 0 ? $"{audioSrVal} Hz" : "—";
        var subDelay = mpv.SubtitleDelay == 0 ? "0s" : $"{(mpv.SubtitleDelay > 0 ? "+" : "")}{mpv.SubtitleDelay:0.0}s";
        _body.Text =
            $"引擎    libmpv (D3D11)\n" +
            $"视频    {mpv.VideoWidth}×{mpv.VideoHeight} · {fps}\n" +
            $"解码    {mpv.VideoCodec}\n" +
            $"硬解    {hw} · 掉帧 {mpv.DroppedFrames}\n" +
            $"音频    {audioCodec} · {audioCh}ch · {sr}\n" +
            $"字幕    偏移 {subDelay} · 大小 {Math.Round(mpv.SubtitleScale * 100)}%\n" +
            $"旋转    {mpv.Rotation}° · 倍速 {mpv.Speed:0.##}×";

        Location = new Point(anchorBounds.Right - Width - 18, anchorBounds.Top + 18);
    }
}
