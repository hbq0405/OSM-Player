using System.Diagnostics;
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
    private const int WmCaptureChanged = 0x0215;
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
    private readonly SubtitleTranslationController _subtitleTranslation;
    private readonly VideoHostPanel _videoHost;
    private readonly Label _statusOverlay;
    private readonly CinemaOverlayForm _overlay;
    private readonly BufferingOverlayForm _bufferingOverlay;
    private readonly PlaybackDetailsForm _detailsForm;
    private readonly BlurayMenuForm _blurayMenuForm;
    private readonly HttpClient _logoHttp;
    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly System.Windows.Forms.Timer _linkedSyncTimer;
    private readonly System.Windows.Forms.Timer _hideOverlayTimer;
    private readonly System.Windows.Forms.Timer _clickToggleTimer;

    private MpvPlayer? _mpv;
    private BridgeMessage? _activePlay;
    private BlurayDisc? _blurayDisc;
    private BlurayPlaylist? _activeBlurayPlaylist;
    private CancellationTokenSource? _blurayOpenCts;
    private long _blurayGeneration;
    private bool _blurayLoading;
    private bool _blurayFallbackAttempted;
    private PreviewBifStore? _previewBif;
    private CancellationTokenSource? _previewCts;
    private long _previewGeneration;
    private string _titleText = "OSM 硬解浮窗";
    private string _subtitleText = "";
    private string _currentLogoUrl = "";
    private bool _keepTitleText;
    private long _logoGeneration;
    private List<ChapterRegion> _chapters = new();
    private int _skipMode;
    private bool _introAutoSkipped;
    private readonly HashSet<string> _autoSkippedChapters = new(StringComparer.OrdinalIgnoreCase);
    private bool _outroAutoSkipped;
    private bool _outroSkipCancelled;
    private long _outroCountdownStartTicks;
    private int _outroCountdownSeconds;
    private double _masterVolume;
    private bool _masterMuted;
    private string? _availableUpdateTag;
    private string? _dismissedUpdateTag;
    private bool _updateDownloading;
    private bool _hasPrev;
    private bool _hasNext;
    private bool _isFullscreen;
    private bool _fullscreenCursorHidden;
    private bool _pinnedTopMost;
    private bool _showDetails;
    private bool _menuOpen;
    private Rectangle _savedFloatingBounds;
    private Point _dragStartScreen;
    private Point _dragStartForm;
    private Point _overlayDragOrigin;
    private bool _overlayDragging;
    private bool _videoMouseDown;
    private bool _videoDragging;
    private Point _lastMouseScreen;
    private string _endedSessionId = "";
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
    public bool IsOverlayVisible => _overlay.Visible;
    public bool IsFullscreenCursorHidden => _fullscreenCursorHidden;
    public string DanmakuBackend => _danmaku.Backend;
    public double DanmakuFps => _danmaku.RenderedFps;
    public MpvPlayer? Engine => _mpv;
    public BlurayDisc? ActiveBlurayDisc => _blurayDisc;
    public BlurayPlaylist? ActiveBlurayPlaylist => _activeBlurayPlaylist;
    public int PreviewBifFrameCount => _previewBif?.FrameCount ?? 0;
    public int LinkedAudioHardSeekCount => _linkedAudio.HardSeekCount;
    public Rectangle VideoHostBounds => _videoHost.Bounds;

    public PlayerForm(AppSettings settings)
    {
        _settings = settings;
        PlayerTheme.SetAccentHex(settings.AccentColor);
        _reporter = new OsmSessionReporter(settings.AllowInsecureTls);
        _danmaku = new DanmakuOverlayController(settings);
        _danmaku.SetAccentColor(PlayerTheme.Accent);
        _linkedAudio = new LinkedAudioSyncController(
            settings,
            (text, ms) => _mpv?.ShowOsd(text, ms),
            () => SafeBeginInvoke(PushOverlayState));
        _subtitleTranslation = new SubtitleTranslationController(settings.AllowInsecureTls, SafeBeginInvoke);
        _masterVolume = Math.Clamp(settings.Volume, 0, 150);
        _pinnedTopMost = settings.PinnedTopMost;

        Text = "OSM 硬解浮窗";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = _pinnedTopMost;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        ForeColor = PlayerTheme.TextPrimary;
        DoubleBuffered = true;
        KeyPreview = true;
        MinimumSize = new Size(320, 180);
        var initArea = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        Size = new Size(
            Math.Clamp(settings.FloatingWidth, 320, Math.Max(320, (int)(initArea.Width * 0.9))),
            Math.Clamp(settings.FloatingHeight, 180, Math.Max(180, (int)(initArea.Height * 0.9))));
        Padding = Padding.Empty;

        _videoHost = new VideoHostPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black
        };

        _statusOverlay = new Label
        {
            AutoSize = true,
            BackColor = Color.FromArgb(205, 16, 20, 20),
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
            Padding = new Padding(14, 8, 14, 8),
            Visible = false
        };
        _videoHost.Controls.Add(_statusOverlay);
        Controls.Add(_videoHost);

        _overlay = new CinemaOverlayForm();
        _overlay.PinClicked += TogglePin;
        _overlay.MinimizeClicked += MinimizeToTaskbar;
        _overlay.FullscreenClicked += () => SetFullscreen(!_isFullscreen);
        _overlay.CloseClicked += () => StopAndHide(notifyWeb: true);
        _overlay.PlayPauseClicked += () => { _mpv?.TogglePause(); WakeOverlay(); };
        _overlay.PrevClicked += () =>
        {
            _mpv?.ShowOsd("正在切换上一集…");
            ActionRequested?.Invoke("prev", _activePlay?.SessionId ?? "");
        };
        _overlay.NextClicked += () =>
        {
            _mpv?.ShowOsd("正在切换下一集…");
            ActionRequested?.Invoke("next", _activePlay?.SessionId ?? "");
        };
        _overlay.SeekRequested += sec => { CancelOutroCountdown(); _mpv?.SeekAbsolute(sec); WakeOverlay(); };
        _overlay.MuteClicked += () => { ToggleMute(); WakeOverlay(); };
        _overlay.VolumeRequested += vol => SetVolume(vol, showOsd: false);
        _overlay.SpeedMenuRequested += ShowSpeedMenu;
        _overlay.LinkedAudioClicked += ToggleLinkedAudio;
        _overlay.DanmakuToggleClicked += ToggleDanmaku;
        _overlay.DanmakuMenuRequested += ShowDanmakuMenu;
        _overlay.SubtitleMenuRequested += ShowSubtitleMenu;
        _overlay.AudioMenuRequested += ShowAudioMenu;
        _overlay.SettingsMenuRequested += ShowSettingsMenu;
        _overlay.BlurayMenuClicked += ToggleBlurayMenu;
        _overlay.SkipClicked += SkipActiveChapter;
        _overlay.UpdateClicked += () => UpdateRequested?.Invoke();
        _overlay.UpdateDismissed += () =>
        {
            _dismissedUpdateTag = _availableUpdateTag;
            PushOverlayState();
        };
        _overlay.UserActivity += WakeOverlay;
        _overlay.WheelEvent += (delta, ctrl) =>
        {
            if (delta == 0) return;
            if (!_isFullscreen && ctrl) ScaleFloatingWindow(delta > 0 ? 1.10 : 1.0 / 1.10);
            else if (_mpv != null) SetVolume(_masterVolume + (delta > 0 ? 5 : -5));
        };
        _overlay.WindowDragDelta += (dx, dy) =>
        {
            if (_isFullscreen) return;
            if (!_overlayDragging)
            {
                _overlayDragging = true;
                _overlayDragOrigin = Location;
            }
            Location = new Point(_overlayDragOrigin.X + dx, _overlayDragOrigin.Y + dy);
        };
        _overlay.WindowDragFinished += () =>
        {
            _overlayDragging = false;
            _overlayDragOrigin = Point.Empty;
            if (!_isFullscreen)
            {
                _settings.FloatingX = Left;
                _settings.FloatingY = Top;
                _settings.Save();
            }
        };
        _overlay.ResizeHitTest += HitTestResizeEdge;
        _overlay.ResizeStartRequested += hit =>
        {
            if (_isFullscreen) return;
            Activate();
            ReleaseCapture();
            SendMessage(Handle, WmNcLButtonDown, hit, 0);
        };

        _bufferingOverlay = new BufferingOverlayForm();
        _detailsForm = new PlaybackDetailsForm();
        _blurayMenuForm = new BlurayMenuForm();
        _blurayMenuForm.PlaylistSelected += SwitchBlurayPlaylist;
        _blurayMenuForm.ChapterSelected += ch =>
        {
            if (_mpv == null) return;
            _mpv.SeekAbsolute(ch.StartSeconds);
            _mpv.ShowOsd($"跳转至 {ch.Title}");
            WakeOverlay();
        };
        _blurayMenuForm.AudioTrackSelected += aid =>
        {
            if (_mpv == null) return;
            _mpv.SetAudioTrack(aid);
            _mpv.RefreshTracks();
            PushOverlayState();
        };
        _blurayMenuForm.SubtitleTrackSelected += sid =>
        {
            if (_mpv == null) return;
            _subtitleTranslation.SetEnabled(false);
            _mpv.SetSubtitleTrack(sid);
            _mpv.RefreshTracks();
            PushOverlayState();
        };
        _blurayMenuForm.MenuClosed += () =>
        {
            _menuOpen = false;
            PushOverlayState();
            WakeOverlay();
        };

        var logoHandler = new HttpClientHandler();
        if (settings.AllowInsecureTls)
            logoHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        _logoHttp = new HttpClient(logoHandler) { Timeout = TimeSpan.FromSeconds(25) };

        _uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _uiTimer.Tick += (_, _) => RefreshUiTick();

        _linkedSyncTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _linkedSyncTimer.Tick += (_, _) =>
        {
            if (_linkedAudio.Enabled || _linkedAudio.Active)
                _linkedAudio.Tick(_mpv, _masterVolume, _masterMuted);
        };

        _hideOverlayTimer = new System.Windows.Forms.Timer { Interval = 2600 };
        _hideOverlayTimer.Tick += (_, _) =>
        {
            _hideOverlayTimer.Stop();
            if (!Visible || _menuOpen || (_mpv?.Paused ?? false) || _overlay.IsDraggingControl || _overlay.IsPointerOverControls || _outroCountdownSeconds > 0)
                return;
            _lastMouseScreen = Cursor.Position;
            _overlay.FadeOut();
            if (_isFullscreen) SetFullscreenCursorHidden(true);
        };
        _overlay.PointerLeftOverlay += () =>
        {
            if (Visible && _overlay.Visible && !_menuOpen && !(_mpv?.Paused ?? false))
            {
                _hideOverlayTimer.Stop();
                _hideOverlayTimer.Start();
            }
        };

        _clickToggleTimer = new System.Windows.Forms.Timer { Interval = 190 };
        _clickToggleTimer.Tick += (_, _) =>
        {
            _clickToggleTimer.Stop();
            _mpv?.TogglePause();
            WakeOverlay();
        };

        PositionFloatingWindow(resetCorner: false);
        Application.AddMessageFilter(this);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32WindowEffects.SetRoundedCorners(Handle, !_isFullscreen);
        Win32WindowEffects.ApplyTopMost(this, EffectiveTopMost);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (_overlay != null && Visible && WindowState != FormWindowState.Minimized)
            _overlay.SyncBounds(Bounds);
        if (_bufferingOverlay != null && _bufferingOverlay.Visible)
            _bufferingOverlay.Reposition(VideoHostScreenBounds(), !_isFullscreen);
        SyncDanmakuOverlay();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_statusOverlay == null) return;

        if (WindowState == FormWindowState.Minimized)
        {
            SetFullscreenCursorHidden(false);
            _overlay.HideImmediate();
            _bufferingOverlay.HideLoading();
            _danmaku.HideOverlay();
            return;
        }
        if (ShowInTaskbar && !_isFullscreen)
        {
            ShowInTaskbar = false;
            Win32WindowEffects.SetRoundedCorners(Handle, true);
            ApplyWindowTopMost(EffectiveTopMost);
        }

        CenterOverlay();
        if (_overlay != null && Visible)
            _overlay.SyncBounds(Bounds);
        if (_bufferingOverlay != null && _bufferingOverlay.Visible)
            _bufferingOverlay.Reposition(VideoHostScreenBounds(), !_isFullscreen);
        SyncDanmakuOverlay();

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
        if (m.Msg == WmSetCursor && _fullscreenCursorHidden && (m.LParam.ToInt64() & 0xFFFF) == HtClient)
        {
            SetCursor(0);
            m.Result = 1;
            return;
        }

        if (m.Msg == WmSizing && !_isFullscreen && m.LParam != 0)
        {
            var aspect = _appliedVideoAspect > 0.05 ? _appliedVideoAspect : (_mpv?.DisplayAspectRatio ?? 0);
            if (aspect > 0.05)
            {
                var rect = Marshal.PtrToStructure<NativeRect>(m.LParam);
                var work = Screen.FromControl(this).WorkingArea;
                var minW = MinimumSize.Width;
                var maxW = Math.Max(minW, (int)(work.Width * 0.92));
                var minH = MinimumSize.Height;
                var maxH = Math.Max(minH, (int)(work.Height * 0.92));
                var edge = (int)m.WParam;

                var w = rect.Right - rect.Left;
                var h = rect.Bottom - rect.Top;
                if (edge is WmszTop or WmszBottom)
                {
                    h = Math.Clamp(h, minH, maxH);
                    w = Math.Clamp((int)Math.Round(h * aspect), minW, maxW);
                    h = Math.Clamp((int)Math.Round(w / aspect), minH, maxH);
                    if (edge == WmszTop) rect.Top = rect.Bottom - h;
                    else rect.Bottom = rect.Top + h;
                    if (rect.Right >= work.Left + work.Width / 2) rect.Left = rect.Right - w;
                    else rect.Right = rect.Left + w;
                }
                else
                {
                    w = Math.Clamp(w, minW, maxW);
                    h = Math.Clamp((int)Math.Round(w / aspect), minH, maxH);
                    w = Math.Clamp((int)Math.Round(h * aspect), minW, maxW);
                    if (edge is WmszLeft or WmszTopLeft or WmszBottomLeft) rect.Left = rect.Right - w;
                    else rect.Right = rect.Left + w;
                    if (edge is WmszTopLeft or WmszTopRight) rect.Top = rect.Bottom - h;
                    else rect.Bottom = rect.Top + h;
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
                WakeOverlay();
                break;
            case Keys.Left:
                e.Handled = true;
                _mpv?.SeekRelative(-10);
                WakeOverlay();
                break;
            case Keys.Right:
                e.Handled = true;
                _mpv?.SeekRelative(10);
                WakeOverlay();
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
            case Keys.B:
                if (_blurayDisc != null)
                {
                    e.Handled = true;
                    ToggleBlurayMenu();
                }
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
            case Keys.Escape when _outroCountdownSeconds > 0:
                e.Handled = true;
                _outroSkipCancelled = true;
                CancelOutroCountdown();
                _mpv?.ShowOsd("已取消自动跳过片尾");
                PushOverlayState();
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
        if (m.HWnd != Handle && !IsChild(Handle, m.HWnd)) return false;

        if (!_isFullscreen && !_menuOpen)
        {
            if (m.Msg == WmSetCursor || m.Msg == WmMouseMove)
            {
                var hit = HitTestResizeEdge(Cursor.Position);
                if (hit != 0 && !_videoDragging)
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
                    _clickToggleTimer.Stop();
                    ReleaseCapture();
                    SendMessage(Handle, WmNcLButtonDown, hit, 0);
                    return true;
                }
            }
        }

        if (m.HWnd != _videoHost.Handle && !IsChild(_videoHost.Handle, m.HWnd)) return false;

        switch (m.Msg)
        {
            case WmMouseWheel:
                var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    if (!_isFullscreen && (ModifierKeys & Keys.Control) == Keys.Control)
                        ScaleFloatingWindow(delta > 0 ? 1.10 : 1.0 / 1.10);
                    else if (_mpv != null)
                        SetVolume(_masterVolume + (delta > 0 ? 5 : -5));
                }
                return true;

            case WmLButtonDblClk:
                if (_videoDragging) ReleaseCapture();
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
                    if ((Control.MouseButtons & MouseButtons.Left) != MouseButtons.Left)
                    {
                        if (_videoDragging) ReleaseCapture();
                        _videoMouseDown = false;
                        _videoDragging = false;
                    }
                    else
                    {
                        var dx = cur.X - _dragStartScreen.X;
                        var dy = cur.Y - _dragStartScreen.Y;
                        if (_videoDragging || Math.Abs(dx) > 6 || Math.Abs(dy) > 6)
                        {
                            if (!_videoDragging)
                            {
                                _videoDragging = true;
                                _clickToggleTimer.Stop();
                                SetCapture(_videoHost.Handle);
                            }
                            Location = new Point(_dragStartForm.X + dx, _dragStartForm.Y + dy);
                            return true;
                        }
                    }
                }
                if (!_videoDragging && !_overlay.IsDraggingControl &&
                    (Math.Abs(cur.X - _lastMouseScreen.X) > 3 || Math.Abs(cur.Y - _lastMouseScreen.Y) > 3))
                {
                    _lastMouseScreen = cur;
                    WakeOverlay();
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
                        ReleaseCapture();
                        _settings.FloatingX = Left;
                        _settings.FloatingY = Top;
                        _settings.Save();
                        return true;
                    }
                    _clickToggleTimer.Stop();
                    _clickToggleTimer.Start();
                }
                return false;

            case WmCaptureChanged:
                if (_videoMouseDown || _videoDragging)
                {
                    var wasDragging = _videoDragging;
                    _videoMouseDown = false;
                    _videoDragging = false;
                    if (wasDragging && !_isFullscreen)
                    {
                        _settings.FloatingX = Left;
                        _settings.FloatingY = Top;
                        _settings.Save();
                    }
                }
                return false;
        }
        return false;
    }

    public void Play(BridgeMessage command)
    {
        _activePlay = command;
        _endedSessionId = "";
        _overlayDragging = false;
        _videoMouseDown = false;
        _videoDragging = false;
        _lastError = null;
        _appliedVideoAspect = 0;
        _fallbackDuration = command.Duration;
        _skipMode = command.SkipMode ?? 0;
        _introAutoSkipped = false;
        _autoSkippedChapters.Clear();
        _outroAutoSkipped = false;
        _outroSkipCancelled = false;
        _outroCountdownStartTicks = 0;
        _outroCountdownSeconds = 0;
        _chapters = command.Chapters?.Where(c => c.End > c.Start).ToList() ?? new List<ChapterRegion>();

        ApplyAccentColor(command.AccentColor);

        _titleText = string.IsNullOrWhiteSpace(command.Title) ? "OSM 硬解浮窗" : command.Title;
        _subtitleText = command.Subtitle ?? "";
        Text = _titleText;
        _hasPrev = command.HasPrev;
        _hasNext = command.HasNext;
        _currentLogoUrl = "";
        _keepTitleText = command.KeepTitleText == true;
        _overlay.SetTitleLogo(null);
        UpdateTitleLogo(command.LogoUrl, _keepTitleText, command.Token);
        StartPreviewBifLoad(command);

        var wasHidden = !Visible;
        var wasMinimized = WindowState == FormWindowState.Minimized;
        if (wasMinimized)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Normal;
        }

        var shouldStartFullscreen = command.Fullscreen == true ||
            (command.Fullscreen != false && _settings.DefaultFullscreen && (wasHidden || wasMinimized));

        if (!Visible)
        {
            PositionFloatingWindow(resetCorner: false);
            if (shouldStartFullscreen && !_isFullscreen)
            {
                _savedFloatingBounds = Bounds;
                _isFullscreen = true;
                var screen = Screen.FromControl(this);
                ShowInTaskbar = false;
                TopMost = true;
                WindowState = FormWindowState.Normal;
                Bounds = screen.Bounds;
                Show();
                ApplyWindowTopMost(true);
                Win32WindowEffects.ApplyTrueFullscreen(Handle, screen.Bounds);
            }
            else
            {
                TopMost = _pinnedTopMost;
                Show();
                ApplyWindowTopMost(_pinnedTopMost);
                Win32WindowEffects.SetRoundedCorners(Handle, !_isFullscreen);
            }
        }
        else if (!_isFullscreen)
        {
            ApplyWindowTopMost(_pinnedTopMost);
            SyncChildOverlaysTopMost();
            if (shouldStartFullscreen)
                SetFullscreen(true);
        }

        EnsureMpv();
        ShowOverlay(null);
        ShowBufferingSpinner("正在加载硬解播放…");

        if (command.Volume is >= 0 and <= 1.5)
        {
            var vol = command.Volume.Value <= 1.5 ? command.Volume.Value * 100 : command.Volume.Value;
            SetVolume(vol, showOsd: false);
        }

        _linkedAudio.Reset(_mpv, _masterVolume, _masterMuted);
        _blurayMenuForm.HideMenu();
        CloseBlurayDisc();
        _blurayFallbackAttempted = false;
        _reporter.Begin(command);
        if (IsBlurayIsoCommand(command))
        {
            ShowBufferingSpinner("正在解析蓝光原盘目录…");
            StartBlurayOpen(command, probeFirst: false);
        }
        else
        {
            _mpv!.Load(command.Url!, command.Headers, command.StartTime, command.Rate, command.UserAgent);
        }
        _danmaku.Attach(_mpv!, command);
        _subtitleTranslation.Attach(_mpv!, command);
        PushOverlayState();
        WakeOverlay();
        SyncDanmakuOverlay();
        _uiTimer.Start();
        _linkedSyncTimer.Start();
        PlaybackStarted?.Invoke();
    }

    public void UpdateControls(BridgeMessage command)
    {
        switch (command.Type)
        {
            case "pause":
                var wantPaused = command.Paused ?? true;
                _mpv?.SetPaused(wantPaused);
                if (wantPaused)
                {
                    _hideOverlayTimer.Stop();
                    SetFullscreenCursorHidden(false);
                }
                else if (Visible && _overlay.Visible && !_menuOpen)
                {
                    _hideOverlayTimer.Stop();
                    _hideOverlayTimer.Start();
                }
                PushOverlayState();
                break;
            case "seek":
                CancelOutroCountdown();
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
                if (!string.IsNullOrEmpty(command.SessionId) &&
                    !string.IsNullOrEmpty(_activePlay?.SessionId) &&
                    !string.Equals(command.SessionId, _activePlay.SessionId, StringComparison.Ordinal))
                    break;
                StopAndHide(notifyWeb: false);
                break;
            case "linkedAudio":
                if (!string.IsNullOrEmpty(command.SessionId) &&
                    !string.IsNullOrEmpty(_activePlay?.SessionId) &&
                    !string.Equals(command.SessionId, _activePlay.SessionId, StringComparison.Ordinal))
                    break;
                _linkedAudio.ApplyCommand(command, _mpv, _masterVolume, _masterMuted);
                PushOverlayState();
                break;
            case "metadata":
                if (!string.IsNullOrEmpty(command.SessionId) &&
                    !string.IsNullOrEmpty(_activePlay?.SessionId) &&
                    !string.Equals(command.SessionId, _activePlay.SessionId, StringComparison.Ordinal))
                    break;
                if (!string.IsNullOrWhiteSpace(command.Title))
                {
                    _titleText = command.Title;
                    Text = command.Title;
                }
                if (!string.IsNullOrWhiteSpace(command.Subtitle))
                    _subtitleText = command.Subtitle;
                if (!string.IsNullOrWhiteSpace(command.AccentColor))
                    ApplyAccentColor(command.AccentColor);
                if (!string.IsNullOrWhiteSpace(command.LogoUrl))
                    UpdateTitleLogo(command.LogoUrl, command.KeepTitleText ?? _keepTitleText, command.Token ?? _activePlay?.Token);
                if (command.Chapters != null)
                    _chapters = command.Chapters.Where(c => c.End > c.Start).ToList();
                _hasPrev = command.HasPrev;
                _hasNext = command.HasNext;
                PushOverlayState();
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
        if (_appliedVideoAspect > 0.05)
            AdaptFloatingToVideoAspect(_appliedVideoAspect);
    }

    public void StopAndHide(bool notifyWeb)
    {
        var previousSession = _activePlay?.SessionId ?? "";
        var pos = _mpv?.CurrentTime ?? 0;
        var dur = (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration;
        _activePlay = null;
        _endedSessionId = "";
        _overlayDragging = false;
        _videoMouseDown = false;
        _videoDragging = false;
        _reporter.Stop(pos, dur, completed: false);
        _danmaku.Reset();
        _subtitleTranslation.Reset();
        _linkedAudio.Reset(_mpv, _masterVolume, _masterMuted);
        _blurayMenuForm.HideMenu();
        CloseBlurayDisc();
        ClearPreviewBif();
        _uiTimer.Stop();
        _linkedSyncTimer.Stop();
        _hideOverlayTimer.Stop();
        _clickToggleTimer.Stop();
        _mpv?.Stop();
        SetFullscreenCursorHidden(false);
        _overlay.SetTitleLogo(null);
        _currentLogoUrl = "";
        Interlocked.Increment(ref _logoGeneration);
        _detailsForm.Hide();
        _showDetails = false;
        if (_isFullscreen)
        {
            _isFullscreen = false;
            ApplyWindowTopMost(_pinnedTopMost);
            var target = _savedFloatingBounds.Width >= MinimumSize.Width && _savedFloatingBounds.Height >= MinimumSize.Height
                ? _savedFloatingBounds
                : ComputeFloatingBounds(resetCorner: false);
            Bounds = target;
            Win32WindowEffects.SetRoundedCorners(Handle, true);
        }
        ShowInTaskbar = false;
        Hide();
        _bufferingOverlay.HideLoading();
        _overlay.HideImmediate();
        if (notifyWeb && !string.IsNullOrEmpty(previousSession))
            ActionRequested?.Invoke("closed", previousSession);
    }

    public void Shutdown()
    {
        SetFullscreenCursorHidden(false);
        _closingApp = true;
        Application.RemoveMessageFilter(this);
        _uiTimer.Stop();
        _linkedSyncTimer.Stop();
        _hideOverlayTimer.Stop();
        _clickToggleTimer.Stop();
        _danmaku.Dispose();
        _subtitleTranslation.Dispose();
        _linkedAudio.Dispose();
        _reporter.Stop(_mpv?.CurrentTime ?? 0, (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration, completed: false);
        _reporter.Dispose();
        _bufferingOverlay.Dispose();
        _overlay.Dispose();
        _detailsForm.Dispose();
        _blurayMenuForm.Dispose();
        CloseBlurayDisc();
        ClearPreviewBif();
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
            ShowInTaskbar = false;
            ApplyWindowTopMost(true);
            WindowState = FormWindowState.Normal;
            Win32WindowEffects.ApplyTrueFullscreen(Handle, screen.Bounds);
            SyncChildOverlaysTopMost();
            PushOverlayState();
            WakeOverlay();
            if (_showDetails && _mpv != null)
            {
                _detailsForm.UpdateDetails(_mpv, screen.Bounds, _linkedAudio);
                if (!_detailsForm.Visible) _detailsForm.Show(this);
                Win32WindowEffects.ApplyTopMost(_detailsForm, EffectiveTopMost);
            }
        }
        else
        {
            SetFullscreenCursorHidden(false);
            ApplyWindowTopMost(_pinnedTopMost);
            var target = _savedFloatingBounds.Width >= MinimumSize.Width && _savedFloatingBounds.Height >= MinimumSize.Height
                ? _savedFloatingBounds
                : ComputeFloatingBounds(resetCorner: false);
            Win32WindowEffects.ApplyFloatingBounds(Handle, target, _pinnedTopMost, activate: true);
            SyncChildOverlaysTopMost();
            PushOverlayState();
            WakeOverlay();
            if (_showDetails && _mpv != null)
                _detailsForm.UpdateDetails(_mpv, Bounds, _linkedAudio);
        }
        RefreshUiTick();
        SyncDanmakuOverlay();
    }

    private void MinimizeToTaskbar()
    {
        if (_isFullscreen) SetFullscreen(false);
        _blurayMenuForm.HideMenu();
        _overlay.HideImmediate();
        _bufferingOverlay.HideLoading();
        _danmaku.HideOverlay();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Minimized;
    }

    private void ApplyAccentColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        if (PlayerTheme.SetAccentHex(hex))
        {
            _settings.AccentColor = hex.Trim();
            _settings.Save();
            _danmaku.SetAccentColor(PlayerTheme.Accent);
            _danmaku.InvalidateLayout();
        }
        PushOverlayState();
    }

    public void SetAvailableUpdate(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName)) return;
        _availableUpdateTag = tagName.Trim();
        _updateDownloading = false;
        PushOverlayState();
    }

    public void SetUpdateDownloading(string tagName)
    {
        _availableUpdateTag = tagName.Trim();
        _updateDownloading = true;
        _dismissedUpdateTag = null;
        PushOverlayState();
    }

    private void ToggleLinkedAudio()
    {
        if (!_linkedAudio.Available || _mpv == null) return;
        var nextEnabled = !_linkedAudio.Enabled;
        _linkedAudio.SetEnabledByUser(nextEnabled, _mpv, _masterVolume, _masterMuted);
        PushOverlayState();
        if (!string.IsNullOrEmpty(_activePlay?.SessionId))
            ActionRequested?.Invoke(nextEnabled ? "linkedAudioEnable" : "linkedAudioDisable", _activePlay.SessionId);
    }

    private void ToggleDanmaku()
    {
        _danmaku.SetEnabled(!_danmaku.Enabled);
        SyncDanmakuOverlay();
        PushOverlayState();
    }

    private void SyncDanmakuOverlay()
    {
        if (_danmaku == null || _closingApp) return;
        if (!Visible || WindowState == FormWindowState.Minimized || _activePlay == null)
        {
            _danmaku.HideOverlay();
            return;
        }
        _danmaku.SyncToHost(this, VideoHostScreenBounds(), _overlay);
    }

    private void CancelOutroCountdown()
    {
        _outroCountdownStartTicks = 0;
        _outroCountdownSeconds = 0;
    }

    private static bool IsBoundedSkipChapter(ChapterRegion chap) =>
        chap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase) ||
        chap.Type.Equals("commercial", StringComparison.OrdinalIgnoreCase);

    private static string ChapterSkipKey(ChapterRegion chap) =>
        $"{chap.Type}:{(long)Math.Round(chap.Start)}:{(long)Math.Round(chap.End)}";

    private static string OutroTargetLabel(ChapterRegion? chap) =>
        chap != null && chap.Type.Equals("preview", StringComparison.OrdinalIgnoreCase) ? "下集预告" : "片尾";

    private ChapterRegion? ActiveChapterAt(double position, double duration)
    {
        if (duration <= 0 || _chapters.Count == 0) return null;
        return _chapters.FirstOrDefault(c =>
            IsBoundedSkipChapter(c)
                ? position >= c.Start && position < c.End
                : position >= c.Start && position <= Math.Max(c.End, duration));
    }

    private void SkipActiveChapter()
    {
        if (_mpv == null) return;
        var dur = _mpv.Duration > 0 ? _mpv.Duration : _fallbackDuration;
        var chap = ActiveChapterAt(_mpv.CurrentTime, dur);
        if (_skipMode == 1 && _outroCountdownSeconds > 0)
        {
            _outroSkipCancelled = true;
            CancelOutroCountdown();
            _mpv.ShowOsd($"已取消自动跳过{OutroTargetLabel(chap)}");
            PushOverlayState();
            return;
        }

        if (chap == null) return;
        CancelOutroCountdown();
        if (chap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase) && chap.End < dur)
        {
            _introAutoSkipped = true;
            _autoSkippedChapters.Add(ChapterSkipKey(chap));
            _mpv.SeekAbsolute(chap.End);
            _mpv.ShowOsd("已跳过片头");
        }
        else if (chap.Type.Equals("commercial", StringComparison.OrdinalIgnoreCase) && chap.End < dur)
        {
            _autoSkippedChapters.Add(ChapterSkipKey(chap));
            _mpv.SeekAbsolute(chap.End);
            _mpv.ShowOsd("已跳过广告");
        }
        else
        {
            _outroAutoSkipped = true;
            _mpv.ShowOsd($"已跳过{OutroTargetLabel(chap)}");
            OnPlaybackEnded(fromOutroSkip: true);
        }
    }

    private void WakeOverlay()
    {
        if (_activePlay == null || !Visible || WindowState == FormWindowState.Minimized || _closingApp) return;
        _lastMouseScreen = Cursor.Position;
        SetFullscreenCursorHidden(false);
        PushOverlayState();
        _overlay.Reveal(this, _isFullscreen ? Screen.FromControl(this).Bounds : Bounds);
        SyncDanmakuOverlay();
        _hideOverlayTimer.Stop();
        if (!(_mpv?.Paused ?? false) && !_menuOpen)
            _hideOverlayTimer.Start();
    }

    private void SetFullscreenCursorHidden(bool hidden)
    {
        var effective = hidden && _isFullscreen && Visible && WindowState != FormWindowState.Minimized && !_menuOpen && !_closingApp;
        if (_fullscreenCursorHidden == effective) return;
        _fullscreenCursorHidden = effective;
        _videoHost.HideCursor = effective;
        _overlay.SetCursorHidden(effective);
        _mpv?.SetCursorAutohide(effective);
        RefreshCursorUnderPointer();
    }

    private void RefreshCursorUnderPointer()
    {
        if (_closingApp || IsDisposed || !IsHandleCreated) return;
        var pt = Cursor.Position;
        var hwndUnder = WindowFromPoint(new NativePoint(pt.X, pt.Y));
        if (!IsPlayerCursorWindow(hwndUnder)) return;
        if (_fullscreenCursorHidden)
            SetCursor(0);
        else
            SendMessage(hwndUnder, WmSetCursor, hwndUnder, (nint)((WmMouseMove << 16) | HtClient));
    }

    private bool IsPlayerCursorWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (IsHandleCreated && (hwnd == Handle || IsChild(Handle, hwnd))) return true;
        if (!_overlay.IsDisposed && _overlay.IsHandleCreated && (hwnd == _overlay.Handle || IsChild(_overlay.Handle, hwnd))) return true;
        return false;
    }

    private static bool IsBlurayIsoCommand(BridgeMessage command)
    {
        if (command.IsBlurayIso == true) return true;
        var container = (command.Container ?? "").Trim();
        if (container.Equals("iso", StringComparison.OrdinalIgnoreCase) ||
            container.Equals("bluray", StringComparison.OrdinalIgnoreCase))
            return true;

        var url = (command.Url ?? "").Trim();
        if (string.IsNullOrEmpty(url)) return false;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.AbsolutePath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
        return url.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
    }

    private void StartBlurayOpen(BridgeMessage command, bool probeFirst, string? fallbackError = null)
    {
        var gen = Interlocked.Increment(ref _blurayGeneration);
        var cts = new CancellationTokenSource();
        _blurayOpenCts = cts;
        _blurayLoading = true;
        var url = command.Url ?? "";
        var headers = command.Headers;
        var ua = command.UserAgent;
        var preferredPlaylist = command.BlurayPlaylist;

        _ = Task.Run(() =>
        {
            BlurayBlockSource? source = null;
            try
            {
                var safePath = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.AbsolutePath : url;
                WriteBlurayDiag($"[OPEN] probeFirst={probeFirst} title={command.Title} path={safePath} preferredPlaylist={preferredPlaylist} container={command.Container}");

                source = new BlurayBlockSource(url, headers, ua, _settings.AllowInsecureTls);
                if (probeFirst)
                {
                    var isIso = false;
                    var detail = "";
                    try
                    {
                        isIso = source.ProbeIsBlurayIso(out detail, cts.Token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception probeEx)
                    {
                        detail = $"probe-err={probeEx.Message}";
                        isIso = false;
                    }
                    WriteBlurayDiag($"[PROBE] isIso={isIso} detail={detail}");
                    if (!isIso)
                    {
                        source.Dispose();
                        source = null;
                        SafeBeginInvoke(() =>
                        {
                            if (Volatile.Read(ref _blurayGeneration) != gen || _closingApp || _activePlay != command)
                                return;
                            _blurayLoading = false;
                            OnPlaybackError(fallbackError ?? "播放失败：unrecognized file format");
                        });
                        return;
                    }
                    SafeBeginInvoke(() =>
                    {
                        if (Volatile.Read(ref _blurayGeneration) == gen && !_closingApp)
                            ShowBufferingSpinner("正在解析蓝光原盘目录…");
                    });
                }

                var disc = BlurayDisc.Open(source, preferredPlaylist, cts.Token);
                source = null; // Ownership transferred to disc.
                var main = disc.MainPlaylist;
                WriteBlurayDiag($"[READY] discTitle='{disc.DiscTitle}' bdmv='{disc.BdmvPath}' playlists={disc.AllPlaylists.Count} menu={disc.MenuPlaylists.Count} main={main.FileName} items={main.Items.Count} dur={main.DurationSeconds:0.1}s chapters={main.Chapters.Count} uniqueBytes={main.UniqueSizeBytes}");
                SafeBeginInvoke(() =>
                {
                    if (Volatile.Read(ref _blurayGeneration) != gen || _closingApp || _activePlay != command)
                    {
                        disc.Dispose();
                        return;
                    }
                    _blurayLoading = false;
                    _blurayDisc = disc;
                    _activeBlurayPlaylist = disc.MainPlaylist;
                    MpvBlurayStreamRegistry.RegisterDisc(disc);

                    if (_fallbackDuration <= 0 && disc.MainPlaylist.DurationSeconds > 0)
                        _fallbackDuration = disc.MainPlaylist.DurationSeconds;

                    var mpvUrl = disc.BuildMpvUrl(disc.MainPlaylist);
                    _mpv?.Load(mpvUrl, headers: null, command.StartTime, command.Rate, command.UserAgent);
                    PushOverlayState();
                    WakeOverlay();
                });
            }
            catch (OperationCanceledException)
            {
                source?.Dispose();
            }
            catch (Exception ex)
            {
                source?.Dispose();
                WriteBlurayDiag($"[ERROR] {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                SafeBeginInvoke(() =>
                {
                    if (Volatile.Read(ref _blurayGeneration) != gen || _closingApp) return;
                    _blurayLoading = false;
                    OnPlaybackError($"蓝光原盘加载失败：{ex.Message}");
                });
            }
        });
    }

    private static void WriteBlurayDiag(string line)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSM-Player");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "last-bluray.log");
            var prefix = line.StartsWith("[OPEN]", StringComparison.Ordinal);
            var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}";
            if (prefix) File.WriteAllText(path, text);
            else File.AppendAllText(path, text);
        }
        catch { }
    }

    private void SwitchBlurayPlaylist(BlurayPlaylist playlist)
    {
        if (_blurayDisc == null || _mpv == null) return;
        _activeBlurayPlaylist = playlist;
        if (playlist.DurationSeconds > 0) _fallbackDuration = playlist.DurationSeconds;
        _lastError = null;
        ShowOverlay(null);
        ShowBufferingSpinner($"正在切换至 {playlist.FileName} ({playlist.CategoryLabel})…");
        var mpvUrl = _blurayDisc.BuildMpvUrl(playlist);
        _mpv.Load(mpvUrl, headers: null, startTime: 0, speed: _mpv.Speed, userAgent: _activePlay?.UserAgent);
        _mpv.ShowOsd($"原盘标题：{playlist.FileName} ({playlist.CategoryLabel})");
        PushOverlayState();
        WakeOverlay();
    }

    private void ToggleBlurayMenu()
    {
        if (_blurayDisc == null || _activeBlurayPlaylist == null) return;
        if (_blurayMenuForm.Visible)
        {
            _blurayMenuForm.HideMenu();
            return;
        }
        _menuOpen = true;
        _hideOverlayTimer.Stop();
        SetFullscreenCursorHidden(false);
        var hostBounds = _isFullscreen ? Screen.FromControl(this).Bounds : Bounds;
        _blurayMenuForm.ShowForDisc(this, hostBounds, _blurayDisc, _activeBlurayPlaylist, _mpv, _mpv?.CurrentTime ?? 0, _titleText);
        PushOverlayState();
    }

    private void CloseBlurayDisc()
    {
        Interlocked.Increment(ref _blurayGeneration);
        _blurayLoading = false;
        try { _blurayOpenCts?.Cancel(); } catch { }
        try { _blurayOpenCts?.Dispose(); } catch { }
        _blurayOpenCts = null;

        var old = _blurayDisc;
        _blurayDisc = null;
        _activeBlurayPlaylist = null;
        if (old != null)
        {
            MpvBlurayStreamRegistry.UnregisterDisc(old.DiscId);
            try { old.Dispose(); } catch { }
        }
    }

    private string FormatBlurayAwareAudioLabel(MpvTrackInfo track, int ordinal)
    {
        if (_activeBlurayPlaylist != null && ordinal >= 0 && ordinal < _activeBlurayPlaylist.AudioStreams.Count)
        {
            var bd = _activeBlurayPlaylist.AudioStreams[ordinal];
            if (string.IsNullOrWhiteSpace(track.Title) && string.IsNullOrWhiteSpace(track.Lang))
                return bd.FormatLabel(ordinal);
        }
        if (_activeBlurayPlaylist == null && _activePlay?.AudioLabels is { Count: > 0 } labels && ordinal >= 0 && ordinal < labels.Count)
        {
            var serverLabel = labels[ordinal]?.Trim();
            if (!string.IsNullOrWhiteSpace(serverLabel))
                return serverLabel;
        }
        return track.DisplayLabel();
    }

    private string FormatBlurayAwareSubtitleLabel(MpvTrackInfo track, int embeddedOrdinal)
    {
        if (!track.External && _activeBlurayPlaylist != null && embeddedOrdinal >= 0 && embeddedOrdinal < _activeBlurayPlaylist.SubtitleStreams.Count)
        {
            var bd = _activeBlurayPlaylist.SubtitleStreams[embeddedOrdinal];
            if (string.IsNullOrWhiteSpace(track.Title) && string.IsNullOrWhiteSpace(track.Lang))
                return bd.FormatLabel(embeddedOrdinal);
        }
        if (!track.External && _activeBlurayPlaylist == null && _activePlay?.SubtitleLabels is { Count: > 0 } labels && embeddedOrdinal >= 0 && embeddedOrdinal < labels.Count)
        {
            var serverLabel = labels[embeddedOrdinal]?.Trim();
            if (!string.IsNullOrWhiteSpace(serverLabel))
                return serverLabel;
        }
        return track.DisplayLabel();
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
        _detailsForm.UpdateDetails(_mpv, anchor, _linkedAudio);
        var wantTopMost = EffectiveTopMost;
        if (_detailsForm.TopMost != wantTopMost) _detailsForm.TopMost = wantTopMost;
        if (!_detailsForm.Visible) _detailsForm.Show(this);
        Win32WindowEffects.ApplyTopMost(_detailsForm, wantTopMost);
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
            if (_subtitleTranslation.Active)
                _mpv.SetSubtitleTrack("no");
            else if (_activePlay.SubtitleOrdinal is >= 0)
                _mpv.SetSubtitleTrack((_activePlay.SubtitleOrdinal.Value + 1).ToString());
            else
                _mpv.SetSubtitleTrack("no");
        }
        _subtitleTranslation.OnFileLoaded();
    }

    private void OnPlaybackEnded() => OnPlaybackEnded(fromOutroSkip: false);

    private void OnPlaybackEnded(bool fromOutroSkip)
    {
        var active = _activePlay;
        if (active == null) return;
        var duration = Math.Max(_fallbackDuration, _mpv?.Duration ?? 0);
        var position = _mpv?.CurrentTime ?? 0;
        // libavformat can signal EOF after exhausting network retries. A short
        // response must not mark the item watched or advance the queue.
        if (!fromOutroSkip && _blurayDisc == null && !_blurayLoading && !IsBlurayIsoCommand(active) &&
            Uri.TryCreate(active.Url, UriKind.Absolute, out var address) &&
            address.Scheme is "http" or "https" && duration > 0 &&
            position + Math.Clamp(duration * 0.01, 5, 30) < duration)
        {
            OnPlaybackError("播放连接提前中断，请重新播放");
            return;
        }
        var sessionId = active.SessionId ?? "";
        if (!string.IsNullOrEmpty(sessionId) && string.Equals(_endedSessionId, sessionId, StringComparison.Ordinal))
            return;
        _endedSessionId = sessionId;

        if (fromOutroSkip)
            _mpv?.SetPaused(true);

        var dur = (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration;
        _reporter.Stop(dur, dur, completed: true);
        ActionRequested?.Invoke("ended", sessionId);
    }

    private void OnPlaybackError(string message)
    {
        if (_blurayDisc == null && !_blurayLoading && !_blurayFallbackAttempted && _activePlay != null &&
            message.Contains("unrecognized file format", StringComparison.OrdinalIgnoreCase))
        {
            _blurayFallbackAttempted = true;
            ShowOverlay(null);
            ShowBufferingSpinner("检测到蓝光原盘格式，正在解析…");
            StartBlurayOpen(_activePlay, probeFirst: true, fallbackError: message);
            return;
        }
        if (_blurayDisc != null || _blurayLoading)
            WriteBlurayDiag($"[PLAYBACK-ERROR] {message}");
        _lastError = message;
        _subtitleTranslation.SetEnabled(false);
        SetFullscreenCursorHidden(false);
        _bufferingOverlay.HideLoading();
        ShowOverlay(message);
        PushOverlayState();
    }

    private void RefreshUiTick()
    {
        if (_mpv == null || !Visible || WindowState == FormWindowState.Minimized) return;
        var wantTopMost = EffectiveTopMost;
        if (IsHandleCreated && (TopMost != wantTopMost || Win32WindowEffects.IsNativeTopMost(Handle) != wantTopMost))
        {
            ApplyWindowTopMost(wantTopMost);
            SyncChildOverlaysTopMost();
            SyncDanmakuOverlay();
        }
        var dur = _mpv.Duration > 0 ? _mpv.Duration : _fallbackDuration;
        var pos = Math.Max(0, _mpv.CurrentTime);

        var activeChap = ActiveChapterAt(pos, dur);
        if (activeChap == null)
        {
            CancelOutroCountdown();
            _outroSkipCancelled = false;
        }
        else if (_skipMode == 1)
        {
            var isIntro = activeChap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase);
            var isCommercial = activeChap.Type.Equals("commercial", StringComparison.OrdinalIgnoreCase);
            if (isIntro)
            {
                CancelOutroCountdown();
                if (!_introAutoSkipped && activeChap.End < dur)
                {
                    _introAutoSkipped = true;
                    _autoSkippedChapters.Add(ChapterSkipKey(activeChap));
                    _mpv.SeekAbsolute(activeChap.End);
                    _mpv.ShowOsd("已自动跳过片头");
                }
            }
            else if (isCommercial)
            {
                CancelOutroCountdown();
                if (activeChap.End < dur && _autoSkippedChapters.Add(ChapterSkipKey(activeChap)))
                {
                    _mpv.SeekAbsolute(activeChap.End);
                    _mpv.ShowOsd("已自动跳过广告");
                }
            }
            else if (_mpv.Paused || _mpv.Buffering || _mpv.Seeking || !_mpv.FileIsLoaded)
            {
                CancelOutroCountdown();
            }
            else if (!_outroAutoSkipped && !_outroSkipCancelled)
            {
                if (_outroCountdownStartTicks == 0)
                {
                    _outroCountdownStartTicks = Stopwatch.GetTimestamp();
                    _outroCountdownSeconds = 5;
                    WakeOverlay();
                }
                else
                {
                    var elapsedMs = (Stopwatch.GetTimestamp() - _outroCountdownStartTicks) * 1000.0 / Stopwatch.Frequency;
                    _outroCountdownSeconds = Math.Max(0, (int)Math.Ceiling((5000.0 - elapsedMs) / 1000.0));
                }

                if (_outroCountdownSeconds <= 0)
                {
                    _outroAutoSkipped = true;
                    CancelOutroCountdown();
                    _mpv.ShowOsd($"已自动跳过{OutroTargetLabel(activeChap)}");
                    OnPlaybackEnded(fromOutroSkip: true);
                }
            }
        }
        else
        {
            CancelOutroCountdown();
        }

        if (!_isFullscreen && _mpv.DisplayAspectRatio > 0.05 && Math.Abs(_mpv.DisplayAspectRatio - _appliedVideoAspect) > 0.015)
            AdaptFloatingToVideoAspect(_mpv.DisplayAspectRatio);

        if (_lastError == null)
        {
            ShowOverlay(null);
            if (_blurayLoading)
                ShowBufferingSpinner("正在解析蓝光原盘目录…");
            else if (_mpv.Buffering)
                ShowBufferingSpinner(_mpv.FileIsLoaded ? "正在缓冲…" : "正在加载硬解播放…");
            else
                _bufferingOverlay.HideLoading();
        }

        PushOverlayState();

        if (_showDetails && _detailsForm.Visible)
            _detailsForm.UpdateDetails(_mpv, _isFullscreen ? Screen.FromControl(this).Bounds : Bounds, _linkedAudio);

        _reporter.OnTick(pos, dur, _mpv.Paused);
        _subtitleTranslation.OnTick(pos, _mpv.Seeking);
    }

    private void PushOverlayState()
    {
        if (_closingApp) return;
        var dur = (_mpv?.Duration ?? 0) > 0 ? _mpv!.Duration : _fallbackDuration;
        var pos = Math.Max(0, _mpv?.CurrentTime ?? 0);
        var activeChap = ActiveChapterAt(pos, dur);
        string? skipLabel = null;
        if (activeChap != null && _skipMode == 0)
        {
            skipLabel = activeChap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase)
                ? "跳过片头"
                : activeChap.Type.Equals("commercial", StringComparison.OrdinalIgnoreCase)
                    ? "跳过广告"
                    : $"跳过{OutroTargetLabel(activeChap)}";
        }
        else if (activeChap != null && _skipMode == 1 && _outroCountdownSeconds > 0)
            skipLabel = $"即将跳过{OutroTargetLabel(activeChap)} {_outroCountdownSeconds} · 取消";

        var showUpdate = !string.IsNullOrWhiteSpace(_availableUpdateTag) &&
                         !string.Equals(_dismissedUpdateTag, _availableUpdateTag, StringComparison.OrdinalIgnoreCase);

        _overlay.UpdateState(new CinemaOverlayState
        {
            Title = _titleText,
            Subtitle = _subtitleText,
            KeepTitleText = _keepTitleText,
            Position = pos,
            Duration = dur,
            Paused = _mpv?.Paused ?? false,
            Buffering = _blurayLoading || (_mpv?.Buffering ?? false),
            HasError = _lastError != null,
            Muted = _masterMuted,
            Volume = _masterVolume,
            Speed = _mpv?.Speed ?? 1.0,
            Rotation = _mpv?.Rotation ?? 0,
            Fullscreen = _isFullscreen,
            Pinned = _pinnedTopMost,
            HasPrev = _hasPrev,
            HasNext = _hasNext,
            DanmakuEnabled = _danmaku.Enabled,
            LinkedAudioAvailable = _linkedAudio.Available,
            LinkedAudioEnabled = _linkedAudio.Enabled,
            LinkedAudioBusy = _linkedAudio.Busy,
            IsBlurayDisc = _blurayDisc != null,
            BlurayMenuOpen = _blurayMenuForm.Visible,
            SkipLabel = skipLabel,
            CacheSpeedBytesPerSec = _mpv?.CacheSpeedBytesPerSec ?? 0,
            AvailableUpdateTag = showUpdate ? _availableUpdateTag : null,
            UpdateDownloading = _updateDownloading,
            Chapters = _chapters,
            BlurayChapters = _activeBlurayPlaylist?.Chapters ?? (IReadOnlyList<BlurayChapter>)Array.Empty<BlurayChapter>()
        });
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
        PushOverlayState();
        if (showOsd) _mpv.ShowOsd($"音量 {_masterVolume:0}%");
    }

    private void ToggleMute()
    {
        if (_mpv == null) return;
        _masterMuted = !_masterMuted;
        _linkedAudio.ApplyOutputVolumes(_mpv, _masterVolume, _masterMuted, force: true);
        PushOverlayState();
        _mpv.ShowOsd(_masterMuted ? "已静音" : $"音量 {_masterVolume:0}%");
    }

    private bool EffectiveTopMost => _isFullscreen || _pinnedTopMost;

    private void ApplyWindowTopMost(bool topMost)
    {
        Win32WindowEffects.ApplyTopMost(this, topMost);
    }

    private void SyncChildOverlaysTopMost()
    {
        var wantTopMost = EffectiveTopMost;
        if (_bufferingOverlay != null && !_bufferingOverlay.IsDisposed && _bufferingOverlay.Visible)
            Win32WindowEffects.ApplyTopMost(_bufferingOverlay, wantTopMost);
        if (_overlay != null && !_overlay.IsDisposed && _overlay.Visible)
            Win32WindowEffects.ApplyTopMost(_overlay, wantTopMost);
        if (_detailsForm != null && !_detailsForm.IsDisposed && _detailsForm.Visible)
            Win32WindowEffects.ApplyTopMost(_detailsForm, wantTopMost);
        if (_blurayMenuForm != null && !_blurayMenuForm.IsDisposed && _blurayMenuForm.Visible)
            Win32WindowEffects.ApplyTopMost(_blurayMenuForm, wantTopMost);
    }

    private void TogglePin()
    {
        _pinnedTopMost = !_pinnedTopMost;
        _settings.PinnedTopMost = _pinnedTopMost;
        _settings.Save();
        if (!_isFullscreen) ApplyWindowTopMost(_pinnedTopMost);
        SyncChildOverlaysTopMost();
        SyncDanmakuOverlay();
        PushOverlayState();
        _mpv?.ShowOsd(_pinnedTopMost ? "已开启窗口置顶" : "已取消窗口置顶");
    }

    private void ToggleDefaultFullscreen()
    {
        _settings.DefaultFullscreen = !_settings.DefaultFullscreen;
        _settings.Save();
        _mpv?.ShowOsd(_settings.DefaultFullscreen ? "已开启默认全屏" : "已取消默认全屏");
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
        var minW = MinimumSize.Width;
        var maxW = Math.Max(minW, (int)(area.Width * 0.90));
        var minH = MinimumSize.Height;
        var maxH = Math.Max(minH, (int)(area.Height * 0.88));

        int targetW, targetH;
        if (explicitTargetWidth.HasValue)
        {
            targetW = Math.Clamp(explicitTargetWidth.Value, minW, maxW);
            targetH = Math.Clamp((int)Math.Round(targetW / aspect), minH, maxH);
            targetW = Math.Clamp((int)Math.Round(targetH * aspect), minW, maxW);
        }
        else if (aspect >= 1.0)
        {
            targetW = Math.Clamp(Width, minW, maxW);
            targetH = Math.Clamp((int)Math.Round(targetW / aspect), minH, maxH);
            targetW = Math.Clamp((int)Math.Round(targetH * aspect), minW, maxW);
        }
        else
        {
            targetH = Math.Clamp((int)Math.Round(Math.Max(Width, 420) * 1.05), 360, maxH);
            targetW = Math.Clamp((int)Math.Round(targetH * aspect), minW, maxW);
            targetH = Math.Clamp((int)Math.Round(targetW / aspect), minH, maxH);
        }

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
        if (aspect <= 0.05) aspect = Math.Max(0.5, (double)Width / Math.Max(120, Height));
        AdaptFloatingToVideoAspect(aspect, explicitTargetWidth: (int)Math.Round(Width * factor));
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

    private void ShowSettingsMenu(Point screenAnchor)
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = PlayerTheme.CreateDarkMenu();

        var badgeItem = new ToolStripMenuItem(FormatCodecBadge()) { Enabled = false };
        menu.Items.Add(badgeItem);
        menu.Items.Add(new ToolStripSeparator());

        if (Width < 520)
        {
            var audioSub = new ToolStripMenuItem("音轨");
            PopulateAudioItems(audioSub.DropDownItems);
            menu.Items.Add(audioSub);

            var subSub = new ToolStripMenuItem("字幕");
            PopulateSubtitleItems(subSub.DropDownItems);
            menu.Items.Add(subSub);

            var speedSub = new ToolStripMenuItem($"倍速 ({_mpv.Speed:0.##}×)");
            PopulateSpeedItems(speedSub.DropDownItems);
            menu.Items.Add(speedSub);
        }

        var danmakuSub = new ToolStripMenuItem(_danmaku.Enabled ? "弹幕设置 (开)" : "弹幕设置 (关)");
        PopulateDanmakuItems(danmakuSub.DropDownItems);
        menu.Items.Add(danmakuSub);

        if (_blurayDisc != null)
        {
            var bdItem = new ToolStripMenuItem("蓝光原盘菜单 (B)") { Checked = _blurayMenuForm.Visible };
            bdItem.Click += (_, _) => ToggleBlurayMenu();
            menu.Items.Add(bdItem);
        }

        var rotateItem = new ToolStripMenuItem($"顺时针旋转 90°（当前 {_mpv.Rotation}°）");
        rotateItem.Click += (_, _) => _mpv.Rotate90();
        menu.Items.Add(rotateItem);

        var detailsItem = new ToolStripMenuItem("播放详情 (I)") { Checked = _showDetails };
        detailsItem.Click += (_, _) => ToggleDetails();
        menu.Items.Add(detailsItem);

        menu.Items.Add(new ToolStripSeparator());

        if (!_isFullscreen)
        {
            var sizeSub = new ToolStripMenuItem("浮窗大小（拖边缘 / Ctrl+滚轮）");
            foreach (var (label, widthPx) in new[] { ("迷你 (380px)", 380), ("标准 (560px)", 560), ("大窗 (760px)", 760), ("影院 (1024px)", 1024) })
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
        }

        var defaultFullscreenItem = new ToolStripMenuItem("默认全屏") { Checked = _settings.DefaultFullscreen };
        defaultFullscreenItem.Click += (_, _) => ToggleDefaultFullscreen();
        menu.Items.Add(defaultFullscreenItem);

        var pinItem = new ToolStripMenuItem("窗口置顶") { Checked = _pinnedTopMost };
        pinItem.Click += (_, _) => TogglePin();
        menu.Items.Add(pinItem);

        if (!_isFullscreen)
        {
            var snapItem = new ToolStripMenuItem("复位到右下角");
            snapItem.Click += (_, _) => SnapToBottomRight();
            menu.Items.Add(snapItem);
        }

        ShowPopupAt(menu, screenAnchor);
    }

    private void ShowDanmakuMenu(Point screenAnchor)
    {
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateDanmakuItems(menu.Items);
        ShowPopupAt(menu, screenAnchor);
    }

    private void ShowAudioMenu(Point screenAnchor)
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateAudioItems(menu.Items);
        ShowPopupAt(menu, screenAnchor);
    }

    private void ShowSubtitleMenu(Point screenAnchor)
    {
        if (_mpv == null) return;
        _mpv.RefreshTracks();
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateSubtitleItems(menu.Items);
        ShowPopupAt(menu, screenAnchor);
    }

    private void ShowSpeedMenu(Point screenAnchor)
    {
        if (_mpv == null) return;
        var menu = PlayerTheme.CreateDarkMenu();
        PopulateSpeedItems(menu.Items);
        ShowPopupAt(menu, screenAnchor);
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

    private void PopulateAudioItems(ToolStripItemCollection items)
    {
        if (_mpv == null) return;
        var tracks = _mpv.Tracks.Where(t => t.Type == "audio").ToList();
        if (tracks.Count == 0 && !_linkedAudio.Available)
        {
            items.Add(new ToolStripMenuItem("暂无可用音轨") { Enabled = false });
            return;
        }
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var displayLabel = FormatBlurayAwareAudioLabel(track, i);
            var item = new ToolStripMenuItem(displayLabel) { Checked = track.Selected && !_linkedAudio.Enabled };
            var id = track.Id.ToString();
            item.Click += (_, _) =>
            {
                if (_linkedAudio.Enabled)
                {
                    _linkedAudio.SetEnabledByUser(false, _mpv, _masterVolume, _masterMuted);
                    PushOverlayState();
                    if (!string.IsNullOrEmpty(_activePlay?.SessionId))
                        ActionRequested?.Invoke("linkedAudioDisable", _activePlay.SessionId);
                }
                _mpv.SetAudioTrack(id);
                _mpv.ShowOsd($"音轨：{displayLabel}");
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
        var tracks = _mpv.Tracks.Where(t => t.Type == "sub" && !_subtitleTranslation.IsManagedTrack(t)).ToList();
        if (_subtitleTranslation.Available)
        {
            var aiItem = new ToolStripMenuItem(_subtitleTranslation.Label) { Checked = _subtitleTranslation.Active };
            aiItem.Click += (_, _) =>
            {
                _subtitleTranslation.SetEnabled(true);
                _mpv.ShowOsd($"字幕：{_subtitleTranslation.Label}");
            };
            items.Add(aiItem);
        }
        var offItem = new ToolStripMenuItem("关闭字幕") { Checked = !_subtitleTranslation.Active && !tracks.Any(t => t.Selected) };
        offItem.Click += (_, _) =>
        {
            _subtitleTranslation.SetEnabled(false);
            _mpv.SetSubtitleTrack("no");
            _mpv.ShowOsd("字幕：关闭");
        };
        items.Add(offItem);

        var embeddedSubIdx = 0;
        foreach (var track in tracks)
        {
            var displayLabel = FormatBlurayAwareSubtitleLabel(track, track.External ? -1 : embeddedSubIdx++);
            var item = new ToolStripMenuItem(displayLabel) { Checked = !_subtitleTranslation.Active && track.Selected };
            var id = track.Id.ToString();
            item.Click += (_, _) =>
            {
                _subtitleTranslation.SetEnabled(false);
                _mpv.SetSubtitleTrack(id);
                _mpv.ShowOsd($"字幕：{displayLabel}");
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
            item.Click += (_, _) => { _mpv.SetSpeed(speed); PushOverlayState(); };
            items.Add(item);
        }
    }

    private void ShowPopupAt(ContextMenuStrip menu, Point screenAnchor)
    {
        _menuOpen = true;
        _hideOverlayTimer.Stop();
        SetFullscreenCursorHidden(false);
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            WakeOverlay();
        };
        var pref = menu.GetPreferredSize(Size.Empty);
        var scr = Screen.FromPoint(screenAnchor).WorkingArea;
        var x = Math.Clamp(screenAnchor.X - pref.Width / 2, scr.Left + 8, Math.Max(scr.Left + 8, scr.Right - pref.Width - 8));
        var y = Math.Clamp(screenAnchor.Y - pref.Height - 4, scr.Top + 8, Math.Max(scr.Top + 8, scr.Bottom - pref.Height - 8));
        menu.Show(new Point(x, y));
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

    private Rectangle VideoHostScreenBounds()
    {
        if (!_videoHost.IsHandleCreated) return Bounds;
        return _videoHost.RectangleToScreen(_videoHost.ClientRectangle);
    }

    private void ShowBufferingSpinner(string message)
    {
        if (!Visible || WindowState == FormWindowState.Minimized || _closingApp) return;
        _bufferingOverlay.ShowLoading(this, VideoHostScreenBounds(), message, compact: !_isFullscreen && Width < 560);
    }

    private void UpdateTitleLogo(string? logoUrl, bool keepTitleText, string? token)
    {
        _keepTitleText = keepTitleText;
        var clean = (logoUrl ?? "").Trim();
        if (string.IsNullOrEmpty(clean) || string.Equals(clean, _currentLogoUrl, StringComparison.Ordinal))
            return;
        _currentLogoUrl = clean;
        var gen = Interlocked.Increment(ref _logoGeneration);
        _ = LoadTitleLogoAsync(clean, token, gen);
    }

    private async Task LoadTitleLogoAsync(string url, string? token, long generation)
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
                _overlay.SetTitleLogo(copy);
                PushOverlayState();
            });
        }
        catch
        {
            // Keep clean text title when logo image cannot be loaded.
        }
    }

    private void StartPreviewBifLoad(BridgeMessage command)
    {
        ClearPreviewBif();
        var bifUrl = PreviewBifStore.ResolveBifUrl(command);
        if (string.IsNullOrWhiteSpace(bifUrl)) return;

        var gen = Interlocked.Increment(ref _previewGeneration);
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var token = command.Token;

        _ = Task.Run(async () =>
        {
            var store = await PreviewBifStore.LoadFromUrlAsync(_logoHttp, bifUrl, token, cts.Token).ConfigureAwait(false);
            if (store == null) return;
            SafeBeginInvoke(() =>
            {
                if (Volatile.Read(ref _previewGeneration) != gen || _closingApp || _activePlay != command)
                {
                    store.Dispose();
                    return;
                }
                _previewBif?.Dispose();
                _previewBif = store;
                _overlay.SetPreviewStore(store);
                PushOverlayState();
            });
        });
    }

    private void ClearPreviewBif()
    {
        Interlocked.Increment(ref _previewGeneration);
        try { _previewCts?.Cancel(); } catch { }
        try { _previewCts?.Dispose(); } catch { }
        _previewCts = null;
        _overlay.SetPreviewStore(null);
        var old = _previewBif;
        _previewBif = null;
        try { old?.Dispose(); } catch { }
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

    private sealed class VideoHostPanel : Panel
    {
        public bool HideCursor { get; set; }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmSetCursor && HideCursor && (m.LParam.ToInt64() & 0xFFFF) == HtClient)
            {
                SetCursor(0);
                m.Result = 1;
                return;
            }
            base.WndProc(ref m);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool IsChild(nint hWndParent, nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint LoadCursor(nint hInstance, int lpCursorName);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint hCursor);
}
