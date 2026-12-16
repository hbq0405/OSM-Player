using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;
using D2DAlphaMode = Vortice.DCommon.AlphaMode;
using D2DBitmapInterpolationMode = Vortice.Direct2D1.BitmapInterpolationMode;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using D2DTextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using DWriteFactoryType = Vortice.DirectWrite.FactoryType;
using FontStyle = Vortice.DirectWrite.FontStyle;
using PixelFormat = Vortice.DCommon.PixelFormat;

namespace OsmDesktop;

internal sealed record DanmakuCue(double Time, int Mode, int Color, string Text);

/// <summary>
/// Hardware-accelerated Direct3D11 + Direct2D 1.1 + DirectWrite + DirectComposition transparent click-through
/// danmaku overlay window — modeled on the TV client's independent VSync layer + glyph bitmap cache.
/// Completely decoupled from libmpv's 23.976fps video frame cadence: composites at native 60/120/144/240Hz VSync.
/// </summary>
internal sealed class DanmakuOverlayForm : Form
{
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExNoRedirectionBitmap = 0x00200000;
    private const int WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly nint HwndTop = 0;

    private const double BaseLifeMs = 8500.0;
    private const int MaxSpriteCacheCount = 280;

    private readonly AppSettings _settings;
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly object _dataLock = new();

    private volatile MpvPlayer? _mpv;
    private volatile bool _active;
    private volatile bool _disposed;
    private volatile bool _cuesDirty;
    private volatile bool _styleDirty = true;
    private volatile bool _clearRequested;
    private volatile int _targetWidth = 1;
    private volatile int _targetHeight = 1;
    private volatile int _accentArgb = unchecked((int)0xFFE50914);
    private volatile string _backend = "idle";
    private double _renderedFps;

    public string Backend => _backend;
    public double RenderedFps => Volatile.Read(ref _renderedFps);

    private IReadOnlyList<DanmakuCue> _rawCues = Array.Empty<DanmakuCue>();
    private Rectangle _hostBounds;
    private Thread? _renderThread;
    private CancellationTokenSource? _renderCts;
    private nint _renderHwnd;

    public DanmakuOverlayForm(AppSettings settings)
    {
        _settings = settings;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = System.Drawing.Color.Black;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExNoRedirectionBitmap | WsExTransparent | WsExNoActivate | WsExToolWindow;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest)
        {
            m.Result = HtTransparent;
            return;
        }
        base.WndProc(ref m);
    }

    public void SetMpv(MpvPlayer? mpv)
    {
        _mpv = mpv;
        _wakeEvent.Set();
    }

    public void SetAccentColor(System.Drawing.Color color)
    {
        var argb = color.ToArgb();
        if (_accentArgb == argb) return;
        _accentArgb = argb;
        _styleDirty = true;
        _wakeEvent.Set();
    }

    public void SetCues(IReadOnlyList<DanmakuCue> cues)
    {
        lock (_dataLock)
            _rawCues = cues;
        _cuesDirty = true;
        _wakeEvent.Set();
    }

    public void InvalidateStyle()
    {
        _styleDirty = true;
        _wakeEvent.Set();
    }

    public void ClearCues()
    {
        lock (_dataLock)
            _rawCues = Array.Empty<DanmakuCue>();
        _cuesDirty = true;
        _clearRequested = true;
        _wakeEvent.Set();
    }

    public void SyncToHost(Form owner, Rectangle videoScreenBounds, Form? aboveForm)
    {
        if (_disposed || IsDisposed) return;
        if (videoScreenBounds.Width < 16 || videoScreenBounds.Height < 16 || !owner.Visible || owner.WindowState == FormWindowState.Minimized)
        {
            HideOverlay();
            return;
        }

        var wasVisible = Visible;
        var sizeChanged = videoScreenBounds.Width != _hostBounds.Width || videoScreenBounds.Height != _hostBounds.Height;
        var posChanged = videoScreenBounds.X != _hostBounds.X || videoScreenBounds.Y != _hostBounds.Y;
        var wantTopMost = owner.TopMost;
        var topMostChanged = TopMost != wantTopMost || (IsHandleCreated && Win32WindowEffects.IsNativeTopMost(Handle) != wantTopMost);

        _hostBounds = videoScreenBounds;
        _targetWidth = videoScreenBounds.Width;
        _targetHeight = videoScreenBounds.Height;

        if (!wasVisible)
        {
            Bounds = videoScreenBounds;
            if (TopMost != wantTopMost) TopMost = wantTopMost;
            Show(owner);
        }

        if (!wasVisible || topMostChanged)
            Win32WindowEffects.ApplyTopMost(this, wantTopMost);

        if (wasVisible && !sizeChanged && !topMostChanged)
        {
            if (posChanged && IsHandleCreated)
            {
                SetWindowPos(
                    Handle,
                    0,
                    videoScreenBounds.X,
                    videoScreenBounds.Y,
                    0,
                    0,
                    SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
            if (!_active)
            {
                _active = true;
                EnsureRenderThreadStarted();
                _wakeEvent.Set();
            }
            return;
        }

        // Keep strictly above PlayerForm (video) and strictly below CinemaOverlayForm / HUD.
        // Only insert after aboveForm if both windows share the same Z-band (avoids promoting unpinned danmaku to TopMost).
        var sameBandAbove = aboveForm != null && !aboveForm.IsDisposed && aboveForm.Visible &&
                            aboveForm.IsHandleCreated && aboveForm.TopMost == TopMost;
        var insertAfter = sameBandAbove ? aboveForm!.Handle : HwndTop;
        var flags = SwpNoActivate | SwpShowWindow | SwpNoOwnerZOrder;
        if (aboveForm != null && !aboveForm.IsDisposed && aboveForm.Visible && aboveForm.TopMost && !TopMost)
            flags |= SwpNoZOrder;

        SetWindowPos(
            Handle,
            insertAfter,
            videoScreenBounds.X,
            videoScreenBounds.Y,
            videoScreenBounds.Width,
            videoScreenBounds.Height,
            flags);

        _active = true;
        EnsureRenderThreadStarted();
        _wakeEvent.Set();
    }

    public void HideOverlay()
    {
        _active = false;
        _clearRequested = true;
        _wakeEvent.Set();
        if (!IsDisposed && Visible)
            Hide();
    }

    private void EnsureRenderThreadStarted()
    {
        if (_renderThread != null && _renderThread.IsAlive) return;
        if (!IsHandleCreated) CreateHandle();
        _renderHwnd = Handle;

        var cts = new CancellationTokenSource();
        _renderCts = cts;
        _renderThread = new Thread(() => RenderLoop(cts.Token))
        {
            Name = "OSM-danmaku-gpu",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _renderThread.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _active = false;
            var cts = _renderCts;
            _renderCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                _wakeEvent.Set();
                try { _renderThread?.Join(600); } catch { }
                try { cts.Dispose(); } catch { }
            }
            _renderThread = null;
            _wakeEvent.Dispose();
        }
        base.Dispose(disposing);
    }

    private void RenderLoop(CancellationToken ct)
    {
        GpuState? gpu = null;
        var spriteCache = new SpriteLruCache(MaxSpriteCacheCount);
        PlacedEntry[] entries = Array.Empty<PlacedEntry>();
        double lifeMs = BaseLifeMs;
        float currentFontPx = 0;
        float currentLineHeight = 0;
        float currentTopPad = 0;
        float currentPad = 4f;
        bool hasDrawnNonEmpty = false;

        bool hasClock = false;
        double smoothMs = 0;
        long lastFrameTicks = Stopwatch.GetTimestamp();
        long fpsWindowTicks = lastFrameTicks;
        int fpsFrameCount = 0;
        double lastRenderedMs = -1;
        var tickFreqMs = Stopwatch.Frequency / 1000.0;
        int boundW = 0, boundH = 0;

        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                if (!_active || !_settings.DanmakuEnabled || _mpv == null)
                {
                    if (gpu != null && (hasDrawnNonEmpty || _clearRequested))
                    {
                        _clearRequested = false;
                        if (ClearFrame(gpu))
                            hasDrawnNonEmpty = false;
                    }
                    hasClock = false;
                    _wakeEvent.WaitOne(50);
                    lastFrameTicks = Stopwatch.GetTimestamp();
                    continue;
                }

                var wantW = Math.Max(16, _targetWidth);
                var wantH = Math.Max(16, _targetHeight);

                if (gpu == null)
                {
                    gpu = TryCreateGpuState(_renderHwnd, wantW, wantH, out var backendName);
                    if (gpu == null)
                    {
                        _backend = "unavailable";
                        _wakeEvent.WaitOne(250);
                        continue;
                    }
                    _backend = backendName;
                    boundW = wantW;
                    boundH = wantH;
                    _styleDirty = true;
                    _cuesDirty = true;
                }
                else if (wantW != boundW || wantH != boundH)
                {
                    if (!TryResizeSwapChain(gpu, wantW, wantH))
                    {
                        spriteCache.Clear();
                        gpu.Dispose();
                        gpu = null;
                        continue;
                    }
                    boundW = wantW;
                    boundH = wantH;
                    _styleDirty = true;
                    _cuesDirty = true;
                }

                if (_styleDirty)
                {
                    _styleDirty = false;
                    var scale = Math.Clamp(boundH / 720f, 0.55f, 3.0f);
                    var nextFontPx = Math.Clamp(_settings.DanmakuFontSize, 16, 48) * scale;
                    if (Math.Abs(nextFontPx - currentFontPx) > 0.25f || gpu.TextFormat == null)
                    {
                        currentFontPx = nextFontPx;
                        currentPad = Math.Max(3f, MathF.Ceiling(currentFontPx * 0.14f));
                        currentLineHeight = MathF.Ceiling(currentFontPx * 1.32f);
                        currentTopPad = Math.Max(10f, MathF.Round(boundH * 0.02f));
                        gpu.RebuildTextFormat(currentFontPx);
                        spriteCache.Clear();
                    }
                    _cuesDirty = true;
                    lastRenderedMs = -1;
                }

                if (_cuesDirty)
                {
                    _cuesDirty = false;
                    IReadOnlyList<DanmakuCue> snapshot;
                    lock (_dataLock)
                        snapshot = _rawCues;

                    var speedMul = Math.Clamp(_settings.DanmakuSpeed, 0.5, 2.0);
                    lifeMs = BaseLifeMs / speedMul;
                    entries = BuildLayout(
                        gpu,
                        snapshot,
                        boundW,
                        boundH,
                        currentLineHeight,
                        currentTopPad,
                        currentFontPx,
                        lifeMs);
                    lastRenderedMs = -1;
                }

                if (entries.Length == 0)
                {
                    if (hasDrawnNonEmpty || _clearRequested)
                    {
                        _clearRequested = false;
                        if (ClearFrame(gpu))
                            hasDrawnNonEmpty = false;
                    }
                    hasClock = false;
                    _wakeEvent.WaitOne(40);
                    lastFrameTicks = Stopwatch.GetTimestamp();
                    continue;
                }

                var mpv = _mpv;
                if (mpv == null) continue;

                var nowTicks = Stopwatch.GetTimestamp();
                var (anchorSec, anchorTicks) = mpv.GetClockAnchor();
                var speed = Math.Clamp(mpv.Speed, 0.25, 4.0);
                var pausedOrStalled = mpv.Paused || mpv.Buffering || mpv.Seeking || !mpv.FileIsLoaded;

                if (pausedOrStalled)
                {
                    smoothMs = Math.Max(0, anchorSec * 1000.0);
                    hasClock = true;
                    lastFrameTicks = nowTicks;

                    if (Math.Abs(smoothMs - lastRenderedMs) < 0.5)
                    {
                        _wakeEvent.WaitOne(32);
                        continue;
                    }
                }
                else
                {
                    var targetMs = anchorTicks > 0
                        ? Math.Max(0, anchorSec * 1000.0 + ((nowTicks - anchorTicks) / tickFreqMs) * speed)
                        : Math.Max(0, mpv.CurrentTime * 1000.0);

                    if (!hasClock)
                    {
                        smoothMs = targetMs;
                        hasClock = true;
                    }
                    else
                    {
                        var dtMs = Math.Clamp((nowTicks - lastFrameTicks) / tickFreqMs, 0.0, 100.0) * speed;
                        smoothMs += dtMs;

                        // Phase-locked loop: snap immediately on seek/jump (>220ms), gently pull small drift (10%).
                        var driftMs = targetMs - smoothMs;
                        if (Math.Abs(driftMs) > 220.0)
                            smoothMs = targetMs;
                        else
                            smoothMs += driftMs * 0.10;
                    }
                    lastFrameTicks = nowTicks;
                }

                var opacity = Math.Clamp(_settings.DanmakuOpacity / 100f, 0.15f, 1f);
                var useThemeColor = _settings.DanmakuThemeColor;
                var themeArgb = _accentArgb;

                var drawn = RenderFrame(
                    gpu,
                    spriteCache,
                    entries,
                    smoothMs,
                    lifeMs,
                    boundW,
                    currentPad,
                    opacity,
                    useThemeColor,
                    themeArgb,
                    out var deviceLost);

                if (deviceLost)
                {
                    spriteCache.Clear();
                    gpu.Dispose();
                    gpu = null;
                    hasClock = false;
                    Thread.Sleep(60);
                    continue;
                }

                hasDrawnNonEmpty = drawn;
                lastRenderedMs = smoothMs;

                fpsFrameCount++;
                var afterPresentTicks = Stopwatch.GetTimestamp();
                var fpsElapsedSec = (afterPresentTicks - fpsWindowTicks) / (double)Stopwatch.Frequency;
                if (fpsElapsedSec >= 0.5)
                {
                    Volatile.Write(ref _renderedFps, Math.Round(fpsFrameCount / fpsElapsedSec, 1));
                    fpsFrameCount = 0;
                    fpsWindowTicks = afterPresentTicks;
                }

                if (!drawn && pausedOrStalled)
                    _wakeEvent.WaitOne(40);
            }
        }
        finally
        {
            spriteCache.Clear();
            gpu?.Dispose();
        }
    }

    private static bool ClearFrame(GpuState gpu)
    {
        try
        {
            gpu.D2DContext.BeginDraw();
            gpu.D2DContext.Clear(new Color4(0f, 0f, 0f, 0f));
            var hr = gpu.D2DContext.EndDraw();
            if (hr.Failure) return false;
            gpu.SwapChain.Present(1, PresentFlags.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool RenderFrame(
        GpuState gpu,
        SpriteLruCache cache,
        PlacedEntry[] entries,
        double nowMs,
        double lifeMs,
        int screenWidth,
        float pad,
        float opacity,
        bool useThemeColor,
        int themeArgb,
        out bool deviceLost)
    {
        deviceLost = false;
        var visibleCount = 0;

        try
        {
            var ctx = gpu.D2DContext;
            var startIdx = LowerBoundByStart(entries, nowMs - lifeMs);

            // Pass 1: Pre-render any uncached visible danmaku sprites onto standalone GPU ID2D1Bitmap1 textures
            // (must happen outside the backbuffer BeginDraw/EndDraw since ctx.Target switches per sprite).
            var prepared = new List<(CachedSprite Sprite, float X, float Y)>(32);
            for (var i = startIdx; i < entries.Length; i++)
            {
                var e = entries[i];
                if (e.Start > nowMs) break;
                var elapsed = nowMs - e.Start;
                if (elapsed < 0 || elapsed >= lifeMs) continue;

                var x = e.ComputeX(nowMs, screenWidth, lifeMs);
                if (x + e.Width < -16f || x > screenWidth + 16f) continue;

                var colorArgb = useThemeColor ? themeArgb : e.ColorArgb;
                var sprite = cache.GetOrCreate(gpu, e.Text, colorArgb, e.Width, e.Height, pad);
                if (sprite == null) continue;
                prepared.Add((sprite, x, e.Y));
            }

            // Pass 2: Composite all visible GPU sprites onto the DirectComposition swapchain backbuffer.
            ctx.Target = gpu.TargetBitmap;
            ctx.BeginDraw();
            ctx.Clear(new Color4(0f, 0f, 0f, 0f));

            foreach (var item in prepared)
            {
                var left = item.X - pad;
                var top = item.Y - pad;
                var dest = new Rect(left, top, item.Sprite.PixelWidth, item.Sprite.PixelHeight);
                ctx.DrawBitmap(item.Sprite.Bitmap, dest, opacity, D2DBitmapInterpolationMode.Linear, null);
                visibleCount++;
            }

            var hr = ctx.EndDraw();
            if (hr.Failure)
            {
                if (hr.Code == Vortice.Direct2D1.ResultCode.RecreateTarget.Code)
                    deviceLost = true;
                return false;
            }

            // Hardware DXGI VSync lock: paces exactly 1:1 with the monitor's 60/90/120/144/240Hz refresh!
            var presentHr = gpu.SwapChain.Present(1, PresentFlags.None);
            if (presentHr.Code == 0x087A0001) // DXGI_STATUS_OCCLUDED
            {
                Thread.Sleep(16);
                return visibleCount > 0;
            }
            if (presentHr.Failure &&
                (presentHr.Code == Vortice.DXGI.ResultCode.DeviceRemoved.Code ||
                 presentHr.Code == Vortice.DXGI.ResultCode.DeviceReset.Code))
            {
                deviceLost = true;
                return false;
            }

            return visibleCount > 0;
        }
        catch
        {
            deviceLost = true;
            return false;
        }
    }

    private PlacedEntry[] BuildLayout(
        GpuState gpu,
        IReadOnlyList<DanmakuCue> cues,
        int screenWidth,
        int screenHeight,
        float lineHeight,
        float topPad,
        float fontPx,
        double lifeMs)
    {
        if (cues.Count == 0 || gpu.TextFormat == null) return Array.Empty<PlacedEntry>();

        var rows = Math.Clamp(_settings.DanmakuRows, 2, 16);
        var density = Math.Clamp(_settings.DanmakuDensity, 10, 100);
        var maxByArea = Math.Max(1, (int)((screenHeight * 0.78f - topPad) / Math.Max(1f, lineHeight)));
        var lanes = Math.Max(1, Math.Min(rows, maxByArea));
        var spacing = Math.Clamp(900.0 / lanes, 60.0, 220.0);
        var gap = Math.Max(18f, fontPx * 0.85f);

        var previous = new PlacedEntry?[lanes];
        var placedList = new List<PlacedEntry>(Math.Min(cues.Count, 2048));
        var widthCache = new Dictionary<string, (float W, float H)>(256);
        var last = -1000.0;
        var nextLane = 0;

        foreach (var cue in cues)
        {
            if (density < 100)
            {
                var h = StableHash(cue.Text, (int)cue.Time, cue.Mode, cue.Color);
                if (Math.Abs(h) % 100 >= density) continue;
            }

            if (!widthCache.TryGetValue(cue.Text, out var measured))
            {
                measured = MeasureText(gpu, cue.Text, fontPx);
                widthCache[cue.Text] = measured;
            }

            var width = measured.W;
            var height = measured.H;
            var desired = Math.Max(cue.Time, last + spacing);
            var best = double.MaxValue;
            var chosen = 0;

            for (var offset = 0; offset < lanes; offset++)
            {
                var lane = (nextLane + offset) % lanes;
                var old = previous[lane];
                var start = desired;
                if (old != null)
                {
                    if ((cue.Mode == 1 || cue.Mode == 6) && old.Mode == cue.Mode)
                    {
                        var priorSpeed = (screenWidth + old.Width) / lifeMs;
                        var newSpeed = (screenWidth + width) / lifeMs;
                        var clear = old.Start + Math.Ceiling((old.Width + gap) / priorSpeed);
                        var catchUp = old.Start + lifeMs - Math.Floor((screenWidth - gap) / newSpeed);
                        start = Math.Max(start, Math.Max(clear, catchUp));
                    }
                    else
                    {
                        start = Math.Max(start, old.Start + lifeMs);
                    }
                }
                if (start < best)
                {
                    best = start;
                    chosen = lane;
                }
            }

            if (best - cue.Time > 1500.0) continue;

            float y;
            if (cue.Mode == 4)
                y = Math.Max(topPad, screenHeight - topPad - (chosen + 1) * lineHeight - 64f);
            else
                y = topPad + chosen * lineHeight;

            var colorArgb = unchecked((int)(0xFF000000u | ((uint)cue.Color & 0x00FFFFFFu)));
            var entry = new PlacedEntry(cue.Mode, best, width, height, y, colorArgb, cue.Text);
            placedList.Add(entry);
            previous[chosen] = entry;
            last = best;
            nextLane = (chosen + 1) % lanes;
        }

        placedList.Sort((a, b) => a.Start.CompareTo(b.Start));
        return placedList.ToArray();
    }

    private static (float W, float H) MeasureText(GpuState gpu, string text, float fontPx)
    {
        try
        {
            using var layout = gpu.DWriteFactory.CreateTextLayout(text, gpu.TextFormat!, 8192f, fontPx * 2f);
            var m = layout.Metrics;
            return (Math.Max(fontPx * 0.6f, MathF.Ceiling(m.WidthIncludingTrailingWhitespace)),
                    Math.Max(fontPx, MathF.Ceiling(m.Height)));
        }
        catch
        {
            return (Math.Max(fontPx, text.Length * fontPx * 0.9f), MathF.Ceiling(fontPx * 1.25f));
        }
    }

    private static int LowerBoundByStart(PlacedEntry[] entries, double minStart)
    {
        var lo = 0;
        var hi = entries.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (entries[mid].Start < minStart)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private static int StableHash(string text, int time, int mode, int color)
    {
        unchecked
        {
            var h = HashCode.Combine(time, mode, color);
            foreach (var ch in text) h = h * 31 + ch;
            h ^= h >>> 16;
            h *= 0x45d9f3b;
            h ^= h >>> 16;
            return h;
        }
    }

    private static GpuState? TryCreateGpuState(nint hwnd, int width, int height, out string backendName)
    {
        backendName = "unavailable";
        ID3D11Device? d3dDevice = null;
        IDXGIDevice? dxgiDevice = null;
        IDXGIAdapter? dxgiAdapter = null;
        IDXGIFactory2? dxgiFactory = null;
        IDXGISwapChain1? swapChain = null;
        ID2D1Factory1? d2dFactory = null;
        ID2D1Device? d2dDevice = null;
        ID2D1DeviceContext? d2dContext = null;
        ID2D1Bitmap1? targetBitmap = null;
        IDWriteFactory? dwriteFactory = null;
        IDCompositionDevice? dcompDevice = null;
        IDCompositionTarget? dcompTarget = null;
        IDCompositionVisual? dcompVisual = null;

        try
        {
            var flags = DeviceCreationFlags.BgraSupport;
            var featureLevels = new[]
            {
                D3DFeatureLevel.Level_11_1,
                D3DFeatureLevel.Level_11_0,
                D3DFeatureLevel.Level_10_1,
                D3DFeatureLevel.Level_10_0
            };

            try
            {
                d3dDevice = D3D11.D3D11CreateDevice(DriverType.Hardware, flags, featureLevels);
                backendName = "dcomp-hw";
            }
            catch
            {
                d3dDevice = D3D11.D3D11CreateDevice(DriverType.Warp, flags, featureLevels);
                backendName = "dcomp-warp";
            }
            if (d3dDevice == null) return null;

            dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
            dxgiAdapter = dxgiDevice.GetAdapter();
            dxgiFactory = dxgiAdapter.GetParent<IDXGIFactory2>();

            var swapDesc = new SwapChainDescription1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied,
                Flags = SwapChainFlags.None
            };
            swapChain = dxgiFactory.CreateSwapChainForComposition(d3dDevice, swapDesc);

            d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(D2DFactoryType.SingleThreaded);
            d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
            d2dContext = d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
            d2dContext.UnitMode = UnitMode.Pixels;
            d2dContext.AntialiasMode = AntialiasMode.PerPrimitive;
            d2dContext.TextAntialiasMode = D2DTextAntialiasMode.Grayscale;

            dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>(DWriteFactoryType.Shared);

            using (var surface = swapChain.GetBuffer<IDXGISurface>(0))
            {
                var props = new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target | BitmapOptions.CannotDraw);
                targetBitmap = d2dContext.CreateBitmapFromDxgiSurface(surface, props);
                d2dContext.Target = targetBitmap;
            }

            dcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            dcompDevice.CreateTargetForHwnd(hwnd, true, out dcompTarget).CheckError();
            dcompVisual = dcompDevice.CreateVisual();
            dcompVisual.SetContent(swapChain);
            dcompTarget.SetRoot(dcompVisual);
            dcompDevice.Commit();

            dxgiAdapter.Dispose();
            dxgiFactory.Dispose();

            return new GpuState(
                d3dDevice,
                dxgiDevice,
                swapChain,
                d2dFactory,
                d2dDevice,
                d2dContext,
                targetBitmap,
                dwriteFactory,
                dcompDevice,
                dcompTarget,
                dcompVisual);
        }
        catch
        {
            dcompVisual?.Dispose();
            dcompTarget?.Dispose();
            dcompDevice?.Dispose();
            dwriteFactory?.Dispose();
            targetBitmap?.Dispose();
            d2dContext?.Dispose();
            d2dDevice?.Dispose();
            d2dFactory?.Dispose();
            swapChain?.Dispose();
            dxgiFactory?.Dispose();
            dxgiAdapter?.Dispose();
            dxgiDevice?.Dispose();
            d3dDevice?.Dispose();
            return null;
        }
    }

    private static bool TryResizeSwapChain(GpuState gpu, int width, int height)
    {
        try
        {
            gpu.D2DContext.Target = null;
            gpu.TargetBitmap?.Dispose();
            gpu.TargetBitmap = null;

            gpu.SwapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);

            using var surface = gpu.SwapChain.GetBuffer<IDXGISurface>(0);
            var props = new BitmapProperties1(
                new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlphaMode.Premultiplied),
                96f,
                96f,
                BitmapOptions.Target | BitmapOptions.CannotDraw);
            gpu.TargetBitmap = gpu.D2DContext.CreateBitmapFromDxgiSurface(surface, props);
            gpu.D2DContext.Target = gpu.TargetBitmap;
            gpu.DCompDevice.Commit();
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    private sealed class PlacedEntry
    {
        public readonly int Mode;
        public readonly double Start;
        public readonly float Width;
        public readonly float Height;
        public readonly float Y;
        public readonly int ColorArgb;
        public readonly string Text;

        public PlacedEntry(int mode, double start, float width, float height, float y, int colorArgb, string text)
        {
            Mode = mode;
            Start = start;
            Width = width;
            Height = height;
            Y = y;
            ColorArgb = colorArgb;
            Text = text;
        }

        public float ComputeX(double nowMs, int screenWidth, double lifeMs)
        {
            if (Mode == 4 || Mode == 5)
                return (screenWidth - Width) * 0.5f;
            var progress = (float)((nowMs - Start) / lifeMs);
            return Mode == 6
                ? -Width + (screenWidth + Width) * progress
                : screenWidth - (screenWidth + Width) * progress;
        }
    }

    private sealed class CachedSprite : IDisposable
    {
        public readonly ID2D1Bitmap Bitmap;
        public readonly float PixelWidth;
        public readonly float PixelHeight;

        public CachedSprite(ID2D1Bitmap bitmap, float pixelWidth, float pixelHeight)
        {
            Bitmap = bitmap;
            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
        }

        public void Dispose() => Bitmap.Dispose();
    }

    private sealed class SpriteLruCache
    {
        private readonly int _capacity;
        private readonly Dictionary<(int ColorArgb, string Text), LinkedListNode<((int, string) Key, CachedSprite Sprite)>> _map = new();
        private readonly LinkedList<((int, string) Key, CachedSprite Sprite)> _lru = new();

        public SpriteLruCache(int capacity) => _capacity = capacity;

        public CachedSprite? GetOrCreate(GpuState gpu, string text, int colorArgb, float measuredW, float measuredH, float pad)
        {
            var key = (colorArgb, text);
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return existing.Value.Sprite;
            }

            if (gpu.TextFormat == null) return null;

            var bmpW = Math.Clamp((int)MathF.Ceiling(measuredW + pad * 2f), 4, 4096);
            var bmpH = Math.Clamp((int)MathF.Ceiling(measuredH + pad * 2f), 4, 512);

            ID2D1Bitmap1? bmp = null;
            try
            {
                var ctx = gpu.D2DContext;
                var bmpProps = new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target);
                bmp = ctx.CreateBitmap(new SizeI(bmpW, bmpH), nint.Zero, 0, bmpProps);

                using var layout = gpu.DWriteFactory.CreateTextLayout(text, gpu.TextFormat, bmpW, bmpH);
                using var shadowBrush = ctx.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.78f));
                using var fillBrush = ctx.CreateSolidColorBrush(ArgbToColor4(colorArgb));

                var outline = Math.Clamp(pad * 0.28f, 1.0f, 1.8f);
                ctx.Target = bmp;
                ctx.BeginDraw();
                ctx.Clear(new Color4(0f, 0f, 0f, 0f));

                // Crisp 4-way dark edge + subtle drop shadow for razor-sharp readability over any video scene.
                ctx.DrawTextLayout(new Vector2(pad - outline, pad), layout, shadowBrush, DrawTextOptions.None);
                ctx.DrawTextLayout(new Vector2(pad + outline, pad), layout, shadowBrush, DrawTextOptions.None);
                ctx.DrawTextLayout(new Vector2(pad, pad - outline), layout, shadowBrush, DrawTextOptions.None);
                ctx.DrawTextLayout(new Vector2(pad, pad + outline), layout, shadowBrush, DrawTextOptions.None);
                ctx.DrawTextLayout(new Vector2(pad + outline * 0.85f, pad + outline * 1.15f), layout, shadowBrush, DrawTextOptions.None);

                // Foreground text with full Windows color emoji support.
                ctx.DrawTextLayout(new Vector2(pad, pad), layout, fillBrush, DrawTextOptions.EnableColorFont);

                var drawHr = ctx.EndDraw();
                ctx.Target = gpu.TargetBitmap;
                if (drawHr.Failure)
                {
                    bmp.Dispose();
                    return null;
                }

                var sprite = new CachedSprite(bmp, bmpW, bmpH);
                bmp = null; // Ownership transferred to cache.
                var node = _lru.AddFirst((key, sprite));
                _map[key] = node;

                while (_lru.Count > _capacity)
                {
                    var tail = _lru.Last!;
                    _lru.RemoveLast();
                    _map.Remove(tail.Value.Key);
                    tail.Value.Sprite.Dispose();
                }

                return sprite;
            }
            catch
            {
                try { gpu.D2DContext.Target = gpu.TargetBitmap; } catch { }
                bmp?.Dispose();
                return null;
            }
        }

        public void Clear()
        {
            foreach (var item in _lru)
                item.Sprite.Dispose();
            _lru.Clear();
            _map.Clear();
        }

        private static Color4 ArgbToColor4(int argb)
        {
            var r = ((argb >> 16) & 0xFF) / 255f;
            var g = ((argb >> 8) & 0xFF) / 255f;
            var b = (argb & 0xFF) / 255f;
            return new Color4(r, g, b, 1f);
        }
    }

    private sealed class GpuState : IDisposable
    {
        public readonly ID3D11Device D3DDevice;
        public readonly IDXGIDevice DxgiDevice;
        public readonly IDXGISwapChain1 SwapChain;
        public readonly ID2D1Factory1 D2DFactory;
        public readonly ID2D1Device D2DDevice;
        public readonly ID2D1DeviceContext D2DContext;
        public ID2D1Bitmap1? TargetBitmap;
        public readonly IDWriteFactory DWriteFactory;
        public readonly IDCompositionDevice DCompDevice;
        public readonly IDCompositionTarget DCompTarget;
        public readonly IDCompositionVisual DCompVisual;
        public IDWriteTextFormat? TextFormat;

        public GpuState(
            ID3D11Device d3dDevice,
            IDXGIDevice dxgiDevice,
            IDXGISwapChain1 swapChain,
            ID2D1Factory1 d2dFactory,
            ID2D1Device d2dDevice,
            ID2D1DeviceContext d2dContext,
            ID2D1Bitmap1 targetBitmap,
            IDWriteFactory dwriteFactory,
            IDCompositionDevice dcompDevice,
            IDCompositionTarget dcompTarget,
            IDCompositionVisual dcompVisual)
        {
            D3DDevice = d3dDevice;
            DxgiDevice = dxgiDevice;
            SwapChain = swapChain;
            D2DFactory = d2dFactory;
            D2DDevice = d2dDevice;
            D2DContext = d2dContext;
            TargetBitmap = targetBitmap;
            DWriteFactory = dwriteFactory;
            DCompDevice = dcompDevice;
            DCompTarget = dcompTarget;
            DCompVisual = dcompVisual;
        }

        public void RebuildTextFormat(float fontPx)
        {
            TextFormat?.Dispose();
            TextFormat = DWriteFactory.CreateTextFormat(
                "Microsoft YaHei",
                null,
                FontWeight.Bold,
                FontStyle.Normal,
                FontStretch.Normal,
                fontPx,
                "zh-CN");
            TextFormat.WordWrapping = WordWrapping.NoWrap;
        }

        public void Dispose()
        {
            TextFormat?.Dispose();
            try { D2DContext.Target = null; } catch { }
            TargetBitmap?.Dispose();
            DCompVisual.Dispose();
            DCompTarget.Dispose();
            DCompDevice.Dispose();
            DWriteFactory.Dispose();
            D2DContext.Dispose();
            D2DDevice.Dispose();
            D2DFactory.Dispose();
            SwapChain.Dispose();
            DxgiDevice.Dispose();
            D3DDevice.Dispose();
        }
    }
}
