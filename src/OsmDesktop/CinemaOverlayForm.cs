using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace OsmDesktop;

internal sealed class CinemaOverlayState
{
    public string Title { get; set; } = "OSM 播放";
    public string Subtitle { get; set; } = "";
    public bool KeepTitleText { get; set; }
    public double Position { get; set; }
    public double Duration { get; set; }
    public bool Paused { get; set; }
    public bool Buffering { get; set; }
    public bool HasError { get; set; }
    public bool Muted { get; set; }
    public double Volume { get; set; } = 100;
    public double Speed { get; set; } = 1.0;
    public int Rotation { get; set; }
    public bool Fullscreen { get; set; }
    public bool Pinned { get; set; }
    public bool HasPrev { get; set; }
    public bool HasNext { get; set; }
    public bool DanmakuEnabled { get; set; }
    public bool LinkedAudioAvailable { get; set; }
    public bool LinkedAudioEnabled { get; set; }
    public bool LinkedAudioBusy { get; set; }
    public bool IsBlurayDisc { get; set; }
    public bool BlurayMenuOpen { get; set; }
    public string? SkipLabel { get; set; }
    public long CacheSpeedBytesPerSec { get; set; }
    public string? AvailableUpdateTag { get; set; }
    public bool UpdateDownloading { get; set; }
    public IReadOnlyList<ChapterRegion> Chapters { get; set; } = Array.Empty<ChapterRegion>();
    public IReadOnlyList<BlurayChapter> BlurayChapters { get; set; } = Array.Empty<BlurayChapter>();
}

internal sealed class CinemaOverlayForm : Form
{
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WmSetCursor = 0x0020;
    private const int HtClient = 1;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const int UlwAlpha = 0x02;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private readonly record struct HitItem(string Id, RectangleF Rect, string Tooltip);

    private readonly System.Windows.Forms.Timer _frameTimer;
    private readonly List<HitItem> _hits = new();

    private CinemaOverlayState _state = new();
    private Image? _titleLogo;
    private PreviewBifStore? _previewStore;
    private Rectangle _hostBounds;
    private RectangleF _scrubberRect;
    private RectangleF _volumeRect;

    private float _fadeAlpha;
    private float _targetAlpha;
    private float _reelAngle;
    private long _lastFrameStamp;
    private string _hoveredId = "";
    private Point _mousePos = new(-1, -1);
    private bool _draggingScrubber;
    private double _scrubPreviewPos;
    private bool _draggingVolume;
    private bool _draggingWindow;
    private Point _dragStartScreen;
    private Point _fadeOutMouseScreen;
    private bool _hideCursor;
    private bool _dirty = true;

    public bool IsDraggingControl => _draggingScrubber || _draggingVolume || _draggingWindow;
    public bool IsPointerOverControls
    {
        get
        {
            if (_draggingScrubber || _draggingVolume) return true;
            if (!Visible || _hits.Count == 0) return false;
            var cur = Cursor.Position;
            if (!_hostBounds.Contains(cur)) return false;
            var local = new Point(cur.X - _hostBounds.Left, cur.Y - _hostBounds.Top);
            return !string.IsNullOrEmpty(FindHitAt(local));
        }
    }

    public event Action? PinClicked;
    public event Action? MinimizeClicked;
    public event Action? FullscreenClicked;
    public event Action? CloseClicked;
    public event Action? PlayPauseClicked;
    public event Action? PrevClicked;
    public event Action? NextClicked;
    public event Action<double>? SeekRequested;
    public event Action? MuteClicked;
    public event Action<double>? VolumeRequested;
    public event Action<Point>? SpeedMenuRequested;
    public event Action? LinkedAudioClicked;
    public event Action? DanmakuToggleClicked;
    public event Action<Point>? DanmakuMenuRequested;
    public event Action<Point>? SubtitleMenuRequested;
    public event Action<Point>? AudioMenuRequested;
    public event Action<Point>? SettingsMenuRequested;
    public event Action? BlurayMenuClicked;
    public event Action? SkipClicked;
    public event Action? UpdateClicked;
    public event Action? UpdateDismissed;
    public event Action? UserActivity;
    public event Action? PointerLeftOverlay;
    public event Action<int, bool>? WheelEvent;
    public event Action<int, int>? WindowDragDelta;
    public event Action? WindowDragFinished;
    public event Func<Point, int>? ResizeHitTest;
    public event Action<int>? ResizeStartRequested;

    public CinemaOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;

        _frameTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _frameTimer.Tick += (_, _) => OnFrameTick();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExNoActivate | WsExToolWindow;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void SetCursorHidden(bool hidden)
    {
        _hideCursor = hidden;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmSetCursor && _hideCursor && (m.LParam.ToInt64() & 0xFFFF) == HtClient)
        {
            SetCursor(0);
            m.Result = 1;
            return;
        }
        base.WndProc(ref m);
    }

    public void SetTitleLogo(Image? logo)
    {
        var old = _titleLogo;
        _titleLogo = logo;
        old?.Dispose();
        _dirty = true;
    }

    public void SetPreviewStore(PreviewBifStore? store)
    {
        _previewStore = store;
        _dirty = true;
    }

    public void UpdateState(CinemaOverlayState state)
    {
        _state = state;
        _dirty = true;
    }

    public void SyncBounds(Rectangle screenBounds)
    {
        if (screenBounds.Width <= 0 || screenBounds.Height <= 0) return;
        var sizeChanged = screenBounds.Width != _hostBounds.Width || screenBounds.Height != _hostBounds.Height;
        var posChanged = screenBounds.X != _hostBounds.X || screenBounds.Y != _hostBounds.Y;
        _hostBounds = screenBounds;
        if (!Visible)
        {
            if (sizeChanged) _dirty = true;
            return;
        }
        if (sizeChanged)
        {
            _hoveredId = "";
            _dirty = true;
            RenderAndPresent();
        }
        else if (posChanged)
        {
            if (IsHandleCreated && !IsDisposed)
                SetWindowPos(Handle, 0, screenBounds.Left, screenBounds.Top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
        else if (_dirty)
        {
            RenderAndPresent();
        }
    }

    public void Reveal(Form owner, Rectangle screenBounds)
    {
        var sizeChanged = screenBounds.Width != _hostBounds.Width || screenBounds.Height != _hostBounds.Height;
        var posChanged = screenBounds.X != _hostBounds.X || screenBounds.Y != _hostBounds.Y;
        var wasVisible = Visible;
        var wantTopMost = owner.TopMost;
        _hostBounds = screenBounds;
        _targetAlpha = 1f;
        if (!wasVisible)
        {
            _dirty = true;
            _lastFrameStamp = Stopwatch.GetTimestamp();
            if (TopMost != wantTopMost) TopMost = wantTopMost;
            Show(owner);
        }
        if (!wasVisible || TopMost != wantTopMost || (IsHandleCreated && Win32WindowEffects.IsNativeTopMost(Handle) != wantTopMost))
            Win32WindowEffects.ApplyTopMost(this, wantTopMost);
        if (!_frameTimer.Enabled) _frameTimer.Start();
        if (sizeChanged || _dirty || _fadeAlpha < 0.99f)
        {
            if (sizeChanged) _hoveredId = "";
            _dirty = true;
            RenderAndPresent();
        }
        else if (posChanged && IsHandleCreated && !IsDisposed)
        {
            SetWindowPos(Handle, 0, screenBounds.Left, screenBounds.Top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
    }

    public void FadeOut()
    {
        if (IsDraggingControl) return;
        _fadeOutMouseScreen = Cursor.Position;
        _targetAlpha = 0f;
        if (Visible && !_frameTimer.Enabled)
        {
            _lastFrameStamp = Stopwatch.GetTimestamp();
            _frameTimer.Start();
        }
    }

    public void HideImmediate()
    {
        _draggingScrubber = false;
        _draggingVolume = false;
        _draggingWindow = false;
        _mousePos = new Point(-1, -1);
        _hoveredId = "";
        _fadeAlpha = 0f;
        _targetAlpha = 0f;
        _frameTimer.Stop();
        if (Visible) Hide();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var cur = Cursor.Position;
        _mousePos = e.Location;

        if (_draggingWindow)
        {
            WindowDragDelta?.Invoke(cur.X - _dragStartScreen.X, cur.Y - _dragStartScreen.Y);
            return;
        }

        if (_draggingScrubber)
        {
            UpdateScrubFromX(e.X, commit: false);
            return;
        }

        if (_draggingVolume)
        {
            UpdateVolumeFromX(e.X);
            return;
        }

        if (_targetAlpha <= 0.001f &&
            Math.Abs(cur.X - _fadeOutMouseScreen.X) <= 3 &&
            Math.Abs(cur.Y - _fadeOutMouseScreen.Y) <= 3)
        {
            return;
        }

        UserActivity?.Invoke();

        if (!_state.Fullscreen && ResizeHitTest != null)
        {
            var resizeHit = ResizeHitTest(cur);
            if (resizeHit != 0)
            {
                Cursor = CursorForResizeHit(resizeHit);
                return;
            }
        }

        var nextHover = FindHitAt(e.Location);
        var hoverChanged = nextHover != _hoveredId || nextHover == "scrubber";
        _hoveredId = nextHover;
        if (!_hideCursor)
            Cursor = !string.IsNullOrEmpty(_hoveredId) ? Cursors.Hand : Cursors.Default;
        if (hoverChanged)
        {
            _dirty = true;
            RenderAndPresent();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _mousePos = new Point(-1, -1);
        if (!string.IsNullOrEmpty(_hoveredId))
        {
            _hoveredId = "";
            _dirty = true;
            RenderAndPresent();
        }
        if (!_hideCursor) Cursor = Cursors.Default;
        if (Visible && _targetAlpha > 0.5f && !IsDraggingControl)
            PointerLeftOverlay?.Invoke();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var wasFadedOut = _fadeAlpha < 0.35f;
        UserActivity?.Invoke();

        if (e.Button == MouseButtons.Left && !_state.Fullscreen && ResizeHitTest != null)
        {
            var resizeHit = ResizeHitTest(Cursor.Position);
            if (resizeHit != 0)
            {
                ResizeStartRequested?.Invoke(resizeHit);
                return;
            }
        }

        var hit = FindHitAt(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            if (hit == "danmaku")
                DanmakuMenuRequested?.Invoke(AnchorFor(hit, e.Location));
            return;
        }

        if (e.Button != MouseButtons.Left) return;

        // When the overlay was nearly invisible (fading out), do not accidentally trigger
        // scrubber seeks or control clicks when the user intends to grab and drag the window.
        if (wasFadedOut && !_state.Fullscreen)
        {
            _draggingWindow = true;
            _dragStartScreen = Cursor.Position;
            Capture = true;
            return;
        }

        if (hit == "scrubber" && _state.Duration > 0)
        {
            _draggingScrubber = true;
            Capture = true;
            UpdateScrubFromX(e.X, commit: false);
            return;
        }

        if (hit == "volume")
        {
            _draggingVolume = true;
            Capture = true;
            UpdateVolumeFromX(e.X);
            return;
        }

        if (!string.IsNullOrEmpty(hit))
        {
            DispatchHitClick(hit, e.Location);
            return;
        }

        // Empty spot on top/bottom scrim: drag floating window smoothly.
        if (!_state.Fullscreen)
        {
            _draggingWindow = true;
            _dragStartScreen = Cursor.Position;
            Capture = true;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_draggingWindow)
        {
            _draggingWindow = false;
            Capture = false;
            WindowDragFinished?.Invoke();
            UserActivity?.Invoke();
            return;
        }
        if (_draggingScrubber)
        {
            _draggingScrubber = false;
            Capture = false;
            UpdateScrubFromX(e.X, commit: true);
            UserActivity?.Invoke();
            return;
        }
        if (_draggingVolume)
        {
            _draggingVolume = false;
            Capture = false;
            UserActivity?.Invoke();
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture) return;
        var wasDraggingWindow = _draggingWindow;
        _draggingWindow = false;
        _draggingScrubber = false;
        _draggingVolume = false;
        if (wasDraggingWindow)
            WindowDragFinished?.Invoke();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && string.IsNullOrEmpty(FindHitAt(e.Location)))
            FullscreenClicked?.Invoke();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        UserActivity?.Invoke();
        WheelEvent?.Invoke(e.Delta, (ModifierKeys & Keys.Control) == Keys.Control);
    }

    private void DispatchHitClick(string id, Point localPt)
    {
        var anchor = AnchorFor(id, localPt);
        switch (id)
        {
            case "pin": PinClicked?.Invoke(); break;
            case "min": MinimizeClicked?.Invoke(); break;
            case "fs":
            case "topFs": FullscreenClicked?.Invoke(); break;
            case "close": CloseClicked?.Invoke(); break;
            case "play": PlayPauseClicked?.Invoke(); break;
            case "prev": PrevClicked?.Invoke(); break;
            case "next": NextClicked?.Invoke(); break;
            case "mute": MuteClicked?.Invoke(); break;
            case "speed": SpeedMenuRequested?.Invoke(anchor); break;
            case "music": LinkedAudioClicked?.Invoke(); break;
            case "danmaku": DanmakuToggleClicked?.Invoke(); break;
            case "subtitle": SubtitleMenuRequested?.Invoke(anchor); break;
            case "audio": AudioMenuRequested?.Invoke(anchor); break;
            case "settings": SettingsMenuRequested?.Invoke(anchor); break;
            case "bdmenu": BlurayMenuClicked?.Invoke(); break;
            case "skip": SkipClicked?.Invoke(); break;
            case "update": UpdateClicked?.Invoke(); break;
            case "updateClose": UpdateDismissed?.Invoke(); break;
        }
    }

    private Point AnchorFor(string id, Point fallbackLocal)
    {
        var item = _hits.FirstOrDefault(h => h.Id == id);
        if (!string.IsNullOrEmpty(item.Id))
            return new Point(_hostBounds.Left + (int)(item.Rect.Left + item.Rect.Width / 2f), _hostBounds.Top + (int)item.Rect.Top - 6);
        return new Point(_hostBounds.Left + fallbackLocal.X, _hostBounds.Top + fallbackLocal.Y - 6);
    }

    private string FindHitAt(Point pt)
    {
        for (var i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Rect.Contains(pt)) return _hits[i].Id;
        }
        return "";
    }

    private void UpdateScrubFromX(int x, bool commit)
    {
        if (_scrubberRect.Width <= 1 || _state.Duration <= 0) return;
        var ratio = Math.Clamp((x - _scrubberRect.Left) / _scrubberRect.Width, 0.0, 1.0);
        _scrubPreviewPos = ratio * _state.Duration;
        _dirty = true;
        RenderAndPresent();
        if (commit) SeekRequested?.Invoke(_scrubPreviewPos);
    }

    private void UpdateVolumeFromX(int x)
    {
        if (_volumeRect.Width <= 1) return;
        var ratio = Math.Clamp((x - _volumeRect.Left) / _volumeRect.Width, 0.0, 1.0);
        var vol = Math.Round(ratio * 100.0);
        _state.Volume = vol;
        _state.Muted = false;
        _dirty = true;
        RenderAndPresent();
        VolumeRequested?.Invoke(vol);
    }

    private void OnFrameTick()
    {
        if (!Visible || IsDisposed) return;
        var now = Stopwatch.GetTimestamp();
        var dt = _lastFrameStamp > 0 ? Math.Clamp((float)(now - _lastFrameStamp) / Stopwatch.Frequency, 0.005f, 0.15f) : 0.033f;
        _lastFrameStamp = now;

        var needsRender = _dirty;

        // Smooth fade in/out
        if (Math.Abs(_fadeAlpha - _targetAlpha) > 0.005f)
        {
            var speed = _targetAlpha > _fadeAlpha ? 1f / 0.14f : 1f / 0.22f;
            _fadeAlpha = _targetAlpha > _fadeAlpha
                ? Math.Min(_targetAlpha, _fadeAlpha + dt * speed)
                : Math.Max(_targetAlpha, _fadeAlpha - dt * speed);
            needsRender = true;
        }
        else if (_targetAlpha <= 0.001f)
        {
            _fadeAlpha = 0f;
            _frameTimer.Stop();
            Hide();
            return;
        }

        // Smoothly spin OSM brand film reel while playing (8s/rev)
        var reelRunning = !_state.Paused && !_state.Buffering && !_state.HasError;
        if (reelRunning && _fadeAlpha > 0.02f)
        {
            _reelAngle = (_reelAngle + dt * 45f) % 360f;
            needsRender = true;
        }

        if (needsRender) RenderAndPresent();
    }

    private void RenderAndPresent()
    {
        if (!Visible || IsDisposed || !IsHandleCreated || _hostBounds.Width < 120 || _hostBounds.Height < 100)
            return;
        _dirty = false;

        var w = _hostBounds.Width;
        var h = _hostBounds.Height;
        var compact = w < 520;
        var medium = w >= 520 && w < 860;
        var padX = compact ? 14f : medium ? 20f : 28f;
        var padTop = compact ? 10f : 18f;
        var padBottom = compact ? 10f : 18f;

        _hits.Clear();

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            // 1. TOP GRADIENT SCRIM (middle stays alpha=0 so video is 100% click-through)
            var topScrimH = Math.Min(h / 2, compact ? 68 : 108);
            using (var topGrad = new LinearGradientBrush(
                new Point(0, 0), new Point(0, topScrimH),
                Color.FromArgb(165, 0, 0, 0), Color.FromArgb(0, 0, 0, 0)))
            {
                g.FillRectangle(topGrad, 0, 0, w, topScrimH);
            }

            // 2. TOP-LEFT: OSM BRAND LOCKUP
            if (w >= 460)
            {
                var brandH = _state.Fullscreen ? 44f : medium ? 32f : 26f;
                OsmBrandRenderer.DrawFullBrandLockup(g, padX, padTop, brandH, PlayerTheme.Accent, _reelAngle);
            }
            else if (w >= 320)
            {
                OsmBrandRenderer.DrawFilmReel(g, padX, padTop + 3f, 22f, PlayerTheme.Accent, _reelAngle);
            }

            // 3. TOP-RIGHT: HILLS FROSTED GLASS CAPSULE (Pin / Minimize / Fullscreen / Close)
            var capBtnW = compact ? 32f : 38f;
            var capH = compact ? 28f : 34f;
            var capW = capBtnW * 4f + 12f;
            var capX = w - padX - capW;
            var capY = padTop;

            using (var capPath = CreatePillPath(capX, capY, capW, capH))
            using (var capFill = new SolidBrush(Color.FromArgb(168, 20, 24, 26)))
            using (var capBorder = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
            {
                g.FillPath(capFill, capPath);
                g.DrawPath(capBorder, capPath);
            }

            var capItems = new (string id, string tip)[]
            {
                ("pin", _state.Pinned ? "取消窗口置顶" : "窗口置顶"),
                ("min", "隐藏到托盘"),
                ("topFs", _state.Fullscreen ? "退出全屏 (F)" : "全屏 (F)"),
                ("close", "关闭浮窗播放")
            };
            for (var i = 0; i < capItems.Length; i++)
            {
                var bx = capX + 6f + i * capBtnW;
                var rect = new RectangleF(bx, capY + 2f, capBtnW, capH - 4f);
                _hits.Add(new HitItem(capItems[i].id, rect, capItems[i].tip));
                var hovered = _hoveredId == capItems[i].id;
                if (hovered)
                {
                    var hColor = capItems[i].id == "close"
                        ? Color.FromArgb(175, 224, 68, 68)
                        : Color.FromArgb(42, 255, 255, 255);
                    using var hb = new SolidBrush(hColor);
                    using var hp = CreatePillPath(rect.X + 2f, rect.Y + 1f, rect.Width - 4f, rect.Height - 2f);
                    g.FillPath(hb, hp);
                }

                var cx = rect.X + rect.Width / 2f;
                var cy = rect.Y + rect.Height / 2f;
                var iconColor = capItems[i].id == "pin" && _state.Pinned
                    ? PlayerTheme.Accent
                    : Color.FromArgb(236, 242, 245);
                var iconSz = compact ? 11f : 12.5f;
                switch (capItems[i].id)
                {
                    case "pin": DrawPinIcon(g, cx, cy, iconSz, iconColor, _state.Pinned); break;
                    case "min": DrawMinimizeIcon(g, cx, cy, iconSz, iconColor); break;
                    case "topFs": DrawMaximizeIcon(g, cx, cy, iconSz, iconColor, _state.Fullscreen); break;
                    case "close": DrawCloseIcon(g, cx, cy, iconSz, iconColor); break;
                }
            }

            // 4. TOP-RIGHT SUBTEXT: CLOCK + LIVE DOWNLOAD SPEED (like Hills' "27.3 MB/s")
            var clockStr = DateTime.Now.ToString("HH:mm");
            var speedStr = FormatSpeed(_state.CacheSpeedBytesPerSec);
            var topMeta = !string.IsNullOrEmpty(speedStr) ? $"{clockStr}  ·  {speedStr}" : clockStr;
            using (var metaFont = new Font("Segoe UI", compact ? 8.2f : 9.2f, FontStyle.Regular))
            {
                var ms = g.MeasureString(topMeta, metaFont);
                var mx = w - padX - ms.Width;
                var my = capY + capH + 5f;
                DrawShadowText(g, topMeta, metaFont, Color.FromArgb(228, 234, 236), mx, my);
            }

            // 5. TOP-CENTER UPDATE PILL (only when update available)
            if (!string.IsNullOrWhiteSpace(_state.AvailableUpdateTag))
            {
                var uText = _state.UpdateDownloading
                    ? $"正在下载 {_state.AvailableUpdateTag}…"
                    : $"新版本 {_state.AvailableUpdateTag} · 立即更新";
                using var uFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
                var us = g.MeasureString(uText, uFont);
                var closeW = _state.UpdateDownloading ? 0f : 22f;
                var pillW = us.Width + 22f + closeW;
                var pillH = 26f;
                var pillX = Math.Clamp((w - pillW) / 2f, padX + 40f, Math.Max(padX + 40f, capX - pillW - 10f));
                if (pillX + pillW < capX - 4f)
                {
                    var pillY = capY + (capH - pillH) / 2f;
                    using var upath = CreatePillPath(pillX, pillY, pillW, pillH);
                    using var ubg = new SolidBrush(Color.FromArgb(215, PlayerTheme.Accent));
                    g.FillPath(ubg, upath);
                    g.DrawString(uText, uFont, Brushes.White, pillX + 11f, pillY + (pillH - us.Height) / 2f);
                    if (!_state.UpdateDownloading)
                    {
                        _hits.Add(new HitItem("update", new RectangleF(pillX, pillY, pillW - closeW, pillH), "一键自动更新并重启"));
                        var cRect = new RectangleF(pillX + pillW - closeW, pillY, closeW, pillH);
                        _hits.Add(new HitItem("updateClose", cRect, "暂不提示此版本"));
                        DrawCloseIcon(g, cRect.X + cRect.Width / 2f - 2f, cRect.Y + cRect.Height / 2f, 8f, Color.White);
                    }
                }
            }

            // 6. BOTTOM CONTROLS GEOMETRY (bottom-up layout)
            var controlRowH = compact ? 36f : 44f;
            var controlRowY = h - padBottom - controlRowH;
            var timeRowH = compact ? 16f : 20f;
            var timeRowY = controlRowY - timeRowH - (compact ? 4f : 8f);
            var scrubberH = compact ? 18f : 22f;
            var scrubberY = timeRowY - scrubberH;
            var hasChapters = _state.Chapters is { Count: > 0 } && _state.Duration > 0;
            var chapterTagSpace = hasChapters ? 16f : 0f;

            // Title & Logo height above scrubber
            var hasLogo = _titleLogo != null && _titleLogo.Width > 0 && _titleLogo.Height > 0;
            var logoMaxH = compact ? 26f : _state.Fullscreen ? 48f : 38f;
            var titleBlockH = 0f;
            var showSubtitleLine = !string.IsNullOrWhiteSpace(_state.Subtitle) && !compact;
            if (hasLogo)
            {
                titleBlockH = logoMaxH + (showSubtitleLine ? 24f : 6f);
            }
            else
            {
                titleBlockH = (compact ? 22f : 30f) + (showSubtitleLine ? 22f : 4f);
            }

            var titleTopY = Math.Max(topScrimH * 0.6f, scrubberY - chapterTagSpace - titleBlockH - (compact ? 4f : 10f));

            // Bottom gradient scrim
            var bottomScrimTop = (int)Math.Max(0, titleTopY - (compact ? 28f : 48f));
            var bottomScrimH = Math.Max(1, h - bottomScrimTop);
            using (var botGrad = new LinearGradientBrush(
                new Point(0, bottomScrimTop), new Point(0, h),
                Color.FromArgb(0, 0, 0, 0), Color.FromArgb(215, 0, 0, 0)))
            {
                g.FillRectangle(botGrad, 0, bottomScrimTop, w, bottomScrimH);
            }

            // 7. TITLE LOGO / TITLE TEXT + YEAR/SUBTITLE + SKIP PILL
            var skipW = 0f;
            if (!string.IsNullOrWhiteSpace(_state.SkipLabel))
            {
                using var skFont = new Font("Segoe UI", compact ? 8.5f : 9.5f, FontStyle.Bold);
                var ss = g.MeasureString(_state.SkipLabel, skFont);
                var skH = compact ? 26f : 30f;
                skipW = ss.Width + 24f;
                var skX = w - padX - skipW;
                var skY = scrubberY - chapterTagSpace - skH - 8f;
                var skRect = new RectangleF(skX, skY, skipW, skH);
                _hits.Add(new HitItem("skip", skRect, _state.SkipLabel));
                using var skPath = CreatePillPath(skX, skY, skipW, skH);
                var skAlpha = _hoveredId == "skip" ? 245 : 210;
                using var skBrush = new SolidBrush(Color.FromArgb(skAlpha, PlayerTheme.Accent));
                g.FillPath(skBrush, skPath);
                g.DrawString(_state.SkipLabel, skFont, Brushes.White, skX + 12f, skY + (skH - ss.Height) / 2f);
            }

            var maxTitleW = Math.Max(120f, w - padX * 2f - (skipW > 0 ? skipW + 14f : 0f));
            if (hasLogo && _titleLogo != null)
            {
                var scale = Math.Min(Math.Min(maxTitleW, _state.Fullscreen ? 360f : 240f) / _titleLogo.Width, logoMaxH / _titleLogo.Height);
                var lw = Math.Max(1f, _titleLogo.Width * scale);
                var lh = Math.Max(1f, _titleLogo.Height * scale);
                var ly = titleTopY + (logoMaxH - lh);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(_titleLogo, padX, ly, lw, lh);

                if (showSubtitleLine)
                {
                    using var subFont = new Font("Segoe UI", compact ? 8.5f : 10.5f, FontStyle.Regular);
                    DrawShadowText(g, _state.Subtitle, subFont, Color.FromArgb(220, 228, 232), padX, titleTopY + logoMaxH + 4f, maxTitleW);
                }
            }
            else
            {
                using var tFont = new Font("Segoe UI", compact ? 11f : _state.Fullscreen ? 18f : 14f, FontStyle.Bold);
                DrawShadowText(g, _state.Title, tFont, Color.White, padX, titleTopY, maxTitleW);
                if (showSubtitleLine && !string.Equals(_state.Subtitle, _state.Title, StringComparison.Ordinal))
                {
                    using var subFont = new Font("Segoe UI", 10f, FontStyle.Regular);
                    DrawShadowText(g, _state.Subtitle, subFont, Color.FromArgb(210, 220, 224), padX, titleTopY + (_state.Fullscreen ? 30f : 24f), maxTitleW);
                }
            }

            // 8. SCRUBBER BAR + CHAPTER REGIONS + TIME LABELS
            _scrubberRect = new RectangleF(padX, scrubberY, Math.Max(40f, w - padX * 2f), scrubberH);
            _hits.Add(new HitItem("scrubber", new RectangleF(_scrubberRect.X, _scrubberRect.Y - 4f, _scrubberRect.Width, _scrubberRect.Height + 8f), ""));

            var scrubHovered = _hoveredId == "scrubber" || _draggingScrubber;
            var trackH = scrubHovered ? 6f : 4f;
            var trackY = _scrubberRect.Y + (_scrubberRect.Height - trackH) / 2f;

            using (var trackBg = new SolidBrush(Color.FromArgb(88, 255, 255, 255)))
            using (var trackPath = CreatePillPath(_scrubberRect.X, trackY, _scrubberRect.Width, trackH))
            {
                g.FillPath(trackBg, trackPath);
            }

            var displayPos = _draggingScrubber ? _scrubPreviewPos : _state.Position;
            if (_state.Duration > 0)
            {
                // Intro / Credits highlights & subtle tags
                using var tagFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
                foreach (var chap in _state.Chapters)
                {
                    if (chap.End <= chap.Start || chap.Start >= _state.Duration) continue;
                    var sr = Math.Clamp(chap.Start / _state.Duration, 0, 1);
                    var er = Math.Clamp(chap.End / _state.Duration, 0, 1);
                    var chapX = _scrubberRect.X + (float)(_scrubberRect.Width * sr);
                    var rw = Math.Max(4f, (float)(_scrubberRect.Width * (er - sr)));
                    var isIntro = chap.Type.Equals("intro", StringComparison.OrdinalIgnoreCase);
                    var isCommercial = chap.Type.Equals("commercial", StringComparison.OrdinalIgnoreCase);
                    var isPreview = chap.Type.Equals("preview", StringComparison.OrdinalIgnoreCase);
                    var cColor = isIntro
                        ? PlayerTheme.IntroRegion
                        : (isCommercial
                            ? PlayerTheme.CommercialRegion
                            : (isPreview ? PlayerTheme.PreviewRegion : PlayerTheme.CreditsRegion));
                    using var cb = new SolidBrush(cColor);
                    using var cp = CreatePillPath(chapX, trackY, rw, trackH);
                    g.FillPath(cb, cp);

                    if (!compact && !string.IsNullOrEmpty(chap.Label))
                    {
                        var ts = g.MeasureString(chap.Label, tagFont);
                        var pw = ts.Width + 8f;
                        var ph = ts.Height + 1f;
                        var px = Math.Clamp(chapX, _scrubberRect.X, Math.Max(_scrubberRect.X, _scrubberRect.Right - pw));
                        var py = trackY - ph - 4f;
                        using var pbg = new SolidBrush(Color.FromArgb(185, 16, 20, 22));
                        using var pp = CreatePillPath(px, py, pw, ph);
                        using var tb = new SolidBrush(cColor);
                        g.FillPath(pbg, pp);
                        g.DrawString(chap.Label, tagFont, tb, px + 4f, py + 0.5f);
                    }
                }

                // Subtle Blu-ray chapter notches on scrubber
                if (_state.BlurayChapters.Count > 1)
                {
                    using var tickBrush = new SolidBrush(Color.FromArgb(140, 255, 255, 255));
                    foreach (var ch in _state.BlurayChapters)
                    {
                        if (ch.StartSeconds <= 1.0 || ch.StartSeconds >= _state.Duration - 1.0) continue;
                        var tx = _scrubberRect.X + (float)(_scrubberRect.Width * Math.Clamp(ch.StartSeconds / _state.Duration, 0, 1));
                        g.FillRectangle(tickBrush, tx - 0.75f, trackY - 1f, 1.5f, trackH + 2f);
                    }
                }

                // Hover / drag preview fill + floating thumbnail card (if BIF available) or timestamp pill
                var showScrubPreview = _draggingScrubber || (scrubHovered && _mousePos.X >= _scrubberRect.X && _mousePos.X <= _scrubberRect.Right);
                if (showScrubPreview)
                {
                    var hRatio = _draggingScrubber
                        ? (float)Math.Clamp(_scrubPreviewPos / _state.Duration, 0.0, 1.0)
                        : Math.Clamp((_mousePos.X - _scrubberRect.X) / _scrubberRect.Width, 0f, 1f);
                    var previewX = _scrubberRect.X + _scrubberRect.Width * hRatio;
                    if (!_draggingScrubber)
                    {
                        var hx = _scrubberRect.Width * hRatio;
                        if (hx > 1f)
                        {
                            using var hb = new SolidBrush(Color.FromArgb(72, 255, 255, 255));
                            using var hp = CreatePillPath(_scrubberRect.X, trackY, hx, trackH);
                            g.FillPath(hb, hp);
                        }
                    }

                    var hoverSec = _draggingScrubber ? _scrubPreviewPos : hRatio * _state.Duration;
                    var hoverChap = _state.Chapters.FirstOrDefault(c => hoverSec >= c.Start && hoverSec <= c.End);
                    var hoverBdChap = hoverChap == null && _state.BlurayChapters.Count > 1
                        ? _state.BlurayChapters.LastOrDefault(c => hoverSec >= c.StartSeconds)
                        : null;
                    var hoverTip = hoverChap != null && !string.IsNullOrEmpty(hoverChap.Label)
                        ? $"{hoverChap.Label} · {PlayerTheme.FormatTime(hoverSec)}"
                        : hoverBdChap != null
                            ? $"{hoverBdChap.Title} · {PlayerTheme.FormatTime(hoverSec)}"
                            : PlayerTheme.FormatTime(hoverSec);

                    var previewImg = _previewStore?.GetFrameAt(hoverSec);
                    using var tipFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
                    if (previewImg != null && previewImg.Width > 0 && previewImg.Height > 0)
                    {
                        var maxW = _state.Fullscreen ? 224f : compact ? 132f : 176f;
                        var maxH = _state.Fullscreen ? 126f : compact ? 74f : 99f;
                        var scale = Math.Min(maxW / previewImg.Width, maxH / previewImg.Height);
                        var cardW = Math.Max(76f, previewImg.Width * scale);
                        var cardH = Math.Max(44f, previewImg.Height * scale);
                        var px = Math.Clamp(previewX - cardW / 2f, _scrubberRect.X, Math.Max(_scrubberRect.X, _scrubberRect.Right - cardW));
                        var py = Math.Max(10f, trackY - cardH - 12f);
                        var cardRect = new RectangleF(px, py, cardW, cardH);

                        using (var shadowPath = CreateRoundedRect(px + 1f, py + 3f, cardW, cardH, 8f))
                        using (var shadowBrush = new SolidBrush(Color.FromArgb(145, 0, 0, 0)))
                            g.FillPath(shadowBrush, shadowPath);

                        using (var cardPath = CreateRoundedRect(px, py, cardW, cardH, 8f))
                        {
                            var stateSave = g.Save();
                            g.SetClip(cardPath);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(previewImg, cardRect);

                            var footH = Math.Min(26f, cardH * 0.42f);
                            var footRect = new RectangleF(px, py + cardH - footH, cardW, footH);
                            using (var footGrad = new LinearGradientBrush(
                                new PointF(px, footRect.Top),
                                new PointF(px, footRect.Bottom),
                                Color.FromArgb(0, 0, 0, 0),
                                Color.FromArgb(215, 0, 0, 0)))
                            {
                                g.FillRectangle(footGrad, footRect);
                            }

                            var ts = g.MeasureString(hoverTip, tipFont);
                            var tx = px + Math.Max(4f, (cardW - ts.Width) / 2f);
                            var ty = py + cardH - ts.Height - 3f;
                            DrawShadowText(g, hoverTip, tipFont, Color.White, tx, ty, cardW - 8f);
                            g.Restore(stateSave);

                            using var borderPen = new Pen(Color.FromArgb(150, 255, 255, 255), 1.2f);
                            g.DrawPath(borderPen, cardPath);
                        }
                    }
                    else
                    {
                        var ts = g.MeasureString(hoverTip, tipFont);
                        var pw = ts.Width + 12f;
                        var ph = ts.Height + 4f;
                        var px = Math.Clamp(previewX - pw / 2f, _scrubberRect.X, Math.Max(_scrubberRect.X, _scrubberRect.Right - pw));
                        var py = trackY - ph - 9f;
                        using var tipBg = new SolidBrush(Color.FromArgb(225, 18, 22, 24));
                        using var tipPath = CreatePillPath(px, py, pw, ph);
                        g.FillPath(tipBg, tipPath);
                        g.DrawString(hoverTip, tipFont, Brushes.White, px + 6f, py + 2f);
                    }
                }

                // Active progress fill (OSM theme accent!) + crisp Hills white thumb
                var pRatio = Math.Clamp(displayPos / _state.Duration, 0.0, 1.0);
                var fillW = (float)(_scrubberRect.Width * pRatio);
                if (fillW > 1f)
                {
                    using var fg = new SolidBrush(PlayerTheme.Accent);
                    using var fp = CreatePillPath(_scrubberRect.X, trackY, fillW, trackH);
                    g.FillPath(fg, fp);
                }

                var thumbD = scrubHovered ? 15f : 12f;
                var thumbX = Math.Clamp(_scrubberRect.X + fillW - thumbD / 2f, _scrubberRect.X, _scrubberRect.Right - thumbD);
                var thumbY = trackY + trackH / 2f - thumbD / 2f;
                using var thumbShadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0));
                g.FillEllipse(thumbShadow, thumbX, thumbY + 1.5f, thumbD, thumbD);
                g.FillEllipse(Brushes.White, thumbX, thumbY, thumbD, thumbD);
            }

            // Time labels directly below scrubber (00:34:30 ... 02:42:02)
            using (var timeFont = new Font("Segoe UI", compact ? 8f : 9f, FontStyle.Regular))
            {
                var leftTime = PlayerTheme.FormatTime(displayPos);
                var rightTime = PlayerTheme.FormatTime(_state.Duration);
                var rs = g.MeasureString(rightTime, timeFont);
                DrawShadowText(g, leftTime, timeFont, Color.FromArgb(225, 232, 234), padX, timeRowY);
                DrawShadowText(g, rightTime, timeFont, Color.FromArgb(225, 232, 234), w - padX - rs.Width, timeRowY);
            }

            // 9. BOTTOM CONTROL ROW — LEFT: Circular Play/Pause + Prev/Next + Speaker + Inline Volume Slider
            var lx = padX;
            var rowCy = controlRowY + controlRowH / 2f;

            // Big circular white Play/Pause button (Hills signature centerpiece!)
            var playD = compact ? 32f : 40f;
            var playRect = new RectangleF(lx, rowCy - playD / 2f, playD, playD);
            _hits.Add(new HitItem("play", playRect, _state.Paused ? "播放 (Space)" : "暂停 (Space)"));
            var playScale = _hoveredId == "play" ? 1.5f : 0f;
            using (var playShadow = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                g.FillEllipse(playShadow, playRect.X - playScale, playRect.Y - playScale + 2f, playRect.Width + playScale * 2f, playRect.Height + playScale * 2f);
            using (var playBg = new SolidBrush(_hoveredId == "play" ? Color.White : Color.FromArgb(245, 248, 250)))
                g.FillEllipse(playBg, playRect.X - playScale, playRect.Y - playScale, playRect.Width + playScale * 2f, playRect.Height + playScale * 2f);
            var playIconColor = Color.FromArgb(18, 22, 24);
            if (_state.Paused)
                DrawPlayTriangle(g, playRect.X + playRect.Width / 2f + 1.5f, rowCy, compact ? 11f : 14f, playIconColor);
            else
                DrawPauseBars(g, playRect.X + playRect.Width / 2f, rowCy, compact ? 11f : 14f, playIconColor);
            lx += playD + (compact ? 6f : 10f);

            var btnSize = compact ? 28f : 34f;
            var btnGap = compact ? 2f : 6f;

            if (_state.HasPrev)
            {
                var r = new RectangleF(lx, rowCy - btnSize / 2f, btnSize, btnSize);
                _hits.Add(new HitItem("prev", r, "上一集 / 上一首"));
                DrawCircleHover(g, r, _hoveredId == "prev");
                DrawPrevIcon(g, r.X + r.Width / 2f, rowCy, compact ? 12f : 14f, Color.White);
                lx += btnSize + btnGap;
            }
            if (_state.HasNext)
            {
                var r = new RectangleF(lx, rowCy - btnSize / 2f, btnSize, btnSize);
                _hits.Add(new HitItem("next", r, "下一集 / 下一首"));
                DrawCircleHover(g, r, _hoveredId == "next");
                DrawNextIcon(g, r.X + r.Width / 2f, rowCy, compact ? 12f : 14f, Color.White);
                lx += btnSize + btnGap;
            }

            // Mute / Speaker button
            var muteRect = new RectangleF(lx, rowCy - btnSize / 2f, btnSize, btnSize);
            _hits.Add(new HitItem("mute", muteRect, _state.Muted ? "取消静音 (M)" : "静音 (M)"));
            DrawCircleHover(g, muteRect, _hoveredId == "mute");
            DrawSpeakerIcon(g, muteRect.X + muteRect.Width / 2f, rowCy, compact ? 14f : 16f, Color.White, _state.Muted || _state.Volume <= 0);
            lx += btnSize + 4f;

            // Inline Volume Slider (shown when width >= 430px)
            if (w >= 430)
            {
                var volW = compact ? 54f : 84f;
                _volumeRect = new RectangleF(lx, rowCy - 10f, volW, 20f);
                _hits.Add(new HitItem("volume", _volumeRect, $"音量 {(_state.Muted ? 0 : Math.Round(_state.Volume))}%"));
                var volHovered = _hoveredId == "volume" || _draggingVolume;
                var vtH = volHovered ? 5f : 3.5f;
                var vtY = rowCy - vtH / 2f;
                using (var vbg = new SolidBrush(Color.FromArgb(85, 255, 255, 255)))
                using (var vp = CreatePillPath(_volumeRect.X, vtY, _volumeRect.Width, vtH))
                    g.FillPath(vbg, vp);

                var volRatio = _state.Muted ? 0.0 : Math.Clamp(_state.Volume / 100.0, 0.0, 1.0);
                var vFill = (float)(_volumeRect.Width * volRatio);
                if (vFill > 1f)
                {
                    using var vfg = new SolidBrush(Color.White);
                    using var vfp = CreatePillPath(_volumeRect.X, vtY, vFill, vtH);
                    g.FillPath(vfg, vfp);
                }
                var vThumb = volHovered ? 13f : 11f;
                var vtx = Math.Clamp(_volumeRect.X + vFill - vThumb / 2f, _volumeRect.X, _volumeRect.Right - vThumb);
                g.FillEllipse(Brushes.White, vtx, rowCy - vThumb / 2f, vThumb, vThumb);
            }
            else
            {
                _volumeRect = RectangleF.Empty;
            }

            // 10. BOTTOM CONTROL ROW — RIGHT: [1.0x] [♪] [弹] [CC] [音轨] [⚙] [⛶]
            var rx = w - padX;
            var rightOrder = new List<(string id, string tip, float customW)>
            {
                ("fs", _state.Fullscreen ? "退出全屏 (F)" : "全屏 (F)", btnSize),
                ("settings", "设置 / 旋转 / 详情 / 浮窗大小", btnSize),
            };
            if (!compact)
            {
                rightOrder.Add(("audio", "音轨选择", btnSize));
                rightOrder.Add(("subtitle", "字幕 / 偏移 / 大小", btnSize));
            }
            if (_state.IsBlurayDisc)
                rightOrder.Add(("bdmenu", "蓝光原盘菜单 (B)", btnSize));
            rightOrder.Add(("danmaku", _state.DanmakuEnabled ? "关闭弹幕 (D) · 右键设置" : "开启弹幕 (D) · 右键设置", btnSize));
            if (_state.LinkedAudioAvailable)
                rightOrder.Add(("music", _state.LinkedAudioEnabled ? "切回 MV 原声 (A)" : "切换到音乐原声 (A)", btnSize));
            if (!compact)
            {
                var spText = $"{_state.Speed:0.##}x";
                rightOrder.Add(("speed", $"播放倍速 ({spText})", 42f));
            }

            foreach (var item in rightOrder)
            {
                rx -= item.customW;
                var r = new RectangleF(rx, rowCy - btnSize / 2f, item.customW, btnSize);
                _hits.Add(new HitItem(item.id, r, item.tip));
                DrawCircleHover(g, r, _hoveredId == item.id);
                var cx = r.X + r.Width / 2f;
                var iconSz = compact ? 14f : 16f;
                switch (item.id)
                {
                    case "fs":
                        DrawFullscreenCornersIcon(g, cx, rowCy, iconSz, Color.White, _state.Fullscreen);
                        break;
                    case "settings":
                        DrawGearIcon(g, cx, rowCy, iconSz, Color.White);
                        break;
                    case "audio":
                        DrawAudioTrackIcon(g, cx, rowCy, iconSz, Color.White);
                        break;
                    case "subtitle":
                        DrawCcIcon(g, cx, rowCy, iconSz, Color.White);
                        break;
                    case "bdmenu":
                        DrawBlurayBadgeIcon(g, cx, rowCy, iconSz, _state.BlurayMenuOpen ? PlayerTheme.Accent : Color.White, _state.BlurayMenuOpen);
                        break;
                    case "danmaku":
                        DrawDanmakuIcon(g, cx, rowCy, iconSz, _state.DanmakuEnabled ? PlayerTheme.Accent : Color.FromArgb(215, 224, 226), _state.DanmakuEnabled);
                        break;
                    case "music":
                        DrawMusicNoteIcon(g, cx, rowCy, iconSz, _state.LinkedAudioEnabled ? PlayerTheme.Accent : Color.FromArgb(220, 228, 230));
                        break;
                    case "speed":
                        using (var spFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
                        {
                            var spLabel = $"{_state.Speed:0.##}x";
                            var ssz = g.MeasureString(spLabel, spFont);
                            var spColor = Math.Abs(_state.Speed - 1.0) > 0.01 ? PlayerTheme.Accent : Color.White;
                            DrawShadowText(g, spLabel, spFont, spColor, cx - ssz.Width / 2f, rowCy - ssz.Height / 2f);
                        }
                        break;
                }
                rx -= btnGap;
            }
        }

        PresentBitmap(bmp, new Point(_hostBounds.Left, _hostBounds.Top), (byte)Math.Clamp(Math.Round(_fadeAlpha * 255f), 0, 255));
    }

    private static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec < 1024) return "";
        var mb = bytesPerSec / (1024.0 * 1024.0);
        if (mb >= 0.1) return $"{mb:0.1} MB/s";
        return $"{bytesPerSec / 1024.0:0} KB/s";
    }

    private static void DrawShadowText(Graphics g, string text, Font font, Color color, float x, float y, float maxWidth = 0)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var shadow = new SolidBrush(Color.FromArgb(190, 0, 0, 0));
        using var fg = new SolidBrush(color);
        if (maxWidth > 0)
        {
            using var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            var rect = new RectangleF(x, y, maxWidth, font.Height + 6);
            var sRect = new RectangleF(x + 1.2f, y + 1.2f, maxWidth, font.Height + 6);
            g.DrawString(text, font, shadow, sRect, fmt);
            g.DrawString(text, font, fg, rect, fmt);
        }
        else
        {
            g.DrawString(text, font, shadow, x + 1.2f, y + 1.2f);
            g.DrawString(text, font, fg, x, y);
        }
    }

    private static void DrawCircleHover(Graphics g, RectangleF r, bool hovered)
    {
        if (!hovered) return;
        using var b = new SolidBrush(Color.FromArgb(44, 255, 255, 255));
        using var p = CreatePillPath(r.X + 1f, r.Y + 1f, r.Width - 2f, r.Height - 2f);
        g.FillPath(b, p);
    }

    private static void DrawPlayTriangle(Graphics g, float cx, float cy, float size, Color color)
    {
        var r = size * 0.52f;
        var pts = new[]
        {
            new PointF(cx - r * 0.85f, cy - r),
            new PointF(cx - r * 0.85f, cy + r),
            new PointF(cx + r, cy)
        };
        using var b = new SolidBrush(color);
        g.FillPolygon(b, pts);
    }

    private static void DrawPauseBars(Graphics g, float cx, float cy, float size, Color color)
    {
        var barW = size * 0.28f;
        var barH = size * 0.92f;
        var gap = size * 0.22f;
        using var b = new SolidBrush(color);
        using var p1 = CreateRoundedRect(cx - gap / 2f - barW, cy - barH / 2f, barW, barH, 1.5f);
        using var p2 = CreateRoundedRect(cx + gap / 2f, cy - barH / 2f, barW, barH, 1.5f);
        g.FillPath(b, p1);
        g.FillPath(b, p2);
    }

    private static void DrawPrevIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var h = size * 0.78f;
        var w = size * 0.55f;
        using var b = new SolidBrush(color);
        g.FillRectangle(b, cx - w * 0.9f, cy - h / 2f, 2f, h);
        g.FillPolygon(b, new[]
        {
            new PointF(cx + w * 0.8f, cy - h / 2f),
            new PointF(cx + w * 0.8f, cy + h / 2f),
            new PointF(cx - w * 0.55f, cy)
        });
    }

    private static void DrawNextIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var h = size * 0.78f;
        var w = size * 0.55f;
        using var b = new SolidBrush(color);
        g.FillRectangle(b, cx + w * 0.9f - 2f, cy - h / 2f, 2f, h);
        g.FillPolygon(b, new[]
        {
            new PointF(cx - w * 0.8f, cy - h / 2f),
            new PointF(cx - w * 0.8f, cy + h / 2f),
            new PointF(cx + w * 0.55f, cy)
        });
    }

    private static void DrawSpeakerIcon(Graphics g, float cx, float cy, float size, Color color, bool muted)
    {
        var r = size * 0.5f;
        using var b = new SolidBrush(color);
        using var p = new Pen(color, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var poly = new[]
        {
            new PointF(cx - r * 0.9f, cy - r * 0.35f),
            new PointF(cx - r * 0.45f, cy - r * 0.35f),
            new PointF(cx + r * 0.1f, cy - r * 0.8f),
            new PointF(cx + r * 0.1f, cy + r * 0.8f),
            new PointF(cx - r * 0.45f, cy + r * 0.35f),
            new PointF(cx - r * 0.9f, cy + r * 0.35f),
        };
        g.FillPolygon(b, poly);
        if (muted)
        {
            g.DrawLine(p, cx + r * 0.38f, cy - r * 0.35f, cx + r * 0.95f, cy + r * 0.35f);
            g.DrawLine(p, cx + r * 0.95f, cy - r * 0.35f, cx + r * 0.38f, cy + r * 0.35f);
        }
        else
        {
            g.DrawArc(p, cx - r * 0.1f, cy - r * 0.48f, r * 0.7f, r * 0.96f, -55, 110);
            g.DrawArc(p, cx - r * 0.05f, cy - r * 0.78f, r * 1.15f, r * 1.56f, -55, 110);
        }
    }

    private static void DrawPinIcon(Graphics g, float cx, float cy, float size, Color color, bool pinned)
    {
        var r = size * 0.48f;
        using var pen = new Pen(color, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        // Classic crisp vertical pushpin matching Hills top-right capsule
        var head = new[]
        {
            new PointF(cx - r * 0.55f, cy - r * 0.85f),
            new PointF(cx + r * 0.55f, cy - r * 0.85f),
            new PointF(cx + r * 0.42f, cy - r * 0.05f),
            new PointF(cx + r * 0.75f, cy + r * 0.25f),
            new PointF(cx - r * 0.75f, cy + r * 0.25f),
            new PointF(cx - r * 0.42f, cy - r * 0.05f),
        };
        if (pinned) g.FillPolygon(brush, head);
        else g.DrawPolygon(pen, head);
        g.DrawLine(pen, cx, cy + r * 0.25f, cx, cy + r * 0.95f);
    }

    private static void DrawMinimizeIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var r = size * 0.48f;
        using var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, cx - r, cy, cx + r, cy);
    }

    private static void DrawMaximizeIcon(Graphics g, float cx, float cy, float size, Color color, bool isFullscreen)
    {
        var r = size * 0.45f;
        using var pen = new Pen(color, 1.5f) { LineJoin = LineJoin.Round };
        if (isFullscreen)
        {
            g.DrawRectangle(pen, cx - r * 0.95f, cy - r * 0.55f, r * 1.35f, r * 1.35f);
            g.DrawLine(pen, cx - r * 0.45f, cy - r * 0.95f, cx + r * 0.95f, cy - r * 0.95f);
            g.DrawLine(pen, cx + r * 0.95f, cy - r * 0.95f, cx + r * 0.95f, cy + r * 0.45f);
        }
        else
        {
            using var path = CreateRoundedRect(cx - r, cy - r, r * 2f, r * 2f, 2f);
            g.DrawPath(pen, path);
        }
    }

    private static void DrawCloseIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var r = size * 0.42f;
        using var pen = new Pen(color, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
        g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
    }

    private static void DrawBlurayBadgeIcon(Graphics g, float cx, float cy, float size, Color color, bool active)
    {
        var w = size * 1.48f;
        var h = size * 1.02f;
        var rect = new RectangleF(cx - w / 2f, cy - h / 2f, w, h);
        using var path = CreateRoundedRect(rect.X, rect.Y, rect.Width, rect.Height, 3.5f);
        if (active)
        {
            using var fill = new SolidBrush(color);
            g.FillPath(fill, path);
        }
        else
        {
            using var pen = new Pen(color, 1.5f);
            g.DrawPath(pen, path);
        }
        using var font = new Font("Segoe UI", Math.Max(7.2f, size * 0.50f), FontStyle.Bold);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var tb = new SolidBrush(active ? Color.White : color);
        g.DrawString("BD", font, tb, new RectangleF(rect.X, rect.Y + 0.4f, rect.Width, rect.Height), fmt);
    }

    private static void DrawMusicNoteIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var r = size * 0.5f;
        using var b = new SolidBrush(color);
        using var pen = new Pen(color, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.FillEllipse(b, cx - r * 0.65f, cy + r * 0.15f, r * 0.85f, r * 0.65f);
        g.DrawLine(pen, cx + r * 0.12f, cy + r * 0.42f, cx + r * 0.12f, cy - r * 0.85f);
        g.DrawLine(pen, cx + r * 0.12f, cy - r * 0.85f, cx + r * 0.78f, cy - r * 0.55f);
    }

    private static void DrawDanmakuIcon(Graphics g, float cx, float cy, float size, Color color, bool enabled)
    {
        var w = size * 1.25f;
        var h = size * 0.95f;
        using var path = CreateRoundedRect(cx - w / 2f, cy - h / 2f, w, h, 3.5f);
        if (enabled)
        {
            using var bg = new SolidBrush(color);
            g.FillPath(bg, path);
        }
        else
        {
            using var pen = new Pen(color, 1.5f);
            g.DrawPath(pen, path);
        }
        using var font = new Font("Segoe UI", size * 0.52f, FontStyle.Bold);
        var sz = g.MeasureString("弹", font);
        using var tb = new SolidBrush(enabled ? Color.White : color);
        g.DrawString("弹", font, tb, cx - sz.Width / 2f, cy - sz.Height / 2f + 0.5f);
    }

    private static void DrawCcIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var w = size * 1.25f;
        var h = size * 0.92f;
        using var path = CreateRoundedRect(cx - w / 2f, cy - h / 2f, w, h, 3f);
        using var bg = new SolidBrush(color);
        g.FillPath(bg, path);
        using var font = new Font("Segoe UI", size * 0.46f, FontStyle.Bold);
        var sz = g.MeasureString("CC", font);
        using var tb = new SolidBrush(Color.FromArgb(18, 22, 24));
        g.DrawString("CC", font, tb, cx - sz.Width / 2f, cy - sz.Height / 2f + 0.4f);
    }

    private static void DrawAudioTrackIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var w = size * 1.2f;
        var h = size * 0.9f;
        using var path = CreateRoundedRect(cx - w / 2f, cy - h / 2f, w, h, 3f);
        using var pen = new Pen(color, 1.5f);
        g.DrawPath(pen, path);
        using var barPen = new Pen(color, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var xs = new[] { cx - w * 0.26f, cx - w * 0.08f, cx + w * 0.1f, cx + w * 0.28f };
        var hs = new[] { h * 0.24f, h * 0.50f, h * 0.34f, h * 0.46f };
        for (var i = 0; i < xs.Length; i++)
            g.DrawLine(barPen, xs[i], cy - hs[i] / 2f, xs[i], cy + hs[i] / 2f);
    }

    private static void DrawGearIcon(Graphics g, float cx, float cy, float size, Color color)
    {
        var outer = size * 0.48f;
        var inner = size * 0.33f;
        var hole = size * 0.17f;
        using var path = new GraphicsPath(FillMode.Alternate);
        const int teeth = 8;
        var pts = new PointF[teeth * 4];
        for (var i = 0; i < teeth; i++)
        {
            var baseA = i * (2 * Math.PI / teeth);
            var step = 2 * Math.PI / (teeth * 4);
            pts[i * 4 + 0] = new PointF(cx + (float)(Math.Cos(baseA) * inner), cy + (float)(Math.Sin(baseA) * inner));
            pts[i * 4 + 1] = new PointF(cx + (float)(Math.Cos(baseA + step) * outer), cy + (float)(Math.Sin(baseA + step) * outer));
            pts[i * 4 + 2] = new PointF(cx + (float)(Math.Cos(baseA + step * 2.1) * outer), cy + (float)(Math.Sin(baseA + step * 2.1) * outer));
            pts[i * 4 + 3] = new PointF(cx + (float)(Math.Cos(baseA + step * 3.1) * inner), cy + (float)(Math.Sin(baseA + step * 3.1) * inner));
        }
        path.AddPolygon(pts);
        path.AddEllipse(cx - hole, cy - hole, hole * 2f, hole * 2f);
        using var b = new SolidBrush(color);
        g.FillPath(b, path);
    }

    private static void DrawFullscreenCornersIcon(Graphics g, float cx, float cy, float size, Color color, bool isFullscreen)
    {
        var r = size * 0.46f;
        var arm = size * 0.25f;
        using var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (!isFullscreen)
        {
            // Expand corners
            g.DrawLines(pen, new[] { new PointF(cx - r, cy - r + arm), new PointF(cx - r, cy - r), new PointF(cx - r + arm, cy - r) });
            g.DrawLines(pen, new[] { new PointF(cx + r - arm, cy - r), new PointF(cx + r, cy - r), new PointF(cx + r, cy - r + arm) });
            g.DrawLines(pen, new[] { new PointF(cx - r, cy + r - arm), new PointF(cx - r, cy + r), new PointF(cx - r + arm, cy + r) });
            g.DrawLines(pen, new[] { new PointF(cx + r - arm, cy + r), new PointF(cx + r, cy + r), new PointF(cx + r, cy + r - arm) });
        }
        else
        {
            // Collapse corners
            var k = r * 0.35f;
            g.DrawLines(pen, new[] { new PointF(cx - r, cy - k), new PointF(cx - k, cy - k), new PointF(cx - k, cy - r) });
            g.DrawLines(pen, new[] { new PointF(cx + r, cy - k), new PointF(cx + k, cy - k), new PointF(cx + k, cy - r) });
            g.DrawLines(pen, new[] { new PointF(cx - r, cy + k), new PointF(cx - k, cy + k), new PointF(cx - k, cy + r) });
            g.DrawLines(pen, new[] { new PointF(cx + r, cy + k), new PointF(cx + k, cy + k), new PointF(cx + k, cy + r) });
        }
    }

    private static Cursor CursorForResizeHit(int hit) => hit switch
    {
        13 or 17 => Cursors.SizeNWSE,
        14 or 16 => Cursors.SizeNESW,
        10 or 11 => Cursors.SizeWE,
        12 or 15 => Cursors.SizeNS,
        _ => Cursors.Default
    };

    private static GraphicsPath CreatePillPath(float x, float y, float w, float h)
        => CreateRoundedRect(x, y, w, h, Math.Min(w, h) / 2f);

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        r = Math.Max(0.5f, Math.Min(r, Math.Min(w, h) / 2f));
        var path = new GraphicsPath();
        path.AddArc(x, y, r * 2, r * 2, 180, 90);
        path.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        path.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void PresentBitmap(Bitmap bitmap, Point screenLocation, byte globalAlpha)
    {
        if (IsDisposed || !IsHandleCreated) return;
        var screenDc = GetDC(0);
        var memDc = CreateCompatibleDC(screenDc);
        nint hBitmap = 0;
        nint oldBitmap = 0;
        try
        {
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);
            var size = new NativeSize(bitmap.Width, bitmap.Height);
            var srcPt = new NativePoint(0, 0);
            var topPos = new NativePoint(screenLocation.X, screenLocation.Y);
            var blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = globalAlpha,
                AlphaFormat = AcSrcAlpha
            };
            UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref srcPt, 0, ref blend, UlwAlpha);
        }
        finally
        {
            if (oldBitmap != 0) SelectObject(memDc, oldBitmap);
            if (hBitmap != 0) DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _frameTimer.Dispose();
            _titleLogo?.Dispose();
            _titleLogo = null;
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize(int cx, int cy)
    {
        public readonly int Cx = cx;
        public readonly int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        nint hwnd, nint hdcDst, ref NativePoint pptDst, ref NativeSize psize,
        nint hdcSrc, ref NativePoint pprSrc, int crKey, ref BlendFunction pblend, int dwFlags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint hCursor);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hDC, nint hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);
}
