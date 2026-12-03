using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace OsmDesktop;

internal sealed class PlayerForm : Form, IMessageFilter
{
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmMouseMove = 0x0200;
    private const int WmMouseWheel = 0x020A;
    private const int WmNcHitTest = 0x0084;
    private const int HtClient = 1;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    private static readonly Color SurfaceColor = Color.FromArgb(23, 27, 26);
    private static readonly Color HeaderColor = Color.FromArgb(18, 22, 21);
    private static readonly Color BorderColor = Color.FromArgb(52, 61, 58);
    private static readonly Color AccentColor = Color.FromArgb(24, 160, 88);
    private static readonly Color TextPrimary = Color.FromArgb(242, 245, 244);
    private static readonly Color TextMuted = Color.FromArgb(158, 170, 166);

    private readonly AppSettings _settings;
    private readonly OsmSessionReporter _reporter;
    private readonly Panel _headerBar;
    private readonly Label _titleLabel;
    private readonly Label _codecBadge;
    private readonly Button _pinButton;
    private readonly Button _fullscreenButton;
    private readonly Button _closeButton;
    private readonly Panel _videoHost;
    private readonly Panel _controlBar;
    private readonly ProgressBarControl _scrubber;
    private readonly Label _timeLabel;
    private readonly Button _prevButton;
    private readonly Button _playButton;
    private readonly Button _nextButton;
    private readonly Button _audioButton;
    private readonly Button _subtitleButton;
    private readonly Button _speedButton;
    private readonly Label _statusOverlay;
    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly System.Windows.Forms.Timer _hideControlsTimer;
    private readonly System.Windows.Forms.Timer _clickToggleTimer;

    private MpvPlayer? _mpv;
    private BridgeMessage? _activePlay;
    private bool _isFullscreen;
    private bool _pinnedTopMost;
    private Point _dragStartScreen;
    private Point _dragStartForm;
    private bool _dragging;
    private double _fallbackDuration;
    private string? _lastError;
    private bool _closingApp;

    public event Action<string, string>? ActionRequested;

    public bool IsFullscreen => _isFullscreen;
    public bool IsPlayingActive => _activePlay != null && Visible;
    public MpvPlayer? Engine => _mpv;

    public PlayerForm(AppSettings settings)
    {
        _settings = settings;
        _reporter = new OsmSessionReporter(settings.AllowInsecureTls);
        _pinnedTopMost = settings.PinnedTopMost;

        Text = "OSM 硬解浮窗";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = SurfaceColor;
        ForeColor = TextPrimary;
        DoubleBuffered = true;
        KeyPreview = true;
        MinimumSize = new Size(340, 232);
        Size = new Size(Math.Clamp(settings.FloatingWidth, 340, 1280), Math.Clamp(settings.FloatingHeight, 232, 800));
        Padding = new Padding(1);

        _headerBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 30,
            BackColor = HeaderColor,
            Padding = new Padding(8, 0, 4, 0)
        };

        var headerRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            BackColor = HeaderColor,
            Margin = Padding.Empty,
            Padding = new Padding(0, 2, 0, 0)
        };

        _codecBadge = new Label
        {
            AutoSize = true,
            ForeColor = AccentColor,
            Font = new Font("Segoe UI", 8f, FontStyle.Bold),
            Padding = new Padding(4, 5, 6, 0),
            Text = "libmpv"
        };

        _pinButton = MakeIconButton("顶", "切换窗口置顶", 28);
        _pinButton.Click += (_, _) => TogglePin();

        _fullscreenButton = MakeIconButton("⛶", "全屏 / 退出全屏 (F)", 26);
        _fullscreenButton.Click += (_, _) => SetFullscreen(!_isFullscreen);

        _closeButton = MakeIconButton("×", "关闭浮窗播放", 26);
        _closeButton.Click += (_, _) => StopAndHide(notifyWeb: true);

        headerRight.Controls.AddRange([_codecBadge, _pinButton, _fullscreenButton, _closeButton]);

        _titleLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "OSM 硬解浮窗",
            Cursor = Cursors.SizeAll
        };

        _headerBar.Controls.Add(_titleLabel);
        _headerBar.Controls.Add(headerRight);
        WireDrag(_headerBar);
        WireDrag(_titleLabel);

        _videoHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black
        };

        _statusOverlay = new Label
        {
            AutoSize = true,
            BackColor = Color.FromArgb(190, 12, 15, 14),
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9f),
            Padding = new Padding(10, 6, 10, 6),
            Visible = false
        };
        _videoHost.Controls.Add(_statusOverlay);

        _controlBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = SurfaceColor,
            Padding = new Padding(8, 2, 8, 4)
        };

        _scrubber = new ProgressBarControl
        {
            Dock = DockStyle.Top,
            Height = 16
        };
        _scrubber.SeekRequested += seconds => _mpv?.SeekAbsolute(seconds);

        var buttonRow = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = SurfaceColor
        };

        var leftControls = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            AutoSize = true,
            WrapContents = false,
            BackColor = SurfaceColor,
            Padding = new Padding(0, 3, 0, 0)
        };

        _prevButton = MakeIconButton("⏮", "上一集", 28);
        _prevButton.Click += (_, _) => ActionRequested?.Invoke("prev", _activePlay?.SessionId ?? "");

        _playButton = MakeIconButton("⏸", "播放 / 暂停 (Space)", 30);
        _playButton.Click += (_, _) => _mpv?.TogglePause();

        _nextButton = MakeIconButton("⏭", "下一集", 28);
        _nextButton.Click += (_, _) => ActionRequested?.Invoke("next", _activePlay?.SessionId ?? "");

        _timeLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextMuted,
            Font = new Font("Consolas", 8.5f),
            Padding = new Padding(6, 7, 0, 0),
            Text = "00:00 / 00:00"
        };

        leftControls.Controls.AddRange([_prevButton, _playButton, _nextButton, _timeLabel]);

        var rightControls = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            BackColor = SurfaceColor,
            Padding = new Padding(0, 3, 0, 0)
        };

        _audioButton = MakeTextButton("音轨", "选择音轨");
        _audioButton.Click += (_, _) => ShowAudioMenu();

        _subtitleButton = MakeTextButton("字幕", "选择字幕");
        _subtitleButton.Click += (_, _) => ShowSubtitleMenu();

        _speedButton = MakeTextButton("1×", "播放倍速");
        _speedButton.Click += (_, _) => ShowSpeedMenu();

        rightControls.Controls.AddRange([_audioButton, _subtitleButton, _speedButton]);

        buttonRow.Controls.Add(leftControls);
        buttonRow.Controls.Add(rightControls);

        _controlBar.Controls.Add(buttonRow);
        _controlBar.Controls.Add(_scrubber);

        Controls.Add(_videoHost);
        Controls.Add(_controlBar);
        Controls.Add(_headerBar);

        _uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _uiTimer.Tick += (_, _) => RefreshUiTick();

        _hideControlsTimer = new System.Windows.Forms.Timer { Interval = 2800 };
        _hideControlsTimer.Tick += (_, _) =>
        {
            _hideControlsTimer.Stop();
            if (_isFullscreen && Visible && !BoundsContainsControls())
            {
                _headerBar.Visible = false;
                _controlBar.Visible = false;
            }
        };

        _clickToggleTimer = new System.Windows.Forms.Timer { Interval = 190 };
        _clickToggleTimer.Tick += (_, _) =>
        {
            _clickToggleTimer.Stop();
            _mpv?.TogglePause();
        };

        UpdatePinVisual();
        PositionFloatingWindow(resetCorner: false);

        Application.AddMessageFilter(this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!_isFullscreen)
        {
            using var pen = new Pen(BorderColor, 1);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_statusOverlay == null) return;
        CenterOverlay();
        if (!_isFullscreen && Visible && WindowState == FormWindowState.Normal)
        {
            _settings.FloatingWidth = Width;
            _settings.FloatingHeight = Height;
            _settings.Save();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closingApp && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            StopAndHide(notifyWeb: true);
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && !_isFullscreen)
        {
            base.WndProc(ref m);
            if ((int)m.Result == HtClient)
            {
                var lParam = m.LParam.ToInt64();
                var pt = PointToClient(new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF)));
                const int grip = 7;
                var left = pt.X <= grip;
                var right = pt.X >= Width - grip;
                var top = pt.Y <= grip;
                var bottom = pt.Y >= Height - grip;
                if (left && top) m.Result = HtTopLeft;
                else if (right && top) m.Result = HtTopRight;
                else if (left && bottom) m.Result = HtBottomLeft;
                else if (right && bottom) m.Result = HtBottomRight;
                else if (left) m.Result = HtLeft;
                else if (right) m.Result = HtRight;
                else if (top) m.Result = HtTop;
                else if (bottom) m.Result = HtBottom;
            }
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Visible) return;
        switch (e.KeyCode)
        {
            case Keys.Space:
                e.Handled = true;
                _mpv?.TogglePause();
                break;
            case Keys.Left:
                e.Handled = true;
                _mpv?.SeekRelative(-10);
                break;
            case Keys.Right:
                e.Handled = true;
                _mpv?.SeekRelative(10);
                break;
            case Keys.Up:
                e.Handled = true;
                if (_mpv != null) SetVolume(_mpv.Volume + 5);
                break;
            case Keys.Down:
                e.Handled = true;
                if (_mpv != null) SetVolume(_mpv.Volume - 5);
                break;
            case Keys.F:
                e.Handled = true;
                SetFullscreen(!_isFullscreen);
                break;
            case Keys.Escape when _isFullscreen:
                e.Handled = true;
                SetFullscreen(false);
                break;
        }
    }

    public bool PreFilterMessage(ref Message m)
    {
        if (!Visible || _videoHost.IsDisposed || !_videoHost.IsHandleCreated) return false;
        if (m.HWnd != _videoHost.Handle && !IsChild(_videoHost.Handle, m.HWnd)) return false;

        switch (m.Msg)
        {
            case WmMouseWheel:
                var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (_mpv != null && delta != 0)
                    SetVolume(_mpv.Volume + (delta > 0 ? 5 : -5));
                return true;

            case WmLButtonDblClk:
                _clickToggleTimer.Stop();
                SetFullscreen(!_isFullscreen);
                return true;

            case WmLButtonDown:
                Activate();
                _clickToggleTimer.Stop();
                _clickToggleTimer.Start();
                return false;

            case WmMouseMove:
                if (_isFullscreen) ShowFullscreenControls();
                return false;
        }
        return false;
    }

    public void Play(BridgeMessage command)
    {
        _activePlay = command;
        _lastError = null;
        _fallbackDuration = command.Duration;
        _titleLabel.Text = string.IsNullOrWhiteSpace(command.Title) ? "OSM 硬解浮窗" : command.Title;
        _prevButton.Visible = command.HasPrev;
        _nextButton.Visible = command.HasNext;

        if (!Visible)
        {
            TopMost = _pinnedTopMost;
            PositionFloatingWindow(resetCorner: false);
            Show();
        }
        else if (!_isFullscreen)
        {
            TopMost = _pinnedTopMost;
        }

        if (command.Fullscreen == true && !_isFullscreen)
            SetFullscreen(true);

        EnsureMpv();
        ShowOverlay("正在加载硬解播放…");

        if (command.Volume is >= 0 and <= 1.5)
        {
            var vol = command.Volume.Value <= 1.5 ? command.Volume.Value * 100 : command.Volume.Value;
            _mpv!.SetVolume(vol);
        }

        _reporter.Begin(command);
        _mpv!.Load(command.Url!, command.Headers, command.StartTime, command.Rate, command.UserAgent);
        _uiTimer.Start();
    }

    public void UpdateControls(BridgeMessage command)
    {
        switch (command.Type)
        {
            case "pause":
                _mpv?.SetPaused(command.Paused ?? true);
                break;
            case "seek":
                if (command.Position.HasValue) _mpv?.SeekAbsolute(command.Position.Value);
                break;
            case "volume":
                if (command.Volume.HasValue)
                {
                    var vol = command.Volume.Value <= 1.5 ? command.Volume.Value * 100 : command.Volume.Value;
                    SetVolume(vol);
                }
                break;
            case "rate":
                if (command.Rate.HasValue) _mpv?.SetSpeed(command.Rate.Value);
                break;
            case "fullscreen":
                SetFullscreen(command.Fullscreen ?? !_isFullscreen);
                break;
            case "stop":
                StopAndHide(notifyWeb: false);
                break;
            case "metadata":
                if (!string.IsNullOrWhiteSpace(command.Title)) _titleLabel.Text = command.Title;
                _prevButton.Visible = command.HasPrev;
                _nextButton.Visible = command.HasNext;
                break;
        }
    }

    public PlayerSnapshot CurrentSnapshot()
    {
        var dur = (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration;
        return new PlayerSnapshot
        {
            Type = "state",
            SessionId = _activePlay?.SessionId ?? "",
            ItemId = _activePlay?.ItemId ?? "",
            CurrentTime = _mpv?.CurrentTime ?? 0,
            Duration = dur,
            Paused = _mpv?.Paused ?? true,
            Buffering = _mpv?.Buffering ?? false,
            Volume = _mpv?.Volume ?? _settings.Volume,
            Rate = _mpv?.Speed ?? 1.0,
            Fullscreen = _isFullscreen,
            Pinned = _pinnedTopMost,
            Hwdec = _mpv?.HwdecCurrent ?? "",
            VideoCodec = _mpv?.VideoCodec ?? "",
            AudioCodec = _mpv?.AudioCodec ?? "",
            Error = _lastError
        };
    }

    public void SnapToBottomRight()
    {
        _settings.FloatingX = -1;
        _settings.FloatingY = -1;
        _settings.Save();
        PositionFloatingWindow(resetCorner: true);
    }

    public void StopAndHide(bool notifyWeb)
    {
        var previousSession = _activePlay?.SessionId ?? "";
        var pos = _mpv?.CurrentTime ?? 0;
        var dur = (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration;
        _reporter.Stop(pos, dur, completed: false);
        _uiTimer.Stop();
        _hideControlsTimer.Stop();
        _clickToggleTimer.Stop();
        _mpv?.Stop();
        if (_isFullscreen) SetFullscreen(false);
        _activePlay = null;
        Hide();
        if (notifyWeb && !string.IsNullOrEmpty(previousSession))
            ActionRequested?.Invoke("closed", previousSession);
    }

    public void Shutdown()
    {
        _closingApp = true;
        Application.RemoveMessageFilter(this);
        _uiTimer.Stop();
        _hideControlsTimer.Stop();
        _clickToggleTimer.Stop();
        _reporter.Stop(_mpv?.CurrentTime ?? 0, (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration, completed: false);
        _reporter.Dispose();
        _mpv?.Dispose();
        _mpv = null;
    }

    private void EnsureMpv()
    {
        if (_mpv != null) return;
        _ = _videoHost.Handle;
        _mpv = new MpvPlayer(_videoHost.Handle, _settings.AllowInsecureTls, _settings.Volume);
        _mpv.FileLoaded += () => SafeBeginInvoke(OnFileLoaded);
        _mpv.PlaybackEnded += () => SafeBeginInvoke(OnPlaybackEnded);
        _mpv.PlaybackError += err => SafeBeginInvoke(() => OnPlaybackError(err));
        _mpv.StateChanged += () => SafeBeginInvoke(UpdateCodecBadge);
    }

    private void OnFileLoaded()
    {
        if (_mpv == null || _activePlay == null) return;
        ShowOverlay(null);

        if (_activePlay.AudioOrdinal is >= 0)
            _mpv.SetAudioTrack((_activePlay.AudioOrdinal.Value + 1).ToString());

        var selectedExternal = false;
        if (_activePlay.ExternalSubtitles is { Count: > 0 })
        {
            foreach (var sub in _activePlay.ExternalSubtitles)
            {
                if (string.IsNullOrWhiteSpace(sub.Url)) continue;
                _mpv.AddExternalSubtitle(sub.Url, sub.Title, sub.Language, sub.Selected);
                if (sub.Selected) selectedExternal = true;
            }
        }

        if (!selectedExternal)
        {
            if (_activePlay.SubtitleOrdinal is >= 0)
                _mpv.SetSubtitleTrack((_activePlay.SubtitleOrdinal.Value + 1).ToString());
            else if (_activePlay.SubtitleOrdinal == -1)
                _mpv.SetSubtitleTrack("no");
        }

        UpdateCodecBadge();
    }

    private void OnPlaybackEnded()
    {
        var dur = (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration;
        _reporter.Stop(dur, dur, completed: true);
        if (_activePlay != null)
            ActionRequested?.Invoke("ended", _activePlay.SessionId ?? "");
    }

    private void OnPlaybackError(string message)
    {
        _lastError = message;
        ShowOverlay(message);
    }

    private void RefreshUiTick()
    {
        if (_mpv == null || !Visible) return;
        var dur = _mpv.Duration > 0 ? _mpv.Duration : _fallbackDuration;
        var pos = Math.Max(0, _mpv.CurrentTime);
        _scrubber.SetProgress(pos, dur);
        _timeLabel.Text = $"{FormatTime(pos)} / {FormatTime(dur)}";
        _playButton.Text = _mpv.Paused ? "▶" : "⏸";
        _speedButton.Text = $"{_mpv.Speed:0.##}×";

        if (_lastError == null)
            ShowOverlay(_mpv.Buffering ? "正在缓冲…" : null);

        _reporter.OnTick(pos, dur, _mpv.Paused);
        UpdateCodecBadge();
    }

    private void UpdateCodecBadge()
    {
        if (_mpv == null) return;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_mpv.VideoCodec))
            parts.Add(ShortCodec(_mpv.VideoCodec));
        if (!string.IsNullOrWhiteSpace(_mpv.HwdecCurrent) && _mpv.HwdecCurrent != "no")
            parts.Add(_mpv.HwdecCurrent.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(_mpv.AudioCodec))
            parts.Add(ShortCodec(_mpv.AudioCodec));
        _codecBadge.Text = parts.Count > 0 ? string.Join(" · ", parts) : "libmpv";
    }

    private static string ShortCodec(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        if (value.Contains("hevc") || value.Contains("h265")) return "HEVC";
        if (value.Contains("h264") || value.Contains("avc")) return "H.264";
        if (value.Contains("av1")) return "AV1";
        if (value.Contains("eac3")) return "EAC3";
        if (value.Contains("ac3")) return "AC3";
        if (value.Contains("truehd")) return "TrueHD";
        if (value.Contains("dts")) return "DTS";
        if (value.Contains("aac")) return "AAC";
        if (value.Contains("flac")) return "FLAC";
        if (value.Contains("opus")) return "OPUS";
        return raw.Length > 10 ? raw[..10].ToUpperInvariant() : raw.ToUpperInvariant();
    }

    private void SetVolume(double volume)
    {
        if (_mpv == null) return;
        _mpv.SetVolume(volume);
        _settings.Volume = _mpv.Volume;
        _settings.Save();
    }

    private void TogglePin()
    {
        _pinnedTopMost = !_pinnedTopMost;
        _settings.PinnedTopMost = _pinnedTopMost;
        _settings.Save();
        if (!_isFullscreen) TopMost = _pinnedTopMost;
        UpdatePinVisual();
        _mpv?.ShowOsd(_pinnedTopMost ? "已开启窗口置顶" : "已取消窗口置顶");
    }

    private void UpdatePinVisual()
    {
        _pinButton.ForeColor = _pinnedTopMost ? AccentColor : TextMuted;
        _pinButton.Text = _pinnedTopMost ? "顶✓" : "顶";
    }

    public void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;
        if (_isFullscreen)
        {
            Padding = Padding.Empty;
            var screen = Screen.FromControl(this);
            TopMost = true;
            Bounds = screen.Bounds;
            _fullscreenButton.Text = "❐";
            ShowFullscreenControls();
        }
        else
        {
            _hideControlsTimer.Stop();
            Padding = new Padding(1);
            _headerBar.Visible = true;
            _controlBar.Visible = true;
            TopMost = _pinnedTopMost;
            Size = new Size(Math.Clamp(_settings.FloatingWidth, 340, 1280), Math.Clamp(_settings.FloatingHeight, 232, 800));
            _fullscreenButton.Text = "⛶";
            PositionFloatingWindow(resetCorner: false);
        }
    }

    private void ShowFullscreenControls()
    {
        _headerBar.Visible = true;
        _controlBar.Visible = true;
        _hideControlsTimer.Stop();
        _hideControlsTimer.Start();
    }

    private bool BoundsContainsControls()
    {
        var cursor = PointToClient(Cursor.Position);
        return _headerBar.Bounds.Contains(cursor) || _controlBar.Bounds.Contains(cursor);
    }

    private void PositionFloatingWindow(bool resetCorner)
    {
        if (_isFullscreen) return;
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        if (!resetCorner && _settings.FloatingX >= 0 && _settings.FloatingY >= 0)
        {
            var pt = new Point(_settings.FloatingX, _settings.FloatingY);
            var scr = Screen.FromPoint(pt).WorkingArea;
            Location = new Point(
                Math.Clamp(pt.X, scr.Left, Math.Max(scr.Left, scr.Right - Width)),
                Math.Clamp(pt.Y, scr.Top, Math.Max(scr.Top, scr.Bottom - Height)));
            return;
        }
        Location = new Point(
            Math.Max(area.Left, area.Right - Width - 18),
            Math.Max(area.Top, area.Bottom - Height - 18));
    }

    private void WireDrag(Control target)
    {
        target.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || _isFullscreen) return;
            _dragging = true;
            _dragStartScreen = Cursor.Position;
            _dragStartForm = Location;
        };
        target.MouseMove += (_, _) =>
        {
            if (!_dragging || _isFullscreen) return;
            var cur = Cursor.Position;
            Location = new Point(_dragStartForm.X + (cur.X - _dragStartScreen.X), _dragStartForm.Y + (cur.Y - _dragStartScreen.Y));
        };
        target.MouseUp += (_, _) =>
        {
            if (!_dragging) return;
            _dragging = false;
            _settings.FloatingX = Left;
            _settings.FloatingY = Top;
            _settings.Save();
        };
        target.DoubleClick += (_, _) =>
        {
            if (_isFullscreen) SetFullscreen(false);
            else SnapToBottomRight();
        };
    }

    private void ShowAudioMenu()
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = CreateDarkMenu();
        var tracks = _mpv.Tracks.Where(t => t.Type == "audio").ToList();
        if (tracks.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem("暂无可用音轨") { Enabled = false });
        }
        else
        {
            foreach (var track in tracks)
            {
                var item = new ToolStripMenuItem(track.DisplayLabel()) { Checked = track.Selected };
                var id = track.Id.ToString();
                item.Click += (_, _) =>
                {
                    _mpv.SetAudioTrack(id);
                    _mpv.ShowOsd($"音轨：{track.DisplayLabel()}");
                };
                menu.Items.Add(item);
            }
        }
        menu.Show(_audioButton, new Point(0, -menu.GetPreferredSize(Size.Empty).Height));
    }

    private void ShowSubtitleMenu()
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = CreateDarkMenu();
        var tracks = _mpv.Tracks.Where(t => t.Type == "sub").ToList();
        var offItem = new ToolStripMenuItem("关闭字幕") { Checked = !tracks.Any(t => t.Selected) };
        offItem.Click += (_, _) =>
        {
            _mpv.SetSubtitleTrack("no");
            _mpv.ShowOsd("字幕：关闭");
        };
        menu.Items.Add(offItem);

        foreach (var track in tracks)
        {
            var item = new ToolStripMenuItem(track.DisplayLabel()) { Checked = track.Selected };
            var id = track.Id.ToString();
            item.Click += (_, _) =>
            {
                _mpv.SetSubtitleTrack(id);
                _mpv.ShowOsd($"字幕：{track.DisplayLabel()}");
            };
            menu.Items.Add(item);
        }
        menu.Show(_subtitleButton, new Point(0, -menu.GetPreferredSize(Size.Empty).Height));
    }

    private void ShowSpeedMenu()
    {
        if (_mpv == null) return;
        var menu = CreateDarkMenu();
        foreach (var speed in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            var item = new ToolStripMenuItem($"{speed:0.##}×") { Checked = Math.Abs(_mpv.Speed - speed) < 0.01 };
            item.Click += (_, _) => _mpv.SetSpeed(speed);
            menu.Items.Add(item);
        }
        menu.Show(_speedButton, new Point(0, -menu.GetPreferredSize(Size.Empty).Height));
    }

    private static ContextMenuStrip CreateDarkMenu() => new()
    {
        BackColor = SurfaceColor,
        ForeColor = TextPrimary,
        ShowImageMargin = true
    };

    private static Button MakeIconButton(string text, string tooltip, int width)
    {
        var button = new Button
        {
            Text = text,
            Width = width,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI Symbol", 9.5f),
            Margin = new Padding(1, 0, 1, 0),
            Padding = Padding.Empty,
            TabStop = false,
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 54, 51);
        new ToolTip().SetToolTip(button, tooltip);
        return button;
    }

    private static Button MakeTextButton(string text, string tooltip)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Margin = new Padding(2, 0, 2, 0),
            Padding = new Padding(4, 0, 4, 0),
            TabStop = false,
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 54, 51);
        new ToolTip().SetToolTip(button, tooltip);
        return button;
    }

    private void ShowOverlay(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _statusOverlay.Visible = false;
            return;
        }
        _statusOverlay.Text = message;
        _statusOverlay.Visible = true;
        CenterOverlay();
    }

    private void CenterOverlay()
    {
        if (!_statusOverlay.Visible) return;
        _statusOverlay.Location = new Point(
            Math.Max(8, (_videoHost.Width - _statusOverlay.Width) / 2),
            Math.Max(8, (_videoHost.Height - _statusOverlay.Height) / 2));
    }

    private void SafeBeginInvoke(Action action)
    {
        if (_closingApp || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch { }
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    [DllImport("user32.dll")]
    private static extern bool IsChild(nint hWndParent, nint hWnd);

    private sealed class ProgressBarControl : Control
    {
        private double _position;
        private double _duration;
        private bool _dragging;

        public event Action<double>? SeekRequested;

        public ProgressBarControl()
        {
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            BackColor = SurfaceColor;
        }

        public void SetProgress(double position, double duration)
        {
            if (_dragging) return;
            _position = position;
            _duration = duration;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _duration <= 0) return;
            _dragging = true;
            UpdateFromX(e.X, commit: false);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging) UpdateFromX(e.X, commit: false);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_dragging) return;
            _dragging = false;
            UpdateFromX(e.X, commit: true);
        }

        private void UpdateFromX(int x, bool commit)
        {
            if (_duration <= 0 || Width <= 0) return;
            var ratio = Math.Clamp((double)x / Width, 0, 1);
            _position = ratio * _duration;
            Invalidate();
            if (commit) SeekRequested?.Invoke(_position);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var trackY = Height / 2 - 2;
            using var bg = new SolidBrush(Color.FromArgb(65, 255, 255, 255));
            e.Graphics.FillRectangle(bg, 0, trackY, Width, 4);

            if (_duration <= 0) return;
            var ratio = Math.Clamp(_position / _duration, 0, 1);
            var fillWidth = (int)Math.Round(Width * ratio);
            using var fg = new SolidBrush(AccentColor);
            e.Graphics.FillRectangle(fg, 0, trackY, fillWidth, 4);
            var thumbX = Math.Clamp(fillWidth - 5, 0, Math.Max(0, Width - 10));
            e.Graphics.FillEllipse(fg, thumbX, trackY - 3, 10, 10);
        }
    }
}
