using System.Runtime.InteropServices;

namespace OsmDesktop;

internal sealed class PlayerForm : Form, IMessageFilter
{
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmMouseMove = 0x0200;
    private const int WmMouseWheel = 0x020A;
    private const int WmSetCursor = 0x0020;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmSizing = 0x0214;
    private const int HtClient = 1;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int WmszLeft = 1;
    private const int WmszRight = 2;
    private const int WmszTop = 3;
    private const int WmszTopLeft = 4;
    private const int WmszTopRight = 5;
    private const int WmszBottom = 6;
    private const int WmszBottomLeft = 7;
    private const int WmszBottomRight = 8;
    private const int ResizeGrip = 8;
    private const int IdcSizeNwse = 32642;
    private const int IdcSizeNesw = 32643;
    private const int IdcSizeWe = 32644;
    private const int IdcSizeNs = 32645;

    private readonly AppSettings _settings;
    private readonly OsmSessionReporter _reporter;
    private readonly DanmakuOverlayController _danmaku;
    private readonly LinkedAudioSyncController _linkedAudio;
    private readonly Panel _videoHost;
    private readonly Panel _updateBanner;
    private readonly Label _updateBannerLabel;
    private readonly Button _updateBannerAction;
    private readonly Button _updateBannerClose;
    private readonly Panel _miniBar;
    private readonly MediaScrubberControl _miniScrubber;
    private readonly Label _miniTitle;
    private readonly Button _miniSkipButton;
    private readonly Button _miniPrevButton;
    private readonly Button _miniPlayButton;
    private readonly Button _miniNextButton;
    private readonly Button _miniMusicButton;
    private readonly Button _miniDanmakuButton;
    private readonly Button _miniMuteButton;
    private readonly Button _miniRotateButton;
    private readonly Button _miniMoreButton;
    private readonly Button _miniFullscreenButton;
    private readonly Button _miniCloseButton;
    private readonly Label _statusOverlay;
    private readonly FullscreenHudForm _hud;
    private readonly FullscreenHeaderOverlayForm _headerOverlay;
    private readonly BufferingOverlayForm _bufferingOverlay;
    private readonly PlaybackDetailsForm _detailsForm;
    private readonly HttpClient _logoHttp;
    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly System.Windows.Forms.Timer _linkedSyncTimer;
    private readonly System.Windows.Forms.Timer _hideHudTimer;
    private readonly System.Windows.Forms.Timer _clickToggleTimer;

    private MpvPlayer? _mpv;
    private BridgeMessage? _activePlay;
    private string _fullscreenTitle = "OSM 硬解播放";
    private string _currentLogoUrl = "";
    private bool _keepTitleText;
    private long _logoGeneration;
    private List<ChapterRegion> _chapters = new();
    private int _skipMode;
    private bool _introAutoSkipped;
    private double _masterVolume;
    private bool _masterMuted;
    private string? _availableUpdateTag;
    private string? _dismissedUpdateTag;
    private bool _updateDownloading;
    private bool _isFullscreen;
    private bool _pinnedTopMost;
    private bool _showDetails;
    private bool _menuOpen;
    private Rectangle _savedFloatingBounds;
    private Point _dragStartScreen;
    private Point _dragStartForm;
    private bool _draggingTitle;
    private bool _videoMouseDown;
    private bool _videoDragging;
    private Point _lastMouseScreen;
    private double _fallbackDuration;
    private double _appliedVideoAspect;
    private bool _suppressBoundsSave;
    private string? _lastError;
    private bool _closingApp;

    public event Action<string, string>? ActionRequested;
    public event Action? UpdateRequested;
    public event Action? PlaybackStarted;

    public bool IsFullscreen => _isFullscreen;
    public bool IsPlayingActive => _activePlay != null && Visible;
    public MpvPlayer? Engine => _mpv;
    public int LinkedAudioHardSeekCount => _linkedAudio.HardSeekCount;
    public Rectangle VideoHostBounds => _videoHost.Bounds;

    public PlayerForm(AppSettings settings)
    {
        _settings = settings;
        PlayerTheme.SetAccentHex(settings.AccentColor);
        _reporter = new OsmSessionReporter(settings.AllowInsecureTls);
        _danmaku = new DanmakuOverlayController(settings);
        _linkedAudio = new LinkedAudioSyncController(
            settings,
            (text, ms) => _mpv?.ShowOsd(text, ms),
            () => SafeBeginInvoke(UpdateLinkedAudioButtonVisual));
        _masterVolume = Math.Clamp(settings.Volume, 0, 150);
        _pinnedTopMost = settings.PinnedTopMost;

        Text = "OSM 硬解浮窗";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = PlayerTheme.Surface;
        ForeColor = PlayerTheme.TextPrimary;
        DoubleBuffered = true;
        KeyPreview = true;
        MinimumSize = new Size(320, 200);
        var initArea = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        Size = new Size(
            Math.Clamp(settings.FloatingWidth, 320, Math.Max(320, (int)(initArea.Width * 0.9))),
            Math.Clamp(settings.FloatingHeight, 200, Math.Max(200, (int)(initArea.Height * 0.9))));
        Padding = Padding.Empty;

        _videoHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black
        };

        _statusOverlay = new Label
        {
            AutoSize = true,
            BackColor = Color.FromArgb(196, 12, 15, 14),
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Segoe UI", 9f),
            Padding = new Padding(12, 7, 12, 7),
            Visible = false
        };
        _videoHost.Controls.Add(_statusOverlay);

        _updateBanner = new Panel
        {
            Height = 30,
            Width = 228,
            BackColor = Color.FromArgb(228, 22, 27, 26),
            Padding = new Padding(8, 2, 4, 2),
            Visible = false
        };
        _updateBannerClose = PlayerTheme.MakeButton("×", "暂时隐藏此版本提示", 22, 24, 9.5f);
        _updateBannerClose.Dock = DockStyle.Right;
        _updateBannerClose.ForeColor = PlayerTheme.TextMuted;
        _updateBannerClose.Click += (_, _) =>
        {
            _dismissedUpdateTag = _availableUpdateTag;
            _updateBanner.Visible = false;
        };

        _updateBannerAction = PlayerTheme.MakeButton("立即更新", "自动下载校验并重启更新", 0, 24, 8f, true, "Segoe UI");
        _updateBannerAction.Dock = DockStyle.Right;
        _updateBannerAction.BackColor = PlayerTheme.Accent;
        _updateBannerAction.ForeColor = Color.White;
        _updateBannerAction.Click += (_, _) => UpdateRequested?.Invoke();

        _updateBannerLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "新版本可用"
        };

        _updateBanner.Controls.Add(_updateBannerLabel);
        _updateBanner.Controls.Add(_updateBannerAction);
        _updateBanner.Controls.Add(_updateBannerClose);
        _videoHost.Controls.Add(_updateBanner);
        _updateBanner.BringToFront();

        // Frameless mini bottom bar matching OSM Web .web-mini-controls + chapter tags
        _miniBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 64,
            BackColor = PlayerTheme.Surface,
            Padding = new Padding(10, 2, 6, 4)
        };

        _miniScrubber = new MediaScrubberControl
        {
            Dock = DockStyle.Top,
            Height = 26,
            ShowChapterLabels = true
        };
        _miniScrubber.SeekRequested += seconds => _mpv?.SeekAbsolute(seconds);

        var miniRow = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = PlayerTheme.Surface
        };

        var miniButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            BackColor = PlayerTheme.Surface,
            Padding = new Padding(0, 2, 0, 0)
        };

        _miniSkipButton = PlayerTheme.MakeButton("跳过片头", "跳过当前片头/片尾", 0, 26, 8f, true, "Segoe UI");
        _miniSkipButton.BackColor = PlayerTheme.Accent;
        _miniSkipButton.ForeColor = Color.White;
        _miniSkipButton.Margin = new Padding(2, 2, 4, 0);
        _miniSkipButton.Visible = false;
        _miniSkipButton.Click += (_, _) => SkipActiveChapter();

        _miniPrevButton = PlayerTheme.MakeButton("⏮", "上一集", 26, 30, 9.5f);
        _miniPrevButton.Click += (_, _) => ActionRequested?.Invoke("prev", _activePlay?.SessionId ?? "");

        _miniPlayButton = PlayerTheme.MakeButton("⏸", "播放 / 暂停 (Space)", 28, 30, 10.5f);
        _miniPlayButton.Click += (_, _) => _mpv?.TogglePause();

        _miniNextButton = PlayerTheme.MakeButton("⏭", "下一集", 26, 30, 9.5f);
        _miniNextButton.Click += (_, _) => ActionRequested?.Invoke("next", _activePlay?.SessionId ?? "");

        _miniMusicButton = PlayerTheme.MakeButton("♪", "切换到音乐原声 (A)", 26, 30, 10.5f, true, "Segoe UI");
        _miniMusicButton.Visible = false;
        _miniMusicButton.Click += (_, _) => ToggleLinkedAudio();

        _miniDanmakuButton = PlayerTheme.MakeButton("弹", "左键开/关弹幕 (D) · 右键设置", 26, 30, 9f, true, "Segoe UI");
        _miniDanmakuButton.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) ShowDanmakuMenu(_miniDanmakuButton);
            else if (e.Button == MouseButtons.Left) ToggleDanmaku();
        };

        _miniMuteButton = PlayerTheme.MakeButton("🔊", "静音 (M) · 滚轮调音量", 26, 30, 9.5f);
        _miniMuteButton.Click += (_, _) => ToggleMute();

        _miniRotateButton = PlayerTheme.MakeButton("↻", "顺时针旋转 90° (R)", 26, 30, 10.5f);
        _miniRotateButton.Click += (_, _) => _mpv?.Rotate90();

        _miniMoreButton = PlayerTheme.MakeButton("⋯", "音轨 / 字幕 / 弹幕 / 倍速 / 置顶 / 详情", 26, 30, 11f);
        _miniMoreButton.Click += (_, _) => ShowUnifiedMoreMenu(_miniMoreButton);

        _miniFullscreenButton = PlayerTheme.MakeButton("⛶", "真全屏 (F / 双击画面)", 26, 30, 10f);
        _miniFullscreenButton.Click += (_, _) => SetFullscreen(true);

        _miniCloseButton = PlayerTheme.MakeButton("×", "关闭浮窗播放", 26, 30, 11.5f);
        _miniCloseButton.Click += (_, _) => StopAndHide(notifyWeb: true);

        miniButtons.Controls.AddRange([
            _miniSkipButton, _miniPrevButton, _miniPlayButton, _miniNextButton,
            _miniMusicButton, _miniDanmakuButton, _miniMuteButton, _miniRotateButton, _miniMoreButton,
            _miniFullscreenButton, _miniCloseButton
        ]);

        _miniTitle = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "OSM 硬解浮窗",
            Cursor = Cursors.SizeAll,
            Padding = new Padding(0, 2, 6, 0)
        };
        WireMiniDrag(_miniTitle);

        miniRow.Controls.Add(_miniTitle);
        miniRow.Controls.Add(miniButtons);

        _miniBar.Controls.Add(miniRow);
        _miniBar.Controls.Add(_miniScrubber);

        Controls.Add(_videoHost);
        Controls.Add(_miniBar);

        _hud = new FullscreenHudForm();
        _hud.PrevClicked += () => ActionRequested?.Invoke("prev", _activePlay?.SessionId ?? "");
        _hud.NextClicked += () => ActionRequested?.Invoke("next", _activePlay?.SessionId ?? "");
        _hud.PlayPauseClicked += () => _mpv?.TogglePause();
        _hud.SeekDeltaRequested += delta => _mpv?.SeekRelative(delta);
        _hud.SeekAbsoluteRequested += sec => _mpv?.SeekAbsolute(sec);
        _hud.MuteToggled += ToggleMute;
        _hud.VolumeRequested += SetVolume;
        _hud.LinkedAudioToggled += ToggleLinkedAudio;
        _hud.DanmakuMenuRequested += ShowDanmakuMenu;
        _hud.AudioMenuRequested += ShowAudioMenu;
        _hud.SubtitleMenuRequested += ShowSubtitleMenu;
        _hud.SpeedMenuRequested += ShowSpeedMenu;
        _hud.RotateClicked += () => _mpv?.Rotate90();
        _hud.DetailsToggled += ToggleDetails;
        _hud.SkipClicked += SkipActiveChapter;
        _hud.ExitFullscreenClicked += () => SetFullscreen(false);
        _hud.UserActivity += WakeFullscreenHud;

        _detailsForm = new PlaybackDetailsForm();
        _headerOverlay = new FullscreenHeaderOverlayForm();
        _bufferingOverlay = new BufferingOverlayForm();
        var logoHandler = new HttpClientHandler();
        if (settings.AllowInsecureTls)
            logoHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        _logoHttp = new HttpClient(logoHandler) { Timeout = TimeSpan.FromSeconds(10) };

        _uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _uiTimer.Tick += (_, _) => RefreshUiTick();

        _linkedSyncTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _linkedSyncTimer.Tick += (_, _) =>
        {
            if (_linkedAudio.Enabled || _linkedAudio.Active)
                _linkedAudio.Tick(_mpv, _masterVolume, _masterMuted);
        };

        _hideHudTimer = new System.Windows.Forms.Timer { Interval = 2800 };
        _hideHudTimer.Tick += (_, _) =>
        {
            _hideHudTimer.Stop();
            if (_isFullscreen && Visible && !_menuOpen && !(_mpv?.Paused ?? false) && !_hud.Bounds.Contains(Cursor.Position))
            {
                _hud.Hide();
                _headerOverlay.HideOverlay();
            }
        };

        _clickToggleTimer = new System.Windows.Forms.Timer { Interval = 190 };
        _clickToggleTimer.Tick += (_, _) =>
        {
            _clickToggleTimer.Stop();
            _mpv?.TogglePause();
        };

        UpdateDanmakuButtonVisual();
        PositionFloatingWindow(resetCorner: false);
        Application.AddMessageFilter(this);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32WindowEffects.SetRoundedCorners(Handle, !_isFullscreen);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (_bufferingOverlay != null && _bufferingOverlay.Visible)
            _bufferingOverlay.Reposition(VideoHostScreenBounds(), !_isFullscreen);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_statusOverlay == null) return;
        CenterOverlay();
        PositionUpdateBanner();
        if (_bufferingOverlay != null && _bufferingOverlay.Visible)
            _bufferingOverlay.Reposition(VideoHostScreenBounds(), !_isFullscreen);
        if (!_isFullscreen && Visible && WindowState == FormWindowState.Normal && !_suppressBoundsSave)
        {
            _settings.FloatingWidth = Width;
            _settings.FloatingHeight = Height;
            _settings.FloatingX = Left;
            _settings.FloatingY = Top;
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
        if (m.Msg == WmSizing && !_isFullscreen && m.LParam != 0)
        {
            var aspect = _appliedVideoAspect > 0.05 ? _appliedVideoAspect : (_mpv?.DisplayAspectRatio ?? 0);
            if (aspect > 0.05)
            {
                var rect = Marshal.PtrToStructure<NativeRect>(m.LParam);
                var work = Screen.FromControl(this).WorkingArea;
                var barH = _miniBar.Visible ? _miniBar.Height : 0;
                var minW = MinimumSize.Width;
                var maxW = Math.Max(minW, (int)(work.Width * 0.92));
                var minVideoH = Math.Max(120, MinimumSize.Height - barH);
                var maxVideoH = Math.Max(minVideoH, (int)(work.Height * 0.92) - barH);
                var edge = (int)m.WParam;

                var w = rect.Right - rect.Left;
                var h = rect.Bottom - rect.Top;
                int videoH;
                if (edge is WmszTop or WmszBottom)
                {
                    videoH = Math.Clamp(h - barH, minVideoH, maxVideoH);
                    w = Math.Clamp((int)Math.Round(videoH * aspect), minW, maxW);
                    videoH = Math.Clamp((int)Math.Round(w / aspect), minVideoH, maxVideoH);
                    var totalH = videoH + barH;
                    if (edge == WmszTop) rect.Top = rect.Bottom - totalH;
                    else rect.Bottom = rect.Top + totalH;
                    // Keep right edge anchored when sitting near right side of screen, otherwise left edge.
                    if (rect.Right >= work.Left + work.Width / 2) rect.Left = rect.Right - w;
                    else rect.Right = rect.Left + w;
                }
                else
                {
                    w = Math.Clamp(w, minW, maxW);
                    videoH = Math.Clamp((int)Math.Round(w / aspect), minVideoH, maxVideoH);
                    w = Math.Clamp((int)Math.Round(videoH * aspect), minW, maxW);
                    var totalH = videoH + barH;
                    if (edge is WmszLeft or WmszTopLeft or WmszBottomLeft) rect.Left = rect.Right - w;
                    else rect.Right = rect.Left + w;
                    if (edge is WmszTopLeft or WmszTopRight) rect.Top = rect.Bottom - totalH;
                    else rect.Bottom = rect.Top + totalH;
                }

                Marshal.StructureToPtr(rect, m.LParam, false);
                m.Result = 1;
                return;
            }
        }

        if (m.Msg == WmNcHitTest && !_isFullscreen)
        {
            base.WndProc(ref m);
            if ((int)m.Result == HtClient)
            {
                var lParam = m.LParam.ToInt64();
                var hit = HitTestResizeEdge(new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF)));
                if (hit != 0) m.Result = hit;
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
                if (_isFullscreen) WakeFullscreenHud();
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
                if (_mpv != null) SetVolume(_masterVolume + 5);
                break;
            case Keys.Down:
                e.Handled = true;
                if (_mpv != null) SetVolume(_masterVolume - 5);
                break;
            case Keys.M:
                e.Handled = true;
                ToggleMute();
                break;
            case Keys.A:
                if (_linkedAudio.Available)
                {
                    e.Handled = true;
                    ToggleLinkedAudio();
                }
                break;
            case Keys.D:
                e.Handled = true;
                ToggleDanmaku();
                break;
            case Keys.R:
                e.Handled = true;
                _mpv?.Rotate90();
                break;
            case Keys.I:
                e.Handled = true;
                ToggleDetails();
                break;
            case Keys.OemOpenBrackets:
                e.Handled = true;
                if (_mpv != null) _mpv.SetSpeed(Math.Max(0.5, Math.Round(_mpv.Speed - 0.25, 2)));
                break;
            case Keys.OemCloseBrackets:
                e.Handled = true;
                if (_mpv != null) _mpv.SetSpeed(Math.Min(2.0, Math.Round(_mpv.Speed + 0.25, 2)));
                break;
            case Keys.Oemplus:
            case Keys.Add:
                if (!_isFullscreen && e.Control)
                {
                    e.Handled = true;
                    ScaleFloatingWindow(1.12);
                }
                break;
            case Keys.OemMinus:
            case Keys.Subtract:
                if (!_isFullscreen && e.Control)
                {
                    e.Handled = true;
                    ScaleFloatingWindow(1.0 / 1.12);
                }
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
        if (!Visible || !IsHandleCreated || _videoHost.IsDisposed || !_videoHost.IsHandleCreated) return false;

        var inForm = m.HWnd == Handle || IsChild(Handle, m.HWnd);
        if (!inForm) return false;

        // Edge/corner resize over child video HWND and bottom toolbar in borderless floating mode
        if (!_isFullscreen && !_menuOpen)
        {
            if (m.Msg == WmSetCursor || m.Msg == WmMouseMove)
            {
                var hit = HitTestResizeEdge(Cursor.Position);
                if (hit != 0 && !_videoDragging && !_draggingTitle)
                {
                    ApplyResizeCursor(hit);
                    if (m.Msg == WmSetCursor) return true;
                }
            }
            else if (m.Msg == WmLButtonDown)
            {
                var hit = HitTestResizeEdge(Cursor.Position);
                if (hit != 0)
                {
                    Activate();
                    _videoMouseDown = false;
                    _videoDragging = false;
                    _draggingTitle = false;
                    _clickToggleTimer.Stop();
                    ReleaseCapture();
                    SendMessage(Handle, WmNcLButtonDown, hit, 0);
                    return true;
                }
            }
        }

        if (m.HWnd != _videoHost.Handle && !IsChild(_videoHost.Handle, m.HWnd)) return false;
        if (_updateBanner.Visible && _updateBanner.IsHandleCreated &&
            (m.HWnd == _updateBanner.Handle || IsChild(_updateBanner.Handle, m.HWnd)))
            return false;

        switch (m.Msg)
        {
            case WmMouseWheel:
                var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    if (!_isFullscreen && (ModifierKeys & Keys.Control) == Keys.Control)
                    {
                        ScaleFloatingWindow(delta > 0 ? 1.10 : 1.0 / 1.10);
                    }
                    else if (_mpv != null)
                    {
                        SetVolume(_masterVolume + (delta > 0 ? 5 : -5));
                    }
                }
                return true;

            case WmLButtonDblClk:
                _videoMouseDown = false;
                _videoDragging = false;
                _clickToggleTimer.Stop();
                SetFullscreen(!_isFullscreen);
                return true;

            case WmLButtonDown:
                Activate();
                _videoMouseDown = true;
                _videoDragging = false;
                _dragStartScreen = Cursor.Position;
                _dragStartForm = Location;
                return false;

            case WmMouseMove:
                var cur = Cursor.Position;
                if (_videoMouseDown && !_isFullscreen)
                {
                    var dx = cur.X - _dragStartScreen.X;
                    var dy = cur.Y - _dragStartScreen.Y;
                    if (_videoDragging || Math.Abs(dx) > 6 || Math.Abs(dy) > 6)
                    {
                        _videoDragging = true;
                        _clickToggleTimer.Stop();
                        Location = new Point(_dragStartForm.X + dx, _dragStartForm.Y + dy);
                        return true;
                    }
                }
                if (_isFullscreen && (Math.Abs(cur.X - _lastMouseScreen.X) > 3 || Math.Abs(cur.Y - _lastMouseScreen.Y) > 3))
                {
                    _lastMouseScreen = cur;
                    WakeFullscreenHud();
                }
                return false;

            case WmLButtonUp:
                if (_videoMouseDown)
                {
                    var wasDragging = _videoDragging;
                    _videoMouseDown = false;
                    _videoDragging = false;
                    if (wasDragging)
                    {
                        _settings.FloatingX = Left;
                        _settings.FloatingY = Top;
                        _settings.Save();
                        return true;
                    }
                    _clickToggleTimer.Stop();
                    _clickToggleTimer.Start();
                }
                return false;
        }
        return false;
    }

    public void Play(BridgeMessage command)
    {
        _activePlay = command;
        _lastError = null;
        _appliedVideoAspect = 0;
        _fallbackDuration = command.Duration;
        _skipMode = command.SkipMode ?? 0;
        _introAutoSkipped = false;
        _chapters = command.Chapters?.Where(c => c.End > c.Start).ToList() ?? new List<ChapterRegion>();
        _miniScrubber.SetChapters(_chapters);
        _hud.SetChapters(_chapters);

        ApplyAccentColor(command.AccentColor);

        var titleText = string.IsNullOrWhiteSpace(command.Title) ? "OSM 硬解浮窗" : command.Title;
        var miniText = string.IsNullOrWhiteSpace(command.MiniTitle) ? titleText : command.MiniTitle;
        _fullscreenTitle = titleText;
        _miniTitle.Text = miniText;
        Text = titleText;
        _miniPrevButton.Visible = command.HasPrev;
        _miniNextButton.Visible = command.HasNext;
        _currentLogoUrl = "";
        _keepTitleText = command.KeepTitleText == true;
        _hud.SetTitleLogo(null, _keepTitleText);
        UpdateTitleLogo(command.LogoUrl, _keepTitleText, command.Token);

        if (!Visible)
        {
            TopMost = _pinnedTopMost;
            PositionFloatingWindow(resetCorner: false);
            Show();
            Win32WindowEffects.SetRoundedCorners(Handle, !_isFullscreen);
        }
        else if (!_isFullscreen)
        {
            TopMost = _pinnedTopMost;
        }

        if (command.Fullscreen == true && !_isFullscreen)
            SetFullscreen(true);

        EnsureMpv();
        ShowOverlay(null);
        ShowBufferingSpinner("正在加载硬解播放…");

        if (command.Volume is >= 0 and <= 1.5)
        {
            var vol = command.Volume.Value <= 1.5 ? command.Volume.Value * 100 : command.Volume.Value;
            SetVolume(vol, showOsd: false);
        }

        _linkedAudio.Reset(_mpv, _masterVolume, _masterMuted);
        _reporter.Begin(command);
        _mpv!.Load(command.Url!, command.Headers, command.StartTime, command.Rate, command.UserAgent);
        _danmaku.Attach(_mpv!, command);
        UpdateDanmakuButtonVisual();
        UpdateLinkedAudioButtonVisual();
        RefreshUpdateBannerVisual();
        _uiTimer.Start();
        _linkedSyncTimer.Start();
        PlaybackStarted?.Invoke();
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
            case "linkedAudio":
                if (!string.IsNullOrEmpty(command.SessionId) &&
                    !string.IsNullOrEmpty(_activePlay?.SessionId) &&
                    !string.Equals(command.SessionId, _activePlay.SessionId, StringComparison.Ordinal))
                    break;
                _linkedAudio.ApplyCommand(command, _mpv, _masterVolume, _masterMuted);
                UpdateLinkedAudioButtonVisual();
                break;
            case "metadata":
                if (!string.IsNullOrWhiteSpace(command.Title))
                {
                    _fullscreenTitle = command.Title;
                    _miniTitle.Text = string.IsNullOrWhiteSpace(command.MiniTitle) ? command.Title : command.MiniTitle;
                    Text = command.Title;
                }
                if (!string.IsNullOrWhiteSpace(command.AccentColor))
                    ApplyAccentColor(command.AccentColor);
                if (!string.IsNullOrWhiteSpace(command.LogoUrl))
                    UpdateTitleLogo(command.LogoUrl, command.KeepTitleText ?? _keepTitleText, command.Token ?? _activePlay?.Token);
                _miniPrevButton.Visible = command.HasPrev;
                _miniNextButton.Visible = command.HasNext;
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
            Volume = _masterVolume,
            Rate = _mpv?.Speed ?? 1.0,
            Fullscreen = _isFullscreen,
            Pinned = _pinnedTopMost,
            Hwdec = _mpv?.HwdecCurrent ?? "",
            VideoCodec = _mpv?.VideoCodec ?? "",
            AudioCodec = _linkedAudio.Active && !string.IsNullOrWhiteSpace(_linkedAudio.AudioCodec) ? _linkedAudio.AudioCodec : (_mpv?.AudioCodec ?? ""),
            LinkedAudioAvailable = _linkedAudio.Available,
            LinkedAudioEnabled = _linkedAudio.Enabled,
            LinkedAudioActive = _linkedAudio.Active,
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
        _danmaku.Reset();
        _linkedAudio.Reset(_mpv, _masterVolume, _masterMuted);
        _uiTimer.Stop();
        _linkedSyncTimer.Stop();
        _hideHudTimer.Stop();
        _clickToggleTimer.Stop();
        _mpv?.Stop();
        _bufferingOverlay.HideLoading();
        _headerOverlay.HideOverlay();
        _hud.Hide();
        _hud.SetTitleLogo(null, false);
        _currentLogoUrl = "";
        Interlocked.Increment(ref _logoGeneration);
        _detailsForm.Hide();
        _showDetails = false;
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
        _linkedSyncTimer.Stop();
        _hideHudTimer.Stop();
        _clickToggleTimer.Stop();
        _danmaku.Dispose();
        _linkedAudio.Dispose();
        _reporter.Stop(_mpv?.CurrentTime ?? 0, (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration, completed: false);
        _reporter.Dispose();
        _bufferingOverlay.Dispose();
        _headerOverlay.Dispose();
        _hud.Dispose();
        _detailsForm.Dispose();
        _logoHttp.Dispose();
        _mpv?.Dispose();
        _mpv = null;
    }

    public void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;

        if (_isFullscreen)
        {
            _savedFloatingBounds = Bounds;
            var screen = Screen.FromControl(this);
            _miniBar.Visible = false;
            TopMost = true;
            WindowState = FormWindowState.Normal;
            Win32WindowEffects.ApplyTrueFullscreen(Handle, screen.Bounds);
            _mpv?.SetCursorAutohide(true);
            _hud.PositionOnScreen(screen.Bounds);
            WakeFullscreenHud();
            if (_showDetails && _mpv != null)
            {
                _detailsForm.UpdateDetails(_mpv, screen.Bounds);
                if (!_detailsForm.Visible) _detailsForm.Show(this);
            }
        }
        else
        {
            _hideHudTimer.Stop();
            _hud.Hide();
            _headerOverlay.HideOverlay();
            _mpv?.SetCursorAutohide(false);
            _miniBar.Visible = true;
            TopMost = _pinnedTopMost;
            var target = _savedFloatingBounds.Width >= MinimumSize.Width && _savedFloatingBounds.Height >= MinimumSize.Height
                ? _savedFloatingBounds
                : ComputeFloatingBounds(resetCorner: false);
            Win32WindowEffects.ApplyFloatingBounds(Handle, target, _pinnedTopMost, activate: true);
            if (_showDetails && _mpv != null)
                _detailsForm.UpdateDetails(_mpv, Bounds);
        }
        RefreshUiTick();
    }

    private void ApplyAccentColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        if (PlayerTheme.SetAccentHex(hex))
        {
            _settings.AccentColor = hex.Trim();
            _settings.Save();
        }
        _miniSkipButton.BackColor = PlayerTheme.Accent;
        _updateBannerAction.BackColor = PlayerTheme.Accent;
        _miniScrubber.Invalidate();
        _hud.RefreshAccent();
        _headerOverlay.RefreshVisual();
        UpdateDanmakuButtonVisual();
        UpdateLinkedAudioButtonVisual();
    }

    public void SetAvailableUpdate(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName)) return;
        _availableUpdateTag = tagName.Trim();
        _updateDownloading = false;
        RefreshUpdateBannerVisual();
    }

    public void SetUpdateDownloading(string tagName)
    {
        _availableUpdateTag = tagName.Trim();
        _updateDownloading = true;
        _dismissedUpdateTag = null;
        RefreshUpdateBannerVisual();
    }

    private void RefreshUpdateBannerVisual()
    {
        if (string.IsNullOrWhiteSpace(_availableUpdateTag) ||
            string.Equals(_dismissedUpdateTag, _availableUpdateTag, StringComparison.OrdinalIgnoreCase))
        {
            _updateBanner.Visible = false;
            return;
        }
        _updateBannerLabel.Text = _updateDownloading
            ? $"正在下载 {_availableUpdateTag}…"
            : $"新版本 {_availableUpdateTag} 可用";
        _updateBannerAction.Visible = !_updateDownloading;
        _updateBannerAction.BackColor = PlayerTheme.Accent;
        _updateBannerClose.Visible = !_updateDownloading;
        _updateBanner.Visible = true;
        PositionUpdateBanner();
        _updateBanner.BringToFront();
    }

    private void PositionUpdateBanner()
    {
        if (_updateBanner == null || !_updateBanner.Visible) return;
        var w = Math.Min(236, Math.Max(180, _videoHost.Width - 16));
        _updateBanner.Width = w;
        _updateBanner.Location = new Point(Math.Max(8, _videoHost.Width - w - 10), 10);
    }

    private void ToggleLinkedAudio()
    {
        if (!_linkedAudio.Available || _mpv == null) return;
        var nextEnabled = !_linkedAudio.Enabled;
        _linkedAudio.SetEnabledByUser(nextEnabled, _mpv, _masterVolume, _masterMuted);
        UpdateLinkedAudioButtonVisual();
        if (!string.IsNullOrEmpty(_activePlay?.SessionId))
            ActionRequested?.Invoke(nextEnabled ? "linkedAudioEnable" : "linkedAudioDisable", _activePlay.SessionId);
    }

    private void UpdateLinkedAudioButtonVisual()
    {
        _miniMusicButton.Visible = _linkedAudio.Available;
        if (!_linkedAudio.Available) return;
        _miniMusicButton.ForeColor = _linkedAudio.Enabled ? PlayerTheme.Accent : PlayerTheme.TextMuted;
        _miniMusicButton.Text = _linkedAudio.Busy ? "…" : "♪";
    }

    private void ToggleDanmaku()
    {
        _danmaku.SetEnabled(!_danmaku.Enabled);
        UpdateDanmakuButtonVisual();
    }

    private void UpdateDanmakuButtonVisual()
    {
        _miniDanmakuButton.ForeColor = _danmaku.Enabled ? PlayerTheme.Accent : PlayerTheme.TextMuted;
    }

    private ChapterRegion? ActiveChapterAt(double position, double duration)
    {
        if (duration <= 0 || _chapters.Count == 0) return null;
        return _chapters.FirstOrDefault(c => position >= c.Start && position < c.End);
    }

    private void SkipActiveChapter()
    {
        if (_mpv == null) return;
        var dur = _mpv.Duration > 0 ? _mpv.Duration : _fallbackDuration;
        var chap = ActiveChapterAt(_mpv.CurrentTime, dur);
        if (chap == null) return;
        if (chap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase) && chap.End < dur)
        {
            _mpv.SeekAbsolute(chap.End);
            _mpv.ShowOsd("已跳过片头");
        }
        else
        {
            _mpv.ShowOsd("已跳过片尾");
            OnPlaybackEnded();
        }
    }

    private void WakeFullscreenHud()
    {
        if (!_isFullscreen || !Visible) return;
        var screen = Screen.FromControl(this);
        _hud.PositionOnScreen(screen.Bounds);
        if (!_hud.Visible)
        {
            _hud.TopMost = true;
            _hud.Show(this);
        }
        var reelRunning = _mpv != null && !_mpv.Paused && !_mpv.Buffering && _lastError == null;
        _headerOverlay.ShowOnScreen(this, screen.Bounds, reelRunning);
        _hideHudTimer.Stop();
        if (!(_mpv?.Paused ?? false) && !_menuOpen)
            _hideHudTimer.Start();
    }

    private void ToggleDetails()
    {
        _showDetails = !_showDetails;
        if (!_showDetails || _mpv == null)
        {
            _detailsForm.Hide();
            return;
        }
        var anchor = _isFullscreen ? Screen.FromControl(this).Bounds : Bounds;
        _detailsForm.UpdateDetails(_mpv, anchor);
        _detailsForm.TopMost = true;
        if (!_detailsForm.Visible) _detailsForm.Show(this);
    }

    private void EnsureMpv()
    {
        if (_mpv != null) return;
        _ = _videoHost.Handle;
        _mpv = new MpvPlayer(_videoHost.Handle, _settings.AllowInsecureTls, _settings.Volume);
        _mpv.FileLoaded += () => SafeBeginInvoke(OnFileLoaded);
        _mpv.PlaybackEnded += () => SafeBeginInvoke(OnPlaybackEnded);
        _mpv.PlaybackError += err => SafeBeginInvoke(() => OnPlaybackError(err));
    }

    private void OnFileLoaded()
    {
        if (_mpv == null || _activePlay == null) return;
        ShowOverlay(null);
        _bufferingOverlay.HideLoading();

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
        _bufferingOverlay.HideLoading();
        ShowOverlay(message);
    }

    private void RefreshUiTick()
    {
        if (_mpv == null || !Visible) return;
        var dur = _mpv.Duration > 0 ? _mpv.Duration : _fallbackDuration;
        var pos = Math.Max(0, _mpv.CurrentTime);

        _miniScrubber.SetProgress(pos, dur);
        _miniPlayButton.Text = _mpv.Paused ? "▶" : "⏸";
        _miniMuteButton.Text = _masterMuted || _masterVolume <= 0 ? "🔇" : "🔊";
        UpdateDanmakuButtonVisual();
        UpdateLinkedAudioButtonVisual();

        var activeChap = ActiveChapterAt(pos, dur);
        string? skipLabel = null;
        if (activeChap != null)
        {
            if (_skipMode == 1 && !_introAutoSkipped && activeChap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase) && activeChap.End < dur)
            {
                _introAutoSkipped = true;
                _mpv.SeekAbsolute(activeChap.End);
                _mpv.ShowOsd("已自动跳过片头");
            }
            else if (_skipMode == 0)
            {
                skipLabel = activeChap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase) ? "跳过片头" : "跳过片尾";
            }
        }

        _miniSkipButton.Visible = !string.IsNullOrEmpty(skipLabel);
        if (!string.IsNullOrEmpty(skipLabel))
        {
            _miniSkipButton.Text = skipLabel;
            _miniSkipButton.BackColor = PlayerTheme.Accent;
        }

        if (!_isFullscreen && _mpv.DisplayAspectRatio > 0.05 && Math.Abs(_mpv.DisplayAspectRatio - _appliedVideoAspect) > 0.015)
            AdaptFloatingToVideoAspect(_mpv.DisplayAspectRatio);

        if (_lastError == null)
        {
            ShowOverlay(null);
            if (_mpv.Buffering)
                ShowBufferingSpinner(_mpv.FileIsLoaded ? "正在缓冲…" : "正在加载硬解播放…");
            else
                _bufferingOverlay.HideLoading();
        }

        if (_isFullscreen)
        {
            _hud.UpdateState(
                _fullscreenTitle,
                FormatCodecBadge(),
                pos,
                dur,
                _mpv.Paused,
                _masterMuted,
                _masterVolume,
                _mpv.Speed,
                _mpv.Rotation,
                _danmaku.Enabled,
                _linkedAudio.Available,
                _linkedAudio.Enabled,
                _linkedAudio.Busy,
                skipLabel,
                _miniPrevButton.Visible,
                _miniNextButton.Visible);
            var reelRunning = !_mpv.Paused && !_mpv.Buffering && _lastError == null;
            _headerOverlay.UpdatePlaybackState(reelRunning);
        }

        if (_showDetails && _detailsForm.Visible)
        {
            _detailsForm.UpdateDetails(_mpv, _isFullscreen ? Screen.FromControl(this).Bounds : Bounds, _linkedAudio);
        }

        _reporter.OnTick(pos, dur, _mpv.Paused);
    }

    private string FormatCodecBadge()
    {
        if (_mpv == null) return "libmpv";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_mpv.VideoCodec))
            parts.Add(ShortCodec(_mpv.VideoCodec));
        if (!string.IsNullOrWhiteSpace(_mpv.HwdecCurrent) && _mpv.HwdecCurrent != "no")
            parts.Add(_mpv.HwdecCurrent.ToUpperInvariant());
        if (_linkedAudio.Active && !string.IsNullOrWhiteSpace(_linkedAudio.AudioCodec))
            parts.Add($"♪ {ShortCodec(_linkedAudio.AudioCodec)}");
        else if (!string.IsNullOrWhiteSpace(_mpv.AudioCodec))
            parts.Add($"{ShortCodec(_mpv.AudioCodec)}{(_mpv.AudioChannels > 0 ? $" {_mpv.AudioChannels}ch" : "")}");
        return parts.Count > 0 ? string.Join(" · ", parts) : "libmpv";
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

    private void SetVolume(double volume) => SetVolume(volume, showOsd: true);

    private void SetVolume(double volume, bool showOsd)
    {
        if (_mpv == null) return;
        _masterVolume = Math.Clamp(Math.Round(volume), 0, 150);
        if (_masterVolume > 0 && _masterMuted) _masterMuted = false;
        _linkedAudio.ApplyOutputVolumes(_mpv, _masterVolume, _masterMuted, force: true);
        _settings.Volume = _masterVolume;
        _settings.Save();
        if (showOsd) _mpv.ShowOsd($"音量 {_masterVolume:0}%");
    }

    private void ToggleMute()
    {
        if (_mpv == null) return;
        _masterMuted = !_masterMuted;
        _linkedAudio.ApplyOutputVolumes(_mpv, _masterVolume, _masterMuted, force: true);
        _mpv.ShowOsd(_masterMuted ? "已静音" : $"音量 {_masterVolume:0}%");
    }

    private void TogglePin()
    {
        _pinnedTopMost = !_pinnedTopMost;
        _settings.PinnedTopMost = _pinnedTopMost;
        _settings.Save();
        if (!_isFullscreen) TopMost = _pinnedTopMost;
        _mpv?.ShowOsd(_pinnedTopMost ? "已开启窗口置顶" : "已取消窗口置顶");
    }

    private Rectangle ComputeFloatingBounds(bool resetCorner)
    {
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        var maxW = Math.Max(MinimumSize.Width, (int)(area.Width * 0.90));
        var maxH = Math.Max(MinimumSize.Height, (int)(area.Height * 0.90));
        var w = Math.Clamp(_settings.FloatingWidth, MinimumSize.Width, maxW);
        var h = Math.Clamp(_settings.FloatingHeight, MinimumSize.Height, maxH);
        if (!resetCorner && _settings.FloatingX >= 0 && _settings.FloatingY >= 0)
        {
            var pt = new Point(_settings.FloatingX, _settings.FloatingY);
            var scr = Screen.FromPoint(pt).WorkingArea;
            w = Math.Clamp(w, MinimumSize.Width, Math.Max(MinimumSize.Width, (int)(scr.Width * 0.90)));
            h = Math.Clamp(h, MinimumSize.Height, Math.Max(MinimumSize.Height, (int)(scr.Height * 0.90)));
            return new Rectangle(
                Math.Clamp(pt.X, scr.Left, Math.Max(scr.Left, scr.Right - w)),
                Math.Clamp(pt.Y, scr.Top, Math.Max(scr.Top, scr.Bottom - h)),
                w, h);
        }
        return new Rectangle(
            Math.Max(area.Left, area.Right - w - 18),
            Math.Max(area.Top, area.Bottom - h - 18),
            w, h);
    }

    private void AdaptFloatingToVideoAspect(double aspect, int? explicitTargetWidth = null)
    {
        if (_isFullscreen || !Visible || aspect <= 0.05) return;
        var area = Screen.FromControl(this).WorkingArea;
        var barH = _miniBar.Visible ? _miniBar.Height : 0;
        var minW = MinimumSize.Width;
        var maxW = Math.Max(minW, (int)(area.Width * 0.90));
        var minVideoH = Math.Max(120, MinimumSize.Height - barH);
        var maxVideoH = Math.Max(minVideoH, (int)(area.Height * 0.85) - barH);

        int targetW, targetVideoH;
        if (explicitTargetWidth.HasValue)
        {
            targetW = Math.Clamp(explicitTargetWidth.Value, minW, maxW);
            targetVideoH = Math.Clamp((int)Math.Round(targetW / aspect), minVideoH, maxVideoH);
            targetW = Math.Clamp((int)Math.Round(targetVideoH * aspect), minW, maxW);
        }
        else if (aspect >= 1.0)
        {
            targetW = Math.Clamp(Width, minW, maxW);
            targetVideoH = Math.Clamp((int)Math.Round(targetW / aspect), minVideoH, maxVideoH);
            targetW = Math.Clamp((int)Math.Round(targetVideoH * aspect), minW, maxW);
        }
        else
        {
            // Portrait video (e.g. 9:16): choose a balanced vertical height instead of an overly tall or fat window.
            targetVideoH = Math.Clamp((int)Math.Round(Math.Max(Width, 420) * 1.05), 360, maxVideoH);
            targetW = Math.Clamp((int)Math.Round(targetVideoH * aspect), minW, maxW);
            targetVideoH = Math.Clamp((int)Math.Round(targetW / aspect), minVideoH, maxVideoH);
        }

        var targetH = targetVideoH + barH;
        var anchorRight = Left + Width / 2 >= area.Left + area.Width / 2;
        var anchorBottom = Top + Height / 2 >= area.Top + area.Height / 2;
        var nextX = anchorRight ? Right - targetW : Left;
        var nextY = anchorBottom ? Bottom - targetH : Top;
        nextX = Math.Clamp(nextX, area.Left, Math.Max(area.Left, area.Right - targetW));
        nextY = Math.Clamp(nextY, area.Top, Math.Max(area.Top, area.Bottom - targetH));

        _appliedVideoAspect = aspect;
        _suppressBoundsSave = true;
        try
        {
            Bounds = new Rectangle(nextX, nextY, targetW, targetH);
        }
        finally
        {
            _suppressBoundsSave = false;
        }
        _settings.FloatingWidth = Width;
        _settings.FloatingHeight = Height;
        _settings.FloatingX = Left;
        _settings.FloatingY = Top;
        _settings.Save();
    }

    private void ScaleFloatingWindow(double factor)
    {
        if (_isFullscreen || !Visible) return;
        var aspect = _appliedVideoAspect > 0.05 ? _appliedVideoAspect : (_mpv?.DisplayAspectRatio ?? 0);
        if (aspect <= 0.05)
            aspect = Math.Max(0.5, (double)Width / Math.Max(120, Height - _miniBar.Height));
        var nextW = (int)Math.Round(Width * factor);
        AdaptFloatingToVideoAspect(aspect, explicitTargetWidth: nextW);
        _mpv?.ShowOsd($"浮窗尺寸 {Width}×{Height}");
    }

    private int HitTestResizeEdge(Point screenPt)
    {
        var pt = PointToClient(screenPt);
        if (pt.X < 0 || pt.Y < 0 || pt.X > Width || pt.Y > Height) return 0;
        var left = pt.X <= ResizeGrip;
        var right = pt.X >= Width - ResizeGrip;
        var top = pt.Y <= ResizeGrip;
        var bottom = pt.Y >= Height - ResizeGrip;
        if (left && top) return HtTopLeft;
        if (right && top) return HtTopRight;
        if (left && bottom) return HtBottomLeft;
        if (right && bottom) return HtBottomRight;
        if (left) return HtLeft;
        if (right) return HtRight;
        if (top) return HtTop;
        if (bottom) return HtBottom;
        return 0;
    }

    private static void ApplyResizeCursor(int hit)
    {
        var idc = hit switch
        {
            HtTopLeft or HtBottomRight => IdcSizeNwse,
            HtTopRight or HtBottomLeft => IdcSizeNesw,
            HtLeft or HtRight => IdcSizeWe,
            HtTop or HtBottom => IdcSizeNs,
            _ => 0
        };
        if (idc != 0) SetCursor(LoadCursor(0, idc));
    }

    private void PositionFloatingWindow(bool resetCorner)
    {
        if (_isFullscreen) return;
        Bounds = ComputeFloatingBounds(resetCorner);
    }

    private void WireMiniDrag(Control target)
    {
        target.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || _isFullscreen) return;
            _draggingTitle = true;
            _dragStartScreen = Cursor.Position;
            _dragStartForm = Location;
        };
        target.MouseMove += (_, _) =>
        {
            if (!_draggingTitle || _isFullscreen) return;
            var cur = Cursor.Position;
            Location = new Point(_dragStartForm.X + (cur.X - _dragStartScreen.X), _dragStartForm.Y + (cur.Y - _dragStartScreen.Y));
        };
        target.MouseUp += (_, _) =>
        {
            if (!_draggingTitle) return;
            _draggingTitle = false;
            _settings.FloatingX = Left;
            _settings.FloatingY = Top;
            _settings.Save();
        };
        target.DoubleClick += (_, _) => SnapToBottomRight();
    }

    private void ShowUnifiedMoreMenu(Control anchor)
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = PlayerTheme.CreateDarkMenu();

        var badgeItem = new ToolStripMenuItem(FormatCodecBadge()) { Enabled = false };
        menu.Items.Add(badgeItem);
        menu.Items.Add(new ToolStripSeparator());

        var danmakuSub = new ToolStripMenuItem(_danmaku.Enabled ? "弹幕 (开)" : "弹幕 (关)");
        PopulateDanmakuItems(danmakuSub.DropDownItems);
        menu.Items.Add(danmakuSub);

        var audioSub = new ToolStripMenuItem("音轨");
        PopulateAudioItems(audioSub.DropDownItems);
        menu.Items.Add(audioSub);

        var subSub = new ToolStripMenuItem("字幕");
        PopulateSubtitleItems(subSub.DropDownItems);
        menu.Items.Add(subSub);

        var speedSub = new ToolStripMenuItem($"倍速 ({_mpv.Speed:0.##}×)");
        PopulateSpeedItems(speedSub.DropDownItems);
        menu.Items.Add(speedSub);

        menu.Items.Add(new ToolStripSeparator());

        var detailsItem = new ToolStripMenuItem("播放详情") { Checked = _showDetails };
        detailsItem.Click += (_, _) => ToggleDetails();
        menu.Items.Add(detailsItem);

        var sizeSub = new ToolStripMenuItem("浮窗大小（拖边缘 / Ctrl+滚轮）");
        foreach (var (label, widthPx) in new[] { ("迷你 (380px)", 380), ("标准 (520px)", 520), ("大窗 (720px)", 720), ("超大 (960px)", 960) })
        {
            var preset = new ToolStripMenuItem(label);
            preset.Click += (_, _) =>
            {
                var aspect = _appliedVideoAspect > 0.05 ? _appliedVideoAspect : (_mpv?.DisplayAspectRatio ?? (16.0 / 9.0));
                AdaptFloatingToVideoAspect(aspect, explicitTargetWidth: widthPx);
            };
            sizeSub.DropDownItems.Add(preset);
        }
        menu.Items.Add(sizeSub);

        var pinItem = new ToolStripMenuItem("窗口置顶") { Checked = _pinnedTopMost };
        pinItem.Click += (_, _) => TogglePin();
        menu.Items.Add(pinItem);

        var snapItem = new ToolStripMenuItem("复位到右下角");
        snapItem.Click += (_, _) => SnapToBottomRight();
        menu.Items.Add(snapItem);

        ShowPopupAbove(menu, anchor);
    }

    private void ShowDanmakuMenu(Control anchor)
    {
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateDanmakuItems(menu.Items);
        ShowPopupAbove(menu, anchor);
    }

    private void PopulateDanmakuItems(ToolStripItemCollection items)
    {
        var toggle = new ToolStripMenuItem("开启弹幕 (D)") { Checked = _danmaku.Enabled };
        toggle.Click += (_, _) => ToggleDanmaku();
        items.Add(toggle);

        var theme = new ToolStripMenuItem("弹幕跟随主题色") { Checked = _settings.DanmakuThemeColor };
        theme.Click += (_, _) =>
        {
            _settings.DanmakuThemeColor = !_settings.DanmakuThemeColor;
            _settings.Save();
            _danmaku.InvalidateLayout();
        };
        items.Add(theme);
        items.Add(new ToolStripSeparator());

        var rowsMenu = new ToolStripMenuItem($"显示行数 ({_settings.DanmakuRows})");
        foreach (var r in new[] { 4, 6, 8, 10, 12, 16 })
        {
            var item = new ToolStripMenuItem($"{r} 行") { Checked = _settings.DanmakuRows == r };
            item.Click += (_, _) => { _settings.DanmakuRows = r; _settings.Save(); _danmaku.InvalidateLayout(); };
            rowsMenu.DropDownItems.Add(item);
        }
        items.Add(rowsMenu);

        var densityMenu = new ToolStripMenuItem($"弹幕密度 ({_settings.DanmakuDensity}%)");
        foreach (var d in new[] { 30, 50, 75, 100 })
        {
            var item = new ToolStripMenuItem($"{d}%") { Checked = _settings.DanmakuDensity == d };
            item.Click += (_, _) => { _settings.DanmakuDensity = d; _settings.Save(); _danmaku.InvalidateLayout(); };
            densityMenu.DropDownItems.Add(item);
        }
        items.Add(densityMenu);

        var fontMenu = new ToolStripMenuItem($"弹幕字号 ({_settings.DanmakuFontSize})");
        foreach (var fs in new[] { 18, 21, 24, 28, 32 })
        {
            var item = new ToolStripMenuItem($"{fs} px") { Checked = _settings.DanmakuFontSize == fs };
            item.Click += (_, _) => { _settings.DanmakuFontSize = fs; _settings.Save(); _danmaku.InvalidateLayout(); };
            fontMenu.DropDownItems.Add(item);
        }
        items.Add(fontMenu);

        var opacityMenu = new ToolStripMenuItem($"不透明度 ({_settings.DanmakuOpacity}%)");
        foreach (var op in new[] { 50, 70, 85, 100 })
        {
            var item = new ToolStripMenuItem($"{op}%") { Checked = _settings.DanmakuOpacity == op };
            item.Click += (_, _) => { _settings.DanmakuOpacity = op; _settings.Save(); };
            opacityMenu.DropDownItems.Add(item);
        }
        items.Add(opacityMenu);

        var speedMenu = new ToolStripMenuItem($"弹幕速度 ({_settings.DanmakuSpeed:0.##}×)");
        foreach (var sp in new[] { 0.75, 1.0, 1.25, 1.5 })
        {
            var item = new ToolStripMenuItem($"{sp:0.##}×") { Checked = Math.Abs(_settings.DanmakuSpeed - sp) < 0.01 };
            item.Click += (_, _) => { _settings.DanmakuSpeed = sp; _settings.Save(); _danmaku.InvalidateLayout(); };
            speedMenu.DropDownItems.Add(item);
        }
        items.Add(speedMenu);
    }

    private void ShowAudioMenu(Control anchor)
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateAudioItems(menu.Items);
        ShowPopupAbove(menu, anchor);
    }

    private void ShowSubtitleMenu(Control anchor)
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateSubtitleItems(menu.Items);
        ShowPopupAbove(menu, anchor);
    }

    private void ShowSpeedMenu(Control anchor)
    {
        if (_mpv == null) return;
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateSpeedItems(menu.Items);
        ShowPopupAbove(menu, anchor);
    }

    private void PopulateAudioItems(ToolStripItemCollection items)
    {
        if (_mpv == null) return;
        var tracks = _mpv.Tracks.Where(t => t.Type == "audio").ToList();
        if (tracks.Count == 0 && !_linkedAudio.Available)
        {
            items.Add(new ToolStripMenuItem("暂无可用音轨") { Enabled = false });
            return;
        }
        foreach (var track in tracks)
        {
            var item = new ToolStripMenuItem(track.DisplayLabel()) { Checked = track.Selected && !_linkedAudio.Enabled };
            var id = track.Id.ToString();
            item.Click += (_, _) =>
            {
                if (_linkedAudio.Enabled)
                {
                    _linkedAudio.SetEnabledByUser(false, _mpv, _masterVolume, _masterMuted);
                    UpdateLinkedAudioButtonVisual();
                    if (!string.IsNullOrEmpty(_activePlay?.SessionId))
                        ActionRequested?.Invoke("linkedAudioDisable", _activePlay.SessionId);
                }
                _mpv.SetAudioTrack(id);
                _mpv.ShowOsd($"音轨：{track.DisplayLabel()}");
            };
            items.Add(item);
        }

        if (_linkedAudio.Available)
        {
            if (tracks.Count > 0) items.Add(new ToolStripSeparator());
            var label = _linkedAudio.Busy ? "♪ 音乐原声（准备中…）" : "♪ 音乐原声";
            var musicItem = new ToolStripMenuItem(label) { Checked = _linkedAudio.Enabled };
            musicItem.Click += (_, _) =>
            {
                if (!_linkedAudio.Enabled) ToggleLinkedAudio();
            };
            items.Add(musicItem);
        }
    }

    private void PopulateSubtitleItems(ToolStripItemCollection items)
    {
        if (_mpv == null) return;
        var tracks = _mpv.Tracks.Where(t => t.Type == "sub").ToList();
        var offItem = new ToolStripMenuItem("关闭字幕") { Checked = !tracks.Any(t => t.Selected) };
        offItem.Click += (_, _) =>
        {
            _mpv.SetSubtitleTrack("no");
            _mpv.ShowOsd("字幕：关闭");
        };
        items.Add(offItem);

        foreach (var track in tracks)
        {
            var item = new ToolStripMenuItem(track.DisplayLabel()) { Checked = track.Selected };
            var id = track.Id.ToString();
            item.Click += (_, _) =>
            {
                _mpv.SetSubtitleTrack(id);
                _mpv.ShowOsd($"字幕：{track.DisplayLabel()}");
            };
            items.Add(item);
        }

        items.Add(new ToolStripSeparator());

        var delayLabel = _mpv.SubtitleDelay == 0 ? "0s" : $"{(_mpv.SubtitleDelay > 0 ? "+" : "")}{_mpv.SubtitleDelay:0.0}s";
        var offsetMenu = new ToolStripMenuItem($"字幕偏移 ({delayLabel})");
        foreach (var (label, delta) in new[] { ("提前 0.5 秒", -0.5), ("提前 0.1 秒", -0.1), ("延后 0.1 秒", 0.1), ("延后 0.5 秒", 0.5) })
        {
            var step = new ToolStripMenuItem(label);
            step.Click += (_, _) => _mpv.AdjustSubtitleDelay(delta);
            offsetMenu.DropDownItems.Add(step);
        }
        var resetDelay = new ToolStripMenuItem("偏移归零");
        resetDelay.Click += (_, _) => _mpv.SetSubtitleDelay(0);
        offsetMenu.DropDownItems.Add(new ToolStripSeparator());
        offsetMenu.DropDownItems.Add(resetDelay);
        items.Add(offsetMenu);

        var sizeMenu = new ToolStripMenuItem($"字幕大小 ({Math.Round(_mpv.SubtitleScale * 100)}%)");
        foreach (var scale in new[] { 0.7, 0.85, 1.0, 1.2, 1.4, 1.7 })
        {
            var sizeItem = new ToolStripMenuItem($"{Math.Round(scale * 100)}%") { Checked = Math.Abs(_mpv.SubtitleScale - scale) < 0.05 };
            sizeItem.Click += (_, _) => _mpv.SetSubtitleScale(scale);
            sizeMenu.DropDownItems.Add(sizeItem);
        }
        items.Add(sizeMenu);
    }

    private void PopulateSpeedItems(ToolStripItemCollection items)
    {
        if (_mpv == null) return;
        foreach (var speed in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            var item = new ToolStripMenuItem($"{speed:0.##}×") { Checked = Math.Abs(_mpv.Speed - speed) < 0.01 };
            item.Click += (_, _) => _mpv.SetSpeed(speed);
            items.Add(item);
        }
    }

    private void ShowPopupAbove(ContextMenuStrip menu, Control anchor)
    {
        _menuOpen = true;
        _hud.MenuOpen = true;
        _hideHudTimer.Stop();
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            _hud.MenuOpen = false;
            if (_isFullscreen) WakeFullscreenHud();
        };
        var pref = menu.GetPreferredSize(Size.Empty);
        menu.Show(anchor, new Point(Math.Min(0, anchor.Width - pref.Width), -pref.Height - 4));
    }

    private Rectangle VideoHostScreenBounds()
    {
        if (!_videoHost.IsHandleCreated) return Bounds;
        return _videoHost.RectangleToScreen(_videoHost.ClientRectangle);
    }

    private void ShowBufferingSpinner(string message)
    {
        if (!Visible || _closingApp) return;
        _bufferingOverlay.ShowLoading(this, VideoHostScreenBounds(), message, compact: !_isFullscreen);
    }

    private void UpdateTitleLogo(string? logoUrl, bool keepTitleText, string? token)
    {
        _keepTitleText = keepTitleText;
        var clean = (logoUrl ?? "").Trim();
        if (string.IsNullOrEmpty(clean) || string.Equals(clean, _currentLogoUrl, StringComparison.Ordinal))
            return;
        _currentLogoUrl = clean;
        var gen = Interlocked.Increment(ref _logoGeneration);
        _ = LoadTitleLogoAsync(clean, keepTitleText, token, gen);
    }

    private async Task LoadTitleLogoAsync(string url, bool keepTitleText, string? token, long generation)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.TryAddWithoutValidation("X-Emby-Token", token);
            using var res = await _logoHttp.SendAsync(req);
            if (!res.IsSuccessStatusCode) return;
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || Volatile.Read(ref _logoGeneration) != generation || _closingApp) return;

            using var ms = new MemoryStream(bytes);
            using var decoded = Image.FromStream(ms);
            var copy = new Bitmap(decoded);
            SafeBeginInvoke(() =>
            {
                if (Volatile.Read(ref _logoGeneration) != generation || _closingApp)
                {
                    copy.Dispose();
                    return;
                }
                _hud.SetTitleLogo(copy, keepTitleText);
            });
        }
        catch
        {
            // Keep text title cleanly when logo image cannot be loaded.
        }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool IsChild(nint hWndParent, nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint LoadCursor(nint hInstance, int lpCursorName);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint hCursor);
}
