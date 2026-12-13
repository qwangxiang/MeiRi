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
/// The frosted-glass backdrop. A layered window cannot ask the compositor for a blur (the DWM
/// blur-behind API is ignored on <c>WS_EX_LAYERED</c> windows), so the glass is painted: the
/// desktop under the window is captured, shrunk, blurred and tinted, and the card draws that
/// image as its background. One capture per monitor is kept around, so a card that moves only
/// re-crops it and a card that appears costs nothing.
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

    /// <summary>Kept for diagnostics: how long the last capture + blur took.</summary>
    public static long LastBuildMs { get; private set; }
    public static int BuildCount { get; private set; }
    public static string? LastError { get; private set; }

    /// <summary>Dev switch: stop taking captures, so a synthetic-input selftest measures only input.</summary>
    public static bool Paused;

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
        bool excluded = Exclude(own, true);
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
            if (excluded) Exclude(own, false);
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

    /// <summary>
    /// Hides this process's windows from the capture. Without it a card would photograph itself,
    /// and every refresh would smear more of the card into its own backdrop. The flag is only set
    /// while a capture runs: leaving it on would keep the app out of every screen shot the user
    /// takes.
    /// </summary>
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
        var own = OwnHandles();
        bool excluded = Exclude(own, true);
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
            if (excluded) Exclude(own, false);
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

    /// <summary>
    /// Makes <paramref name="card"/> frosted: its background becomes the screen under it. The
    /// slice is recomputed when the window settles (not on every move message: changing the
    /// background re-renders the whole card, and a drag must stay cheap).
    /// </summary>
    public static void Attach(Border card, Window window, FrostKind kind = FrostKind.Card)
    {
        var frostCard = new FrostCard(card, window, kind);
        Attached.Add(frostCard);
        window.Closed += (_, _) => Attached.Remove(frostCard);
        frostCard.Refresh();
    }
}

/// <summary>Keeps one card's background in sync with the frost under its rectangle.</summary>
internal sealed class FrostCard
{
    private readonly Border _card;
    private readonly Window _window;
    private readonly FrostKind _kind;
    private readonly DispatcherTimer _settle;
    private bool _updating;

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
            Update();
        };
        window.LocationChanged += (_, _) => Delay();
        window.SizeChanged += (_, _) => Delay();
        window.IsVisibleChanged += (_, _) =>
        {
            if (!window.IsVisible) return;
            // this is the moment the frost is looked at, so it is the moment to notice the desktop
            // has moved on (rate limited inside Frost)
            Frost.EnsureFresh();
            Update();
        };
        card.Loaded += (_, _) => Update();
    }

    private void Delay()
    {
        // a drag or a resize fires these at frame rate; waiting for the motion to stop keeps the
        // card at its old slice (it simply slides, like a pane of glass over a photograph) instead
        // of re-rendering the whole window sixty times a second
        if (!_window.IsVisible) return;
        _settle.Stop();
        _settle.Start();
    }

    public void Refresh()
    {
        Update();
    }

    private void Update()
    {
        if (_updating) return;
        if (!_window.IsLoaded || !_card.IsLoaded) return;
        _updating = true;
        try
        {
            var rect = CardRect();
            var brush = Frost.Brush(rect, _kind);
            if (brush is null) return;
            _card.Background = brush;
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
