using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeiRi.Interop;

namespace MeiRi;

/// <summary>Which of the two veils a slice is built with.</summary>
public enum FrostKind
{
    /// <summary>A card: fairly opaque, so text on top stays readable.</summary>
    Card,

    /// <summary>The full-screen spotlight backdrop: lighter, so the desktop still shows through.</summary>
    Scrim
}

/// <summary>One monitor's desktop, frozen, shrunk, blurred and veiled.</summary>
public sealed class FrostLayer
{
    /// <summary>
    /// The capture is taken at 1/4 size and blurred again after that, so the result is already
    /// soft: the resolution only decides how fine the shapes in the frost are.
    /// </summary>
    public const int Downscale = 4;

    public Native.RECT Bounds;
    public BitmapSource? Card;
    public BitmapSource? Scrim;

    /// <summary>When the capture was taken (<see cref="Environment.TickCount64"/>).</summary>
    public long BuiltAt;

    public BitmapSource? ImageFor(FrostKind kind)
        => kind == FrostKind.Card ? Card ?? Scrim : Scrim ?? Card;
}

/// <summary>
/// A small piece of desktop, captured around a card that is being dragged. The monitor-wide layer
/// is cheap to re-slice but old; a patch is fresh and only as big as the card plus a margin, so a
/// whole drag can afford several of them a second.
/// </summary>
public sealed class FrostPatch
{
    /// <summary>Physical screen rectangle the patch covers.</summary>
    public Native.RECT Bounds;

    public BitmapSource? Image;

    /// <summary>When the capture was taken (<see cref="Environment.TickCount64"/>).</summary>
    public long BuiltAt;

    public bool Covers(Native.RECT rect)
        => rect.Left >= Bounds.Left && rect.Top >= Bounds.Top
           && rect.Right <= Bounds.Right && rect.Bottom <= Bounds.Bottom;
}

/// <summary>
/// The frosted-glass backdrop. A layered window cannot ask the compositor for a blur (the DWM
/// blur-behind API is ignored on <c>WS_EX_LAYERED</c> windows), so the glass is painted: the
/// desktop under the window is captured, shrunk, blurred and tinted, and the card draws that
/// image as its background. One capture per monitor is kept around, so a card that appears costs
/// nothing, and a card that moves re-crops the image at frame rate (the glass has to stay glued
/// to the desktop, not to the card) while a small fresh patch of the same desktop is captured
/// behind it a few times a second.
/// </summary>
public static class Frost
{
    /// <summary>How much white the veil leaves over the blurred desktop.</summary>
    private const double CardVeil = 0.82;
    private const double ScrimVeil = 0.56;

    // the app's cool white, in R,G,B
    private static readonly byte[] CardTint = { 246, 249, 254 };
    private static readonly byte[] ScrimTint = { 249, 251, 255 };

    /// <summary>Radius of the blur, in frost pixels (1/4 of a device pixel each).</summary>
    private const int BlurRadius = 6;

    /// <summary>How long a capture keeps counting as current for the automatic refreshes.</summary>
    private const int AutoFreshMs = 3000;

    private static readonly object Gate = new();
    private static readonly Dictionary<IntPtr, FrostLayer> Layers = new();
    private static readonly List<FrostCard> Attached = new();
    private static bool _capturing;
    private static long _lastCapture;

    // our own windows have to disappear from a capture for as long as any capture is in flight;
    // several of them can overlap (a dragged card re-captures while a full refresh runs)
    private static readonly object ExcludeGate = new();
    private static List<IntPtr>? _excluded;
    private static int _excludeDepth;

    /// <summary>Kept for diagnostics: how long the last capture + blur took.</summary>
    public static long LastBuildMs { get; private set; }
    public static int BuildCount { get; private set; }
    public static string? LastError { get; private set; }

    /// <summary>Diagnostics: small captures taken for dragged cards, and how long one took.</summary>
    public static int PatchCount { get; private set; }
    public static long LastPatchMs { get; private set; }

    /// <summary>Diagnostics: how many times a card re-cut its frost slice (each one repaints the card).</summary>
    public static int CropCount { get; internal set; }

    /// <summary>Dev switch: stop taking captures, so a synthetic-input selftest measures only input.</summary>
    public static bool Paused;

    /// <summary>Dev switch: freeze the slice during a drag (the old behaviour), to measure what tracking costs.</summary>
    public static bool StaticSlices;

    /// <summary>
    /// How the frost image is scaled onto the card. The backdrop is already blurred and shrunk 4x,
    /// so a cheaper filter is hard to see but a lot faster to paint in software.
    /// </summary>
    public static BitmapScalingMode SliceScaling = BitmapScalingMode.NearestNeighbor;

    /// <summary>
    /// Minimum milliseconds between two re-cuts of a moving card's slice; negative re-cuts on every
    /// move message. A re-cut repaints the whole card, so this is what keeps a drag affordable.
    /// </summary>
    public static int SliceCadence = 60;

    /// <summary>
    /// Recaptures when the cached frost has gone stale. There is no timer behind this: a desktop
    /// widget that paints a frozen photograph of the desktop does not need to keep it live, and an
    /// idle app that grabs the screen every few seconds costs real CPU. The triggers are the
    /// moments where it shows — a card appearing, a card that just stopped moving, the hotkey.
    /// </summary>
    public static void EnsureFresh()
    {
        if (Paused) return;
        if (Environment.TickCount64 - Interlocked.Read(ref _lastCapture) < AutoFreshMs) return;
        Refresh(ifVisible: false);
    }

    /// <summary>Recaptures every monitor, on a worker thread.</summary>
    public static void Refresh(bool ifVisible)
    {
        if (Paused || _capturing) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => Refresh(ifVisible)), DispatcherPriority.Background);
            return;
        }
        if (ifVisible && !AnyWindowVisible()) return;
        // the window list belongs to the UI thread, so it is read here and handed to the worker
        var own = OwnHandles();
        // a capture blocks for ~25 ms per monitor (the compositor hands out a fresh frame), so it
        // never runs on the UI thread
        _capturing = true;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                BuildAll(own);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log.Write("frost build failed: " + ex.Message);
            }
            finally
            {
                _capturing = false;
            }
        });
    }

    /// <summary>Captures synchronously — used once at startup, before anything is on screen.</summary>
    public static void CaptureNow()
    {
        try
        {
            BuildAll(OwnHandles());
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Write("frost capture failed: " + ex.Message);
        }
    }

    public static void Invalidate()
    {
        lock (Gate) Layers.Clear();
        RefreshAllCards();
    }

    /// <summary>Throws the cache away and captures again — used when the display setup changed.</summary>
    public static void Reset()
    {
        lock (Gate) Layers.Clear();
        Interlocked.Exchange(ref _lastCapture, 0);
        Refresh(ifVisible: false);
    }

    private static bool AnyWindowVisible()
    {
        foreach (Window window in Application.Current.Windows)
        {
            try
            {
                if (window.IsVisible && window.WindowState != WindowState.Minimized) return true;
            }
            catch
            {
                // a window that is closing throws here; one is enough
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ capture

    private static void BuildAll(List<IntPtr> own)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var monitors = ScreenUtil.GetMonitors();
        var fresh = new Dictionary<IntPtr, FrostLayer>(monitors.Count);
        HoldExclusion(own);
        try
        {
            foreach (var monitor in monitors)
            {
                var layer = Build(monitor.Bounds);
                if (layer is not null) fresh[monitor.Handle] = layer;
            }
        }
        finally
        {
            ReleaseExclusion();
        }
        if (fresh.Count == 0) return;
        lock (Gate)
        {
            Layers.Clear();
            foreach (var pair in fresh) Layers[pair.Key] = pair.Value;
        }
        LastBuildMs = watch.ElapsedMilliseconds;
        BuildCount++;
        Interlocked.Exchange(ref _lastCapture, Environment.TickCount64);
        RefreshAllCards();
    }

    private static List<IntPtr> OwnHandles()
    {
        var list = new List<IntPtr>(8);
        foreach (Window window in Application.Current.Windows)
        {
            try
            {
                var hwnd = WindowEffects.Handle(window);
                if (hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd)) list.Add(hwnd);
            }
            catch
            {
                // skip
            }
        }
        return list;
    }

    /// <summary>The visible windows of this process, for the capture exclusion. Call on the UI thread.</summary>
    internal static List<IntPtr> CaptureHandles() => OwnHandles();

    /// <summary>
    /// Hides this process's windows from the capture. Without it a card would photograph itself,
    /// and every refresh would smear more of the card into its own backdrop. The flag is only set
    /// while a capture runs: leaving it on would keep the app out of every screen shot the user
    /// takes. Reference counted, because a dragged card re-captures while a full refresh runs.
    /// </summary>
    internal static void HoldExclusion(List<IntPtr> handles)
    {
        lock (ExcludeGate)
        {
            if (_excludeDepth++ > 0) return;
            _excluded = handles;
            Exclude(handles, true);
        }
    }

    internal static void ReleaseExclusion()
    {
        lock (ExcludeGate)
        {
            if (_excludeDepth == 0 || --_excludeDepth > 0) return;
            var handles = _excluded;
            _excluded = null;
            if (handles is not null) Exclude(handles, false);
        }
    }

    private static bool Exclude(List<IntPtr> handles, bool on)
    {
        if (handles.Count == 0) return false;
        bool any = false;
        foreach (var hwnd in handles)
        {
            if (Native.SetWindowDisplayAffinity(hwnd, on ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE))
                any |= on;
        }
        return any;
    }

    private static FrostLayer? Build(Native.RECT bounds)
    {
        int width = bounds.Width, height = bounds.Height;
        if (width <= 16 || height <= 16) return null;
        int tw = Math.Max(8, width / FrostLayer.Downscale);
        int th = Math.Max(8, height / FrostLayer.Downscale);
        var pixels = Grab(bounds.Left, bounds.Top, width, height, tw, th);
        if (pixels is null) return null;
        Blur(pixels, tw, th, BlurRadius);
        return new FrostLayer
        {
            Bounds = bounds,
            Card = Tint(pixels, tw, th, CardVeil, CardTint, half: 96),
            Scrim = Tint(pixels, tw, th, ScrimVeil, ScrimTint, half: 96),
            BuiltAt = Environment.TickCount64
        };
    }

    /// <summary>
    /// Captures one small rectangle of the desktop, shrunk and veiled for a card. This is the live
    /// backdrop of a card that is being dragged: the area is the card plus a margin, so it takes
    /// ~25 ms against ~80 ms for a whole 4K monitor, and most of that is waiting for the compositor
    /// to hand out a frame. Call from a worker thread.
    /// </summary>
    public static FrostPatch? CapturePatch(Native.RECT bounds)
    {
        var monitor = ScreenUtil.MonitorAt(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var clipped = ClampTo(bounds, monitor.Bounds);
        int width = clipped.Width, height = clipped.Height;
        if (width < 16 || height < 16) return null;
        int tw = Math.Max(8, width / FrostLayer.Downscale);
        int th = Math.Max(8, height / FrostLayer.Downscale);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var pixels = Grab(clipped.Left, clipped.Top, width, height, tw, th);
        if (pixels is null) return null;
        Blur(pixels, tw, th, BlurRadius);
        var patch = new FrostPatch
        {
            Bounds = clipped,
            Image = Tint(pixels, tw, th, CardVeil, CardTint, half: 96),
            BuiltAt = Environment.TickCount64
        };
        LastPatchMs = watch.ElapsedMilliseconds;
        PatchCount++;
        return patch;
    }

    /// <summary>Keeps a rectangle inside a monitor: a capture outside one reads as garbage.</summary>
    private static Native.RECT ClampTo(Native.RECT rect, Native.RECT into)
    {
        int left = Math.Max(rect.Left, into.Left);
        int top = Math.Max(rect.Top, into.Top);
        int right = Math.Min(rect.Right, into.Right);
        int bottom = Math.Min(rect.Bottom, into.Bottom);
        if (right <= left || bottom <= top) return default;
        return new Native.RECT { Left = left, Top = top, Right = right, Bottom = bottom };
    }

    private static byte[]? Grab(int x, int y, int width, int height, int tw, int th)
    {
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        IntPtr mem = Native.CreateCompatibleDC(screen);
        var header = new Native.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = tw,
            biHeight = -th, // top-down: row 0 is the top of the screen
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };
        IntPtr dib = Native.CreateDIBSection(mem, ref header, Native.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
            return null;
        }
        IntPtr previous = Native.SelectObject(mem, dib);
        // COLORONCOLOR throws 3 of every 4 pixels away, which is exactly what a blur wants: the
        // averaging happens in Blur, and the 8 ms that HALFTONE costs are not worth it here
        Native.SetStretchBltMode(mem, Native.COLORONCOLOR);
        bool ok = Native.StretchBlt(mem, 0, 0, tw, th, screen, x, y, width, height, Native.SRCCOPY);
        var pixels = new byte[tw * th * 4];
        if (ok) Marshal.Copy(bits, pixels, 0, pixels.Length);
        Native.SelectObject(mem, previous);
        Native.DeleteObject(dib);
        Native.DeleteDC(mem);
        Native.ReleaseDC(IntPtr.Zero, screen);
        return ok ? pixels : null;
    }

    // ------------------------------------------------------------------ blur + tint

    /// <summary>Three box passes: close enough to a gaussian, and linear in the pixel count.</summary>
    private static void Blur(byte[] pixels, int width, int height, int radius)
    {
        if (radius < 1) return;
        var scratch = new byte[pixels.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxRow(pixels, scratch, width, height, radius);
            BoxColumn(scratch, pixels, width, height, radius);
        }
    }

    private static void BoxRow(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int span = radius * 2 + 1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (int i = -radius; i <= radius; i++)
            {
                int at = row + Math.Clamp(i, 0, width - 1) * 4;
                sb += src[at];
                sg += src[at + 1];
                sr += src[at + 2];
                sa += src[at + 3];
            }
            for (int x = 0; x < width; x++)
            {
                int at = row + x * 4;
                dst[at] = (byte)(sb / span);
                dst[at + 1] = (byte)(sg / span);
                dst[at + 2] = (byte)(sr / span);
                dst[at + 3] = (byte)(sa / span);
                int add = row + Math.Clamp(x + radius + 1, 0, width - 1) * 4;
                int remove = row + Math.Clamp(x - radius, 0, width - 1) * 4;
                sb += src[add] - src[remove];
                sg += src[add + 1] - src[remove + 1];
                sr += src[add + 2] - src[remove + 2];
                sa += src[add + 3] - src[remove + 3];
            }
        }
    }

    private static void BoxColumn(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int span = radius * 2 + 1;
        int stride = width * 4;
        for (int x = 0; x < width; x++)
        {
            int column = x * 4;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (int i = -radius; i <= radius; i++)
            {
                int at = Math.Clamp(i, 0, height - 1) * stride + column;
                sb += src[at];
                sg += src[at + 1];
                sr += src[at + 2];
                sa += src[at + 3];
            }
            for (int y = 0; y < height; y++)
            {
                int at = y * stride + column;
                dst[at] = (byte)(sb / span);
                dst[at + 1] = (byte)(sg / span);
                dst[at + 2] = (byte)(sr / span);
                dst[at + 3] = (byte)(sa / span);
                int add = Math.Clamp(y + radius + 1, 0, height - 1) * stride + column;
                int remove = Math.Clamp(y - radius, 0, height - 1) * stride + column;
                sb += src[add] - src[remove];
                sg += src[add + 1] - src[remove + 1];
                sr += src[add + 2] - src[remove + 2];
                sa += src[add + 3] - src[remove + 3];
            }
        }
    }

    private static BitmapSource Tint(byte[] source, int width, int height, double veil, byte[] tint, int half)
    {
        var pixels = new byte[source.Length];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(source[i] + (tint[2] - source[i]) * veil);
            pixels[i + 1] = (byte)(source[i + 1] + (tint[1] - source[i + 1]) * veil);
            pixels[i + 2] = (byte)(source[i + 2] + (tint[0] - source[i + 2]) * veil);
            pixels[i + 3] = 255;
        }
        var bitmap = new WriteableBitmap(width, height, half, half, PixelFormats.Bgra32, null);
        // writes into the bitmap's own buffer: the array above is ours and can be collected, which
        // matters because every monitor keeps two of these alive for the whole session
        bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        bitmap.Freeze();
        return bitmap;
    }

    // ------------------------------------------------------------------ slicing

    private static FrostLayer? LayerAt(Native.RECT rect)
    {
        int cx = rect.Left + rect.Width / 2;
        int cy = rect.Top + rect.Height / 2;
        var monitor = Native.MonitorFromPoint(new Native.POINT(cx, cy), Native.MONITOR_DEFAULTTONEAREST);
        lock (Gate)
        {
            if (monitor != IntPtr.Zero && Layers.TryGetValue(monitor, out var layer)) return layer;
            foreach (var pair in Layers) return pair.Value;
        }
        return null;
    }

    /// <summary>The frost slice that belongs under a physical rectangle, or null when there is none yet.</summary>
    public static ImageBrush? Brush(Native.RECT rect, FrostKind kind)
    {
        if (rect.Width < 8 || rect.Height < 8) return null;
        var layer = LayerAt(rect);
        if (layer is null) return null;
        double scale = 1.0 / FrostLayer.Downscale;
        return Crop(layer.ImageFor(kind), (rect.Left - layer.Bounds.Left) * scale,
            (rect.Top - layer.Bounds.Top) * scale, rect.Width * scale, rect.Height * scale);
    }

    /// <summary>The frost of a whole monitor, used by the full-screen backdrop of the spotlight.</summary>
    public static ImageBrush? Whole(Native.RECT monitorBounds, FrostKind kind)
    {
        var layer = LayerAt(monitorBounds);
        if (layer is null) return null;
        return Crop(layer.ImageFor(kind), 0, 0, monitorBounds.Width * 1.0 / FrostLayer.Downscale,
            monitorBounds.Height * 1.0 / FrostLayer.Downscale);
    }

    /// <summary>
    /// The backdrop for the centred calendar. The blur is the point of the effect, so a stale
    /// capture is not good enough: unless the cache is a fraction of a second old, the monitor is
    /// captured again right here (~25 ms, once, on the way in).
    /// </summary>
    public static ImageBrush? SpotlightBrush(Native.RECT monitorBounds, int maxAgeMs = 700)
    {
        var layer = LayerAt(monitorBounds);
        bool stale = layer is null || Environment.TickCount64 - layer.BuiltAt > maxAgeMs;
        if (stale) CaptureOne(monitorBounds);
        return Whole(monitorBounds, FrostKind.Scrim);
    }

    /// <summary>Recaptures one monitor synchronously and keeps it in the cache.</summary>
    public static void CaptureOne(Native.RECT bounds)
    {
        HoldExclusion(OwnHandles());
        try
        {
            var layer = Build(bounds);
            if (layer is null) return;
            var handle = Native.MonitorFromPoint(
                new Native.POINT(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
                Native.MONITOR_DEFAULTTONEAREST);
            lock (Gate)
            {
                if (handle == IntPtr.Zero) return;
                Layers[handle] = layer;
            }
            BuildCount++;
            RefreshAllCards();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Write("frost capture failed: " + ex.Message);
        }
        finally
        {
            ReleaseExclusion();
        }
    }

    /// <summary>Crops a frost image by hand — the gallery builds its frost out of a rendered backdrop.</summary>
    public static ImageBrush? Crop(BitmapSource? image, double x, double y, double width, double height)
    {
        if (image is null || width < 1 || height < 1) return null;
        // stay inside the image: a window hanging off the monitor would otherwise ask for pixels
        // that do not exist, which the brush renders as transparent
        double maxW = image.PixelWidth, maxH = image.PixelHeight;
        x = Math.Clamp(x, 0, Math.Max(0, maxW - 1));
        y = Math.Clamp(y, 0, Math.Max(0, maxH - 1));
        width = Math.Clamp(width, 1, maxW - x);
        height = Math.Clamp(height, 1, maxH - y);

        var brush = new ImageBrush(image)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(x, y, width, height),
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>Dev only: blurs and veils raw pixels, so the gallery can frost a rendered backdrop.</summary>
    public static BitmapSource Weave(byte[] pixels, int width, int height, FrostKind kind)
    {
        Blur(pixels, width, height, BlurRadius);
        return kind == FrostKind.Card
            ? Tint(pixels, width, height, CardVeil, CardTint, 96)
            : Tint(pixels, width, height, ScrimVeil, ScrimTint, 96);
    }

    // ------------------------------------------------------------------ cards

    private static void RefreshAllCards()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess() is false)
        {
            dispatcher?.BeginInvoke(new Action(RefreshAllCards), DispatcherPriority.Background);
            return;
        }
        foreach (var card in Attached.ToArray()) card.Refresh();
    }

    internal static void Detach(FrostCard card)
    {
        Attached.Remove(card);
    }

    /// <summary>
    /// Makes <paramref name="card"/> frosted: its background becomes the screen under it. The slice
    /// is re-cut while the window moves — on a cadence that keeps the drag affordable, sooner when
    /// it has travelled far — so the glass stays glued to the desktop instead of dragging a
    /// photograph along, and a small patch of the desktop around it is captured a few times a
    /// second so the backdrop is current too.
    /// </summary>
    public static void Attach(Border card, Window window, FrostKind kind = FrostKind.Card)
    {
        var frostCard = new FrostCard(card, window, kind);
        Attached.Add(frostCard);
        window.Closed += (_, _) => frostCard.Close();
        frostCard.Refresh();
    }
}

/// <summary>Keeps one card's background in sync with the frost under its rectangle.</summary>
internal sealed class FrostCard
{
    /// <summary>Physical pixels of desktop captured around the card while it moves.</summary>
    private const int PatchMargin = 72;

    /// <summary>How often that patch is re-captured while the card is moving.</summary>
    private const int PatchIntervalMs = 100;

    /// <summary>No move for this long and the card counts as settled: the live captures stop.</summary>
    private const int MotionEndMs = 240;

    /// <summary>A second move inside this window is a drag, not a one-off placement.</summary>
    private const int MotionWindowMs = 150;

    /// <summary>A patch older than this is no better than the monitor-wide layer.</summary>
    private const int PatchMaxAgeMs = 2000;

    /// <summary>A slice this far out of date is re-cut whatever the cadence says (physical px).</summary>
    private const int SliceJumpPx = 96;

    private readonly Border _card;
    private readonly Window _window;
    private readonly FrostKind _kind;
    private readonly DispatcherTimer _settle;

    // the live patch and the rectangle the worker should capture around, both under _patchGate
    private readonly object _patchGate = new();
    private FrostPatch? _patch;
    private Native.RECT _rect;
    private FrostPatch? _painted;
    private Native.RECT _paintedRect;
    private Native.RECT _sliceRect;
    private long _lastSlice;
    private long _lastMove;
    private bool _live;
    private bool _updating;
    private bool _closed;

    public FrostCard(Border card, Window window, FrostKind kind)
    {
        _card = card;
        _window = window;
        _kind = kind;
        _settle = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            // a card that just stopped moving is over a desktop that may have changed underneath
            Frost.EnsureFresh();
            Update(moving: false);
        };
        window.LocationChanged += (_, _) => Moved();
        window.SizeChanged += (_, _) => Moved();
        window.IsVisibleChanged += (_, _) =>
        {
            if (!window.IsVisible) return;
            // this is the moment the frost is looked at, so it is the moment to notice the desktop
            // has moved on (rate limited inside Frost)
            Frost.EnsureFresh();
            Update(moving: false);
        };
        card.Loaded += (_, _) => Update(moving: false);
    }

    public void Close()
    {
        _closed = true;
        Frost.Detach(this);
    }

    private void Moved()
    {
        if (_closed || !_window.IsVisible) return;
        long now = Environment.TickCount64;
        long since = now - Volatile.Read(ref _lastMove);
        Volatile.Write(ref _lastMove, now);
        if (!Frost.StaticSlices)
        {
            // one move in a quiet window means the card was placed, not dragged: a hover preview
            // or a fresh card must not start a capture loop
            bool dragging = since < MotionWindowMs;
            if (dragging && !_live) StartLive();
            if (Due(now)) Update(moving: dragging);
        }
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>
    /// Whether the glass has to be re-cut right now. A re-cut repaints the whole card (~7 ms for a
    /// large card with the cheap filter, 26 ms with the default one), so it happens on a cadence
    /// that looks live instead of on every move message, and at once when the card has travelled
    /// far enough that the slice would be visibly out of place.
    /// </summary>
    private bool Due(long now)
    {
        int cadence = Frost.SliceCadence;
        if (cadence < 0) return true;
        if (now - _lastSlice >= cadence) return true;
        var rect = CardRect();
        return Math.Abs(rect.Left - _sliceRect.Left) >= SliceJumpPx
               || Math.Abs(rect.Top - _sliceRect.Top) >= SliceJumpPx;
    }

    /// <summary>
    /// Captures a small patch of the desktop around the card, repeatedly, for as long as it keeps
    /// moving. The capture itself only takes ~25 ms for a card-sized rectangle, but most of that is
    /// waiting for the compositor to hand out a frame, so it runs off the UI thread and never
    /// between two mouse messages.
    /// </summary>
    private void StartLive()
    {
        if (Frost.Paused) return;
        _live = true;
        var dispatcher = _window.Dispatcher;
        var handles = Frost.CaptureHandles();
        var interval = PatchIntervalMs;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            bool held = false;
            try
            {
                Frost.HoldExclusion(handles);
                held = true;
                while (!_closed)
                {
                    if (Environment.TickCount64 - Volatile.Read(ref _lastMove) > MotionEndMs) break;
                    Native.RECT rect;
                    lock (_patchGate) rect = _rect;
                    var patch = Frost.CapturePatch(Expand(rect, PatchMargin));
                    if (patch is not null)
                    {
                        lock (_patchGate) _patch = patch;
                        dispatcher.BeginInvoke(new Action(() => Update(moving: true)),
                            DispatcherPriority.Render);
                    }
                    // sleep in slices, so a finished drag stops the captures at once
                    for (int waited = 0; waited < interval && !_closed; waited += 10) Thread.Sleep(10);
                }
            }
            catch (Exception ex)
            {
                Log.Write("frost patch failed: " + ex.Message);
            }
            finally
            {
                if (held) Frost.ReleaseExclusion();
                _live = false;
            }
        });
    }

    private static Native.RECT Expand(Native.RECT rect, int margin)
        => new()
        {
            Left = rect.Left - margin,
            Top = rect.Top - margin,
            Right = rect.Right + margin,
            Bottom = rect.Bottom + margin
        };

    public void Refresh()
    {
        Update(moving: false);
    }

    private void Update(bool moving)
    {
        if (_updating || _closed) return;
        if (!_window.IsLoaded || !_card.IsLoaded) return;
        _updating = true;
        try
        {
            var rect = CardRect();
            FrostPatch? patch;
            lock (_patchGate)
            {
                _rect = rect;
                patch = _patch;
            }
            // nothing moved and no new patch: the brush on the card is still the right one
            if (ReferenceEquals(patch, _painted) && SameRect(rect, _paintedRect)) return;
            var brush = Slice(patch, rect) ?? Frost.Brush(rect, _kind);
            if (brush is null) return;
            // While the window moves the slice is scaled with the cheapest filter: the source is
            // already blurred and shrunk 4x, so the difference cannot be seen in motion, and it
            // makes the repaint 3.7x cheaper (measured: 7 ms against 26 ms for a 630x912 card).
            // A card at rest gets the default filter back, which is one last repaint.
            RenderOptions.SetBitmapScalingMode(_card,
                moving ? Frost.SliceScaling : BitmapScalingMode.Unspecified);
            _card.Background = brush;
            _painted = patch;
            _paintedRect = rect;
            _sliceRect = rect;
            _lastSlice = Environment.TickCount64;
            Frost.CropCount++;
        }
        catch (Exception ex)
        {
            Log.Write("frost slice failed: " + ex.Message);
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>The card's slice out of a fresh patch, when the patch still covers the card.</summary>
    private static ImageBrush? Slice(FrostPatch? patch, Native.RECT rect)
    {
        if (patch?.Image is null) return null;
        if (Environment.TickCount64 - patch.BuiltAt > PatchMaxAgeMs) return null;
        if (!patch.Covers(rect)) return null;
        double scale = 1.0 / FrostLayer.Downscale;
        return Frost.Crop(patch.Image, (rect.Left - patch.Bounds.Left) * scale,
            (rect.Top - patch.Bounds.Top) * scale, rect.Width * scale, rect.Height * scale);
    }

    private static bool SameRect(Native.RECT a, Native.RECT b)
        => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private Native.RECT CardRect()
    {
        var origin = _card.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(_card);
        double w = _card.ActualWidth * dpi.DpiScaleX;
        double h = _card.ActualHeight * dpi.DpiScaleY;
        if (!(w > 1) || !(h > 1))
        {
            Native.GetWindowRect(WindowEffects.Handle(_window), out var fallback);
            return fallback;
        }
        return new Native.RECT
        {
            Left = (int)Math.Round(origin.X),
            Top = (int)Math.Round(origin.Y),
            Right = (int)Math.Round(origin.X + w),
            Bottom = (int)Math.Round(origin.Y + h)
        };
    }
}
