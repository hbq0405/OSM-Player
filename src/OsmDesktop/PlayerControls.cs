using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;

namespace OsmDesktop;

internal static class Win32WindowEffects
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;

    private const int GwlExStyle = -20;
    private const long WsExTopMost = 0x00000008;

    private static readonly nint HwndTopMost = new(-1);
    private static readonly nint HwndNoTopMost = new(-2);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;

    public static bool IsNativeTopMost(nint hwnd)
    {
        if (hwnd == 0) return false;
        var exStyle = nint.Size == 8 ? GetWindowLongPtrW(hwnd, GwlExStyle) : new nint(GetWindowLongW(hwnd, GwlExStyle));
        return (exStyle.ToInt64() & WsExTopMost) != 0;
    }

    public static void ApplyTopMost(Form form, bool topMost)
    {
        if (form.IsDisposed) return;
        if (form.TopMost != topMost)
            form.TopMost = topMost;
        if (!form.IsHandleCreated) return;

        var hwnd = form.Handle;
        // WinForms forms with ShowInTaskbar=false are owned by a hidden non-topmost ParkingWindow/OwnerWindow.
        // Without SWP_NOOWNERZORDER, SetWindowPos(HWND_TOPMOST) from a background process can return true
        // while silently failing to set WS_EX_TOPMOST (causing fake topmost after Windows startup).
        const uint flags = SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
        SetWindowPos(hwnd, topMost ? HwndTopMost : HwndNoTopMost, 0, 0, 0, 0, flags);
        if (topMost && !IsNativeTopMost(hwnd))
        {
            SetWindowPos(hwnd, HwndNoTopMost, 0, 0, 0, 0, flags);
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, flags);
        }
    }

    public static void SetRoundedCorners(nint hwnd, bool rounded)
    {
        try
        {
            var pref = rounded ? DwmwcpRound : DwmwcpDoNotRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
            var border = rounded ? 0x003A3D34 : 0xFFFFFFFE;
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }
        catch { }
    }

    public static void ApplyTrueFullscreen(nint hwnd, Rectangle screenBounds)
    {
        SetRoundedCorners(hwnd, false);
        SetWindowPos(hwnd, HwndTopMost, screenBounds.X, screenBounds.Y, screenBounds.Width, screenBounds.Height,
            SwpFrameChanged | SwpShowWindow | SwpNoOwnerZOrder);
        SetForegroundWindow(hwnd);
    }

    public static void ApplyFloatingBounds(nint hwnd, Rectangle bounds, bool topMost, bool activate = false)
    {
        SetRoundedCorners(hwnd, true);
        var flags = SwpFrameChanged | SwpShowWindow | SwpNoOwnerZOrder | (activate ? 0u : SwpNoActivate);
        SetWindowPos(hwnd, topMost ? HwndTopMost : HwndNoTopMost, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref uint attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLongW(nint hWnd, int nIndex);
}

internal static class PlayerTheme
{
    public static readonly Color Surface = Color.FromArgb(23, 27, 26);
    public static readonly Color SurfaceElevated = Color.FromArgb(30, 35, 34);
    public static readonly Color Hover = Color.FromArgb(46, 55, 52);
    public static readonly Color Border = Color.FromArgb(50, 60, 56);
    public static readonly Color IntroRegion = Color.FromArgb(215, 242, 193, 78);
    public static readonly Color CommercialRegion = Color.FromArgb(215, 255, 123, 84);
    public static readonly Color PreviewRegion = Color.FromArgb(215, 168, 124, 255);
    public static readonly Color CreditsRegion = Color.FromArgb(215, 118, 169, 250);
    public static readonly Color TextPrimary = Color.FromArgb(242, 245, 244);
    public static readonly Color TextMuted = Color.FromArgb(164, 176, 172);

    public static Color Accent { get; private set; } = Color.FromArgb(8, 127, 112);

    public static bool SetAccentHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var clean = hex.Trim().TrimStart('#');
        if (clean.Length == 3)
            clean = $"{clean[0]}{clean[0]}{clean[1]}{clean[1]}{clean[2]}{clean[2]}";
        if (clean.Length != 6) return false;
        if (!int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return false;
        var next = Color.FromArgb((rgb >> 16) & 0xff, (rgb >> 8) & 0xff, rgb & 0xff);
        if (next == Accent) return false;
        Accent = next;
        return true;
    }

    public static ContextMenuStrip CreateDarkMenu() => new()
    {
        BackColor = SurfaceElevated,
        ForeColor = TextPrimary,
        ShowImageMargin = true,
        Renderer = new DarkMenuRenderer(),
        Font = new Font("Segoe UI", 9f)
    };

    public static Button MakeButton(string text, string tooltip, int width = 32, int height = 30, float fontSize = 10f, bool bold = false, string fontName = "Segoe UI Symbol")
    {
        var button = new Button
        {
            Text = text,
            Width = width,
            Height = height,
            AutoSize = width <= 0,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = TextPrimary,
            Font = new Font(fontName, fontSize, bold ? FontStyle.Bold : FontStyle.Regular),
            Margin = new Padding(1, 0, 1, 0),
            Padding = width <= 0 ? new Padding(6, 0, 6, 0) : Padding.Empty,
            TabStop = false,
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Hover;
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(62, 74, 70);
        if (!string.IsNullOrEmpty(tooltip))
            new ToolTip().SetToolTip(button, tooltip);
        return button;
    }

    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? TextPrimary : TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = TextMuted;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using var pen = new Pen(Accent, 2f);
            e.Graphics.DrawLines(pen, new[]
            {
                new Point(r.Left + 3, r.Top + r.Height / 2),
                new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4),
                new Point(r.Right - 3, r.Top + 4)
            });
        }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => SurfaceElevated;
        public override Color ImageMarginGradientBegin => SurfaceElevated;
        public override Color ImageMarginGradientMiddle => SurfaceElevated;
        public override Color ImageMarginGradientEnd => SurfaceElevated;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
    }
}

internal sealed class MediaScrubberControl : Control
{
    private double _position;
    private double _duration;
    private bool _dragging;
    private bool _hovering;
    private int _hoverX;
    private IReadOnlyList<ChapterRegion> _chapters = Array.Empty<ChapterRegion>();
    private readonly ToolTip _tooltip = new() { InitialDelay = 50, ReshowDelay = 50 };
    private string _lastTip = "";

    public bool ShowChapterLabels { get; set; }
    public event Action<double>? SeekRequested;

    public MediaScrubberControl()
    {
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        BackColor = PlayerTheme.Surface;
        Height = 16;
    }

    public void SetChapters(IReadOnlyList<ChapterRegion>? chapters)
    {
        _chapters = chapters ?? Array.Empty<ChapterRegion>();
        Invalidate();
    }

    public void SetProgress(double position, double duration)
    {
        if (_dragging) return;
        _position = position;
        _duration = duration;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovering = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovering = false;
        _lastTip = "";
        _tooltip.Hide(this);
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
        _hoverX = e.X;
        if (_dragging) UpdateFromX(e.X, commit: false);
        else if (_hovering)
        {
            UpdateHoverTooltip(e.X);
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_dragging) return;
        _dragging = false;
        UpdateFromX(e.X, commit: true);
    }

    private void UpdateHoverTooltip(int x)
    {
        if (_duration <= 0 || Width <= 0) return;
        var at = Math.Clamp((double)x / Width, 0, 1) * _duration;
        var chap = _chapters.FirstOrDefault(c => at >= c.Start && at <= c.End);
        var tip = chap != null && !string.IsNullOrEmpty(chap.Label)
            ? $"{chap.Label} · {PlayerTheme.FormatTime(at)}"
            : PlayerTheme.FormatTime(at);
        if (tip != _lastTip)
        {
            _lastTip = tip;
            _tooltip.Show(tip, this, Math.Clamp(x - 24, 0, Math.Max(0, Width - 60)), -22, 1600);
        }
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
        var trackH = _hovering || _dragging ? 5 : 4;
        var trackY = ShowChapterLabels ? Height - trackH - 5 : (Height - trackH) / 2;

        using var bg = new SolidBrush(Color.FromArgb(64, 255, 255, 255));
        FillRoundedRect(e.Graphics, bg, 0, trackY, Width, trackH, trackH / 2f);

        if (_duration <= 0 || Width <= 0) return;

        // Draw intro / credits highlight regions & marker labels
        using var tagFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        foreach (var chapter in _chapters)
        {
            if (chapter.End <= chapter.Start || chapter.Start >= _duration) continue;
            var startRatio = Math.Clamp(chapter.Start / _duration, 0, 1);
            var endRatio = Math.Clamp(chapter.End / _duration, 0, 1);
            var rx = (float)(Width * startRatio);
            var rw = Math.Max(3f, (float)(Width * (endRatio - startRatio)));
            var isIntro = chapter.Type.Equals("intro", StringComparison.OrdinalIgnoreCase);
            var isCommercial = chapter.Type.Equals("commercial", StringComparison.OrdinalIgnoreCase);
            var isPreview = chapter.Type.Equals("preview", StringComparison.OrdinalIgnoreCase);
            var color = isIntro
                ? PlayerTheme.IntroRegion
                : (isCommercial
                    ? PlayerTheme.CommercialRegion
                    : (isPreview ? PlayerTheme.PreviewRegion : PlayerTheme.CreditsRegion));

            using var regionBrush = new SolidBrush(color);
            FillRoundedRect(e.Graphics, regionBrush, rx, trackY, rw, trackH, trackH / 2f);

            if (ShowChapterLabels && !string.IsNullOrEmpty(chapter.Label))
            {
                var labelText = chapter.Label;
                var size = e.Graphics.MeasureString(labelText, tagFont);
                var pillW = size.Width + 8;
                var pillH = size.Height + 1;
                var px = Math.Clamp(rx, 0, Math.Max(0, Width - pillW));
                var py = Math.Max(0, trackY - pillH - 3);
                using var pillBg = new SolidBrush(Color.FromArgb(215, 24, 29, 28));
                using var pillPen = new Pen(color, 1f);
                using var textBrush = new SolidBrush(color);
                FillRoundedRect(e.Graphics, pillBg, px, py, pillW, pillH, 4f);
                e.Graphics.DrawString(labelText, tagFont, textBrush, px + 4, py + 0.5f);
            }
        }

        if (_hovering && !_dragging)
        {
            var hx = Math.Clamp(_hoverX, 0, Width);
            using var hoverBrush = new SolidBrush(Color.FromArgb(55, 255, 255, 255));
            FillRoundedRect(e.Graphics, hoverBrush, 0, trackY, hx, trackH, trackH / 2f);
        }

        var ratio = Math.Clamp(_position / _duration, 0, 1);
        var fillW = (int)Math.Round(Width * ratio);
        using var fg = new SolidBrush(PlayerTheme.Accent);
        if (fillW > 0)
            FillRoundedRect(e.Graphics, fg, 0, trackY, fillW, trackH, trackH / 2f);

        if (_hovering || _dragging || Height >= 16)
        {
            var d = _hovering || _dragging ? 12 : 9;
            var tx = Math.Clamp(fillW - d / 2, 0, Math.Max(0, Width - d));
            var ty = trackY + trackH / 2 - d / 2;
            e.Graphics.FillEllipse(fg, tx, ty, d, d);
        }
    }

    private static void FillRoundedRect(Graphics g, Brush brush, float x, float y, float w, float h, float r)
    {
        if (w <= 0 || h <= 0) return;
        r = Math.Min(r, Math.Min(w, h) / 2f);
        using var path = new GraphicsPath();
        path.AddArc(x, y, r * 2, r * 2, 180, 90);
        path.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        path.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        g.FillPath(brush, path);
    }
}

internal sealed class VolumeSliderControl : Control
{
    private double _volume = 100;
    private bool _dragging;

    public event Action<double>? VolumeChanged;

    public VolumeSliderControl()
    {
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        BackColor = PlayerTheme.Surface;
        Width = 76;
        Height = 28;
    }

    public void SetVolume(double volume)
    {
        if (_dragging) return;
        _volume = Math.Clamp(volume, 0, 150);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _dragging = true;
        UpdateFromX(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) UpdateFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragging = false;
    }

    private void UpdateFromX(int x)
    {
        if (Width <= 0) return;
        var ratio = Math.Clamp((double)x / Width, 0, 1);
        _volume = Math.Round(ratio * 100);
        Invalidate();
        VolumeChanged?.Invoke(_volume);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var y = Height / 2 - 2;
        using var bg = new SolidBrush(Color.FromArgb(65, 255, 255, 255));
        e.Graphics.FillRectangle(bg, 0, y, Width, 4);
        var ratio = Math.Clamp(_volume / 100.0, 0, 1);
        var fill = (int)Math.Round(Width * ratio);
        using var fg = new SolidBrush(PlayerTheme.Accent);
        e.Graphics.FillRectangle(fg, 0, y, fill, 4);
        var tx = Math.Clamp(fill - 5, 0, Math.Max(0, Width - 10));
        e.Graphics.FillEllipse(fg, tx, y - 3, 10, 10);
    }
}
