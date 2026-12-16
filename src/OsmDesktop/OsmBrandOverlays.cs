using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace OsmDesktop;

internal static class OsmBrandRenderer
{
    private static readonly object CacheLock = new();
    private static Bitmap? _rawWordmark;
    private static Bitmap? _tintedWordmark;
    private static Color _tintedColor;

    public static void DrawFilmReel(Graphics g, float x, float y, float size, Color color, float angleDegrees)
    {
        if (size <= 1f) return;
        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var cx = x + size / 2f;
            var cy = y + size / 2f;
            g.TranslateTransform(cx, cy);
            if (Math.Abs(angleDegrees) > 0.01f)
                g.RotateTransform(angleDegrees);
            g.TranslateTransform(-size / 2f, -size / 2f);

            var s = size / 24f;
            using var path = new GraphicsPath(FillMode.Alternate);
            path.AddEllipse(1.5f * s, 1.5f * s, 21f * s, 21f * s);
            path.AddEllipse((12.0f - 2.05f) * s, (6.55f - 2.05f) * s, 4.1f * s, 4.1f * s);
            path.AddEllipse((17.18f - 2.05f) * s, (10.32f - 2.05f) * s, 4.1f * s, 4.1f * s);
            path.AddEllipse((15.20f - 2.05f) * s, (16.41f - 2.05f) * s, 4.1f * s, 4.1f * s);
            path.AddEllipse((8.80f - 2.05f) * s, (16.41f - 2.05f) * s, 4.1f * s, 4.1f * s);
            path.AddEllipse((6.82f - 2.05f) * s, (10.32f - 2.05f) * s, 4.1f * s, 4.1f * s);
            path.AddEllipse(10.85f * s, 10.85f * s, 2.3f * s, 2.3f * s);

            using var brush = new SolidBrush(color);
            g.FillPath(brush, path);
        }
        finally
        {
            g.Restore(state);
        }
    }

    public static void DrawFullBrandLockup(Graphics g, float x, float y, float height, Color accent, float reelAngleDegrees)
    {
        // Matches BrandLogo.vue full lockup: width = height * 2.5, aspect-ratio 8:3 wordmark + rotating reel at left.
        var totalWidth = height * 2.5f;
        var wordmarkH = totalWidth * 3f / 8f;
        var wordmarkY = y + (height - wordmarkH) / 2f;

        // Draw subtle dark shadow under the lockup for readability on bright scenes
        var shadowColor = Color.FromArgb(145, 0, 0, 0);
        var reelSize = totalWidth * 0.325f;
        var reelX = x + totalWidth * 0.0125f;
        var reelY = wordmarkY + wordmarkH * 0.054167f;

        DrawFilmReel(g, reelX + 1.2f, reelY + 1.5f, reelSize, shadowColor, reelAngleDegrees);
        DrawFilmReel(g, reelX, reelY, reelSize, accent, reelAngleDegrees);

        var wordmark = GetTintedWordmark(accent);
        if (wordmark != null)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;
            // Right portion beyond 34.375% matches BrandLogo.vue clip-path: inset(0 0 0 34.375%)
            var srcX = wordmark.Width * 0.34375f;
            var srcW = wordmark.Width - srcX;
            var dstX = x + totalWidth * 0.34375f;
            var dstW = totalWidth - totalWidth * 0.34375f;
            var srcRect = new RectangleF(srcX, 0, srcW, wordmark.Height);
            var dstRect = new RectangleF(dstX, wordmarkY, dstW, wordmarkH);
            g.DrawImage(wordmark, dstRect, srcRect, GraphicsUnit.Pixel);
        }
    }

    private static Bitmap? GetTintedWordmark(Color accent)
    {
        lock (CacheLock)
        {
            if (_rawWordmark == null)
            {
                try
                {
                    using var stream = typeof(OsmBrandRenderer).Assembly.GetManifestResourceStream("OsmDesktop.osm-wordmark.png");
                    if (stream == null) return null;
                    using var loaded = new Bitmap(stream);
                    _rawWordmark = new Bitmap(loaded.Width, loaded.Height, PixelFormat.Format32bppArgb);
                    using var g = Graphics.FromImage(_rawWordmark);
                    g.DrawImage(loaded, 0, 0, loaded.Width, loaded.Height);
                }
                catch
                {
                    return null;
                }
            }

            if (_tintedWordmark != null && _tintedColor == accent)
                return _tintedWordmark;

            _tintedWordmark?.Dispose();
            var tinted = new Bitmap(_rawWordmark.Width, _rawWordmark.Height, PixelFormat.Format32bppArgb);
            var rect = new Rectangle(0, 0, tinted.Width, tinted.Height);
            var srcData = _rawWordmark.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var dstData = tinted.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                var byteCount = Math.Abs(srcData.Stride) * tinted.Height;
                var buf = new byte[byteCount];
                Marshal.Copy(srcData.Scan0, buf, 0, byteCount);
                byte r = accent.R, gVal = accent.G, b = accent.B;
                for (var i = 0; i < byteCount; i += 4)
                {
                    var a = buf[i + 3];
                    if (a == 0) continue;
                    buf[i] = b;
                    buf[i + 1] = gVal;
                    buf[i + 2] = r;
                }
                Marshal.Copy(buf, 0, dstData.Scan0, byteCount);
            }
            finally
            {
                _rawWordmark.UnlockBits(srcData);
                tinted.UnlockBits(dstData);
            }

            _tintedWordmark = tinted;
            _tintedColor = accent;
            return _tintedWordmark;
        }
    }
}

internal abstract class LayeredOverlayForm : Form
{
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const int UlwAlpha = 0x02;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    protected void MoveLayeredWindow(Point screenLocation)
    {
        if (IsDisposed || !IsHandleCreated) return;
        SetWindowPos(Handle, 0, screenLocation.X, screenLocation.Y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    protected LayeredOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExTransparent | WsExNoActivate | WsExToolWindow;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected void PresentBitmap(Bitmap bitmap, Point screenLocation)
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
                SourceConstantAlpha = 255,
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

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hDC, nint hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);
}

internal sealed class BufferingOverlayForm : LayeredOverlayForm
{
    private readonly System.Windows.Forms.Timer _animTimer;
    private string _message = "";
    private Rectangle _anchorScreenBounds;
    private bool _compact;
    private int _lastWidth;
    private int _lastHeight;
    private float _angle;
    private long _lastStamp;

    public BufferingOverlayForm()
    {
        _animTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _animTimer.Tick += (_, _) => RenderFrame();
    }

    public void ShowLoading(Form owner, Rectangle videoScreenBounds, string message, bool compact)
    {
        _message = message;
        _anchorScreenBounds = videoScreenBounds;
        _compact = compact;
        var wasVisible = Visible;
        var wantTopMost = owner.TopMost;
        if (!wasVisible)
        {
            _lastStamp = Stopwatch.GetTimestamp();
            if (TopMost != wantTopMost) TopMost = wantTopMost;
            Show(owner);
        }
        if (!wasVisible || TopMost != wantTopMost || (IsHandleCreated && Win32WindowEffects.IsNativeTopMost(Handle) != wantTopMost))
            Win32WindowEffects.ApplyTopMost(this, wantTopMost);
        RenderFrame();
        if (!_animTimer.Enabled) _animTimer.Start();
    }

    public void Reposition(Rectangle videoScreenBounds, bool compact)
    {
        var compactChanged = compact != _compact;
        _anchorScreenBounds = videoScreenBounds;
        _compact = compact;
        if (!Visible) return;
        if (!compactChanged && _lastWidth > 0 && _lastHeight > 0)
        {
            var x = _anchorScreenBounds.Left + (_anchorScreenBounds.Width - _lastWidth) / 2;
            var y = _anchorScreenBounds.Top + (_anchorScreenBounds.Height - _lastHeight) / 2;
            MoveLayeredWindow(new Point(x, y));
            return;
        }
        RenderFrame();
    }

    public void HideLoading()
    {
        _animTimer.Stop();
        if (Visible) Hide();
    }

    private void RenderFrame()
    {
        if (!Visible || IsDisposed || _anchorScreenBounds.Width <= 0 || _anchorScreenBounds.Height <= 0) return;
        var now = Stopwatch.GetTimestamp();
        if (_lastStamp > 0)
        {
            var dt = Math.Clamp((float)(now - _lastStamp) / Stopwatch.Frequency, 0f, 0.2f);
            // Smooth 1 rev / 1.35s spin matching OSM Web .web-spinner
            _angle = (_angle + dt * (360f / 1.35f)) % 360f;
        }
        _lastStamp = now;

        var spinnerSize = _compact ? 28f : 42f;
        var fontSize = _compact ? 8.8f : 10f;
        var padX = _compact ? 16 : 22;
        var padY = _compact ? 11 : 15;
        var gap = _compact ? 7 : 10;

        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold);
        SizeF textSize;
        using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (var pg = Graphics.FromImage(probe))
            textSize = string.IsNullOrWhiteSpace(_message) ? SizeF.Empty : pg.MeasureString(_message, font);

        var width = Math.Max((int)Math.Ceiling(Math.Max(spinnerSize, textSize.Width)) + padX * 2, _compact ? 116 : 152);
        var height = (int)Math.Ceiling(spinnerSize + (textSize.Height > 0 ? gap + textSize.Height : 0)) + padY * 2;

        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            using (var bg = new SolidBrush(Color.FromArgb(182, 14, 18, 17)))
            using (var border = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
            using (var path = CreateRoundedRect(1, 1, width - 2, height - 2, 12))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);
            }

            var reelX = (width - spinnerSize) / 2f;
            var reelY = (float)padY;
            OsmBrandRenderer.DrawFilmReel(g, reelX, reelY, spinnerSize, PlayerTheme.Accent, _angle);

            if (!string.IsNullOrWhiteSpace(_message))
            {
                var tx = (width - textSize.Width) / 2f;
                var ty = reelY + spinnerSize + gap;
                using var shadow = new SolidBrush(Color.FromArgb(180, 0, 0, 0));
                using var fg = new SolidBrush(PlayerTheme.TextPrimary);
                g.DrawString(_message, font, shadow, tx + 1, ty + 1);
                g.DrawString(_message, font, fg, tx, ty);
            }
        }

        _lastWidth = width;
        _lastHeight = height;
        var x = _anchorScreenBounds.Left + (_anchorScreenBounds.Width - width) / 2;
        var y = _anchorScreenBounds.Top + (_anchorScreenBounds.Height - height) / 2;
        PresentBitmap(bmp, new Point(x, y));
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        path.AddArc(x, y, r * 2, r * 2, 180, 90);
        path.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        path.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class FullscreenHeaderOverlayForm : LayeredOverlayForm
{
    private const int HeaderHeight = 96;
    private readonly System.Windows.Forms.Timer _animTimer;
    private Rectangle _screenBounds;
    private bool _reelRunning;
    private float _reelAngle;
    private long _lastStamp;
    private string _lastClock = "";
    private Color _lastAccent;

    public FullscreenHeaderOverlayForm()
    {
        _animTimer = new System.Windows.Forms.Timer { Interval = 40 };
        _animTimer.Tick += (_, _) => OnTick();
    }

    public void ShowOnScreen(Form owner, Rectangle screenBounds, bool reelRunning)
    {
        _screenBounds = screenBounds;
        _reelRunning = reelRunning;
        var wasVisible = Visible;
        var wantTopMost = owner.TopMost;
        if (!wasVisible)
        {
            _lastStamp = Stopwatch.GetTimestamp();
            if (TopMost != wantTopMost) TopMost = wantTopMost;
            Show(owner);
        }
        if (!wasVisible || TopMost != wantTopMost || (IsHandleCreated && Win32WindowEffects.IsNativeTopMost(Handle) != wantTopMost))
            Win32WindowEffects.ApplyTopMost(this, wantTopMost);
        RenderFrame();
        if (!_animTimer.Enabled) _animTimer.Start();
    }

    public void UpdatePlaybackState(bool reelRunning)
    {
        _reelRunning = reelRunning;
        if (Visible)
        {
            var clock = DateTime.Now.ToString("HH:mm");
            if (clock != _lastClock || _lastAccent != PlayerTheme.Accent)
                RenderFrame();
        }
    }

    public void RefreshVisual()
    {
        if (Visible) RenderFrame();
    }

    public void HideOverlay()
    {
        _animTimer.Stop();
        if (Visible) Hide();
    }

    private void OnTick()
    {
        if (!Visible || IsDisposed) return;
        var now = Stopwatch.GetTimestamp();
        var clock = DateTime.Now.ToString("HH:mm");
        var needRender = clock != _lastClock || _lastAccent != PlayerTheme.Accent;

        if (_reelRunning && _lastStamp > 0)
        {
            var dt = Math.Clamp((float)(now - _lastStamp) / Stopwatch.Frequency, 0f, 0.25f);
            // Matches Player.vue: animation: spin 8s linear infinite
            _reelAngle = (_reelAngle + dt * 45f) % 360f;
            needRender = true;
        }
        _lastStamp = now;

        if (needRender) RenderFrame();
    }

    private void RenderFrame()
    {
        if (!Visible || IsDisposed || _screenBounds.Width <= 0) return;
        var w = _screenBounds.Width;
        var h = HeaderHeight;
        var clock = DateTime.Now.ToString("HH:mm");
        _lastClock = clock;
        _lastAccent = PlayerTheme.Accent;

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            // Soft top gradient scrim matching .web-player-overlay header
            using (var grad = new LinearGradientBrush(
                new Point(0, 0),
                new Point(0, h),
                Color.FromArgb(175, 0, 0, 0),
                Color.FromArgb(0, 0, 0, 0)))
            {
                g.FillRectangle(grad, 0, 0, w, h);
            }

            // Top-left: full OSM brand lockup (size=48 matching BrandLogo full :size="48")
            OsmBrandRenderer.DrawFullBrandLockup(g, 28f, 20f, 48f, PlayerTheme.Accent, _reelAngle);

            // Top-right: wall clock HH:mm matching .web-player-heading time
            using var clockFont = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            var textSize = g.MeasureString(clock, clockFont);
            var cx = w - textSize.Width - 30f;
            var cy = 20f + (48f - textSize.Height) / 2f;
            using var shadow = new SolidBrush(Color.FromArgb(215, 0, 0, 0));
            using var fg = new SolidBrush(Color.FromArgb(245, 248, 247));
            g.DrawString(clock, clockFont, shadow, cx + 1.5f, cy + 1.5f);
            g.DrawString(clock, clockFont, fg, cx, cy);
        }

        PresentBitmap(bmp, new Point(_screenBounds.Left, _screenBounds.Top));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animTimer.Dispose();
        base.Dispose(disposing);
    }
}
