using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MeiRi.Interop;
using MeiRi.Services;
using MeiRi.Views;

namespace MeiRi;

/// <summary>
/// Dev-only (<c>MeiRi.exe --frost</c>): drags real cards with real mouse input, once per
/// experiment, and logs what the frost costs while the window moves. Each experiment is the same
/// drag of the same card, only the frost behaviour changes, so the numbers can be compared:
/// <list type="bullet">
/// <item>static slices — the old behaviour, the photograph travels with the card;</item>
/// <item>plain repaint — the background set to a solid colour every frame, which is what
/// repainting a layered window costs before any image is drawn;</item>
/// <item>tracked slices with each bitmap scaling mode, captures paused — what re-cutting the
/// slice per frame costs;</item>
/// <item>tracked with live patches — the real thing, and finally the calendar card.</item>
/// </list>
/// It also checks that the slice follows the desktop: after the window moved by (dx,dy), a slice
/// cut from the monitor-wide layer must have moved its viewbox by (dx,dy)/4.
/// </summary>
public static class DevFrost
{
    private const int Steps = 24;

    private static readonly string ShotDir = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "meiri-frost");

    private sealed class Experiment
    {
        public string Label = "";
        public bool FrozenSlices;
        public bool Paused = true;
        public bool Calendar;
        public int Cadence = -1;
        public BitmapScalingMode Scaling = BitmapScalingMode.NearestNeighbor;
        public bool CheckTracking = true;
    }

    public static void Run(CalendarHost host, Action done)
    {
        var settings = App.Instance.Settings;
        bool hasEditor = settings.HasEditorPos;
        double ex = settings.EditorX, ey = settings.EditorY;
        bool hasPos = settings.HasPosition;
        double ox = settings.OffsetX, oy = settings.OffsetY;
        bool showWidget = settings.ShowWidget;

        Native.GetCursorPos(out var originalCursor);
        var foreground = Native.GetForegroundWindow();
        CalendarHost.LogTimings = true;

        var frames = new List<double>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        double lastFrame = -1;
        EventHandler onFrame = (_, _) =>
        {
            double now = watch.Elapsed.TotalMilliseconds;
            if (lastFrame >= 0) frames.Add(now - lastFrame);
            lastFrame = now;
        };

        DayEditorWindow? editor = null;
        CalendarWindow? calendar = null;
        Experiment? current = null;
        int index = 0;
        var plan = new List<Experiment>
        {
            new() { Label = "static slices (old)", FrozenSlices = true },
            new() { Label = "tracked, every move (cheap filter)", Cadence = -1 },
            new() { Label = "tracked + live patch (shipped)", Paused = false, Cadence = 60, CheckTracking = false },
            new() { Label = "calendar, live (shipped)", Paused = false, Cadence = 60, Calendar = true, CheckTracking = false },
            new() { Label = "calendar, static (old)", FrozenSlices = true, Calendar = true }
        };

        Border? card = null;
        Window? target = null;
        var press = default(Native.POINT);
        var startRect = default(Native.RECT);
        double startX = 0, startY = 0, runStart = 0;
        int patchesAt = 0, cropsAt = 0;
        long cpuAt = 0;

        int phase = 0, tick = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(12) };

        timer.Tick += (_, _) =>
        {
            tick++;
            try
            {
                switch (phase)
                {
                    case 0:
                    {
                        var monitor = ScreenUtil.MonitorAt(0, 0);
                        Log.Write($"frost# build={Frost.LastBuildMs}ms patches={Frost.PatchCount} " +
                                  $"crops={Frost.CropCount} monitor={monitor.Bounds.Width}x{monitor.Bounds.Height}");
                        host.OpenDay(DateOnly.FromDateTime(DateTime.Today), null, toggle: false);
                        phase = 1;
                        tick = 0;
                        break;
                    }

                    case 1: // begin the next experiment
                    {
                        if (tick < 8) break;
                        editor = host.EditorWindow;
                        calendar = host.Windows.FirstOrDefault();
                        if (editor is null || !editor.IsVisible || calendar is null)
                        {
                            Log.Write("frost# no card to drag");
                            timer.Stop();
                            Finish();
                            break;
                        }
                        if (index >= plan.Count)
                        {
                            Log.Write($"frost# after drags brush={Describe(card?.Background)} " +
                                      $"patches={Frost.PatchCount} crops={Frost.CropCount}");
                            timer.Stop();
                            Finish();
                            break;
                        }
                        current = plan[index];
                        var window = current.Calendar ? (Window)calendar : editor;
                        card = window switch
                        {
                            DayEditorWindow day => day.CardElement,
                            CalendarWindow cal => cal.CardElement,
                            _ => null
                        };
                        var point = card is null ? null : HeaderPoint(window);
                        if (point is null)
                        {
                            Log.Write($"frost# no reachable header on {window.GetType().Name}");
                            index++;
                            tick = 0;
                            break;
                        }
                        press = point.Value;
                        target = window;
                        Frost.StaticSlices = current.FrozenSlices;
                        Frost.Paused = current.Paused;
                        Frost.SliceScaling = current.Scaling;
                        Frost.SliceCadence = current.Cadence;
                        Native.GetWindowRect(WindowEffects.Handle(window), out var rect);
                        Log.Write($"frost# [{current.Label}] window=[{rect.Left},{rect.Top} " +
                                  $"{rect.Width}x{rect.Height}] card={DescribeRect(CardRect(card!))} " +
                                  $"press={press.X},{press.Y} hit=" +
                                  $"{Native.ClassNameOf(Native.WindowFromPoint(press))} " +
                                  $"brush={Describe(card!.Background)}");
                        startRect = CardRect(card);
                        var box = Viewbox(card);
                        startX = box.X;
                        startY = box.Y;
                        patchesAt = Frost.PatchCount;
                        cropsAt = Frost.CropCount;
                        cpuAt = CpuMs();
                        runStart = watch.Elapsed.TotalMilliseconds;
                        frames.Clear();
                        lastFrame = -1;
                        CompositionTarget.Rendering -= onFrame;
                        CompositionTarget.Rendering += onFrame;
                        Native.SetCursorPos(press.X, press.Y);
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
                        phase = 2;
                        tick = 0;
                        break;
                    }

                    case 2: // the drag itself
                    {
                        if (tick <= Steps)
                        {
                            Native.SetCursorPos(press.X - tick * 5, press.Y + tick * 6);
                            if (tick == Steps - 4 && card is not null)
                            {
                                // mid-drag: the card plus a margin, so the glass can be compared with
                                // the desktop right next to it
                                var shot = CardRect(card);
                                var path = System.IO.Path.Combine(ShotDir, $"drag-{index}-{tick}.png");
                                System.IO.Directory.CreateDirectory(ShotDir);
                                Native.CaptureScreen(shot.Left - 60, shot.Top - 60,
                                    shot.Width + 120, shot.Height + 120, path);
                                Log.Write($"frost# [{current!.Label}] shot={path}");
                            }
                            break;
                        }
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
                        CompositionTarget.Rendering -= onFrame;
                        LogRun();
                        index++;
                        phase = 3;
                        tick = 0;
                        break;
                    }

                    default: // let the card settle, then the next experiment
                        if (tick < 12) break;
                        phase = 1;
                        tick = 0;
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Write("frost# failed: " + ex);
                timer.Stop();
                Finish();
            }
        };

        timer.Start();
        return;

        void LogRun()
        {
            double ms = watch.Elapsed.TotalMilliseconds - runStart;
            int patches = Frost.PatchCount - patchesAt;
            var sorted = frames.OrderBy(f => f).ToList();
            double p50 = sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
            double p95 = sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95))];
            double cpu = CpuMs() - cpuAt;
            int crops = Frost.CropCount - cropsAt;
            int slow = frames.Count(f => f > 20);
            string tracking = "n/a";
            if (card is not null && current!.CheckTracking)
            {
                var now = CardRect(card);
                var box = Viewbox(card);
                double expectedX = (now.Left - startRect.Left) / 4.0;
                double expectedY = (now.Top - startRect.Top) / 4.0;
                double actualX = box.X - startX, actualY = box.Y - startY;
                tracking = $"moved={now.Left - startRect.Left},{now.Top - startRect.Top} " +
                           $"viewbox d={actualX:F1},{actualY:F1} " +
                           $"expectedLayer={expectedX:F1},{expectedY:F1}";
            }
            Log.Write($"frost# [{current!.Label}] run={ms:F0}ms frames={frames.Count} p50={p50:F1}ms " +
                      $"p95={p95:F1}ms slow={slow} cpu={cpu}ms crops={crops} " +
                      $"perCrop={(crops > 0 ? cpu / (double)crops : 0):F1}ms patches={patches} " +
                      $"({(ms > 0 ? patches * 1000 / ms : 0):F0}/s) patchMs={Frost.LastPatchMs} {tracking}");
        }

        void Finish()
        {
            try
            {
                Frost.StaticSlices = false;
                Frost.Paused = false;
                Frost.SliceScaling = BitmapScalingMode.Unspecified;
                Frost.SliceCadence = -1;
                CompositionTarget.Rendering -= onFrame;
                host.CloseEditor();
                settings.HasEditorPos = hasEditor;
                settings.EditorX = ex;
                settings.EditorY = ey;
                settings.HasPosition = hasPos;
                settings.OffsetX = ox;
                settings.OffsetY = oy;
                SettingsService.Save(settings);
                if (hasPos) host.ForceRebuild();
                host.SetWidgetVisible(showWidget);
                CalendarHost.LogTimings = false;
                Native.SetCursorPos(originalCursor.X, originalCursor.Y);
                if (foreground != IntPtr.Zero) Native.SetForegroundWindow(foreground);
                Log.Write($"frost# restored offsets={ox},{oy} showWidget={showWidget}");
                Log.Write("frost# done");
            }
            catch (Exception ex2)
            {
                Log.Write("frost# restore failed: " + ex2);
            }
            done();
        }
    }

    private static long CpuMs()
        => (long)System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;

    // ------------------------------------------------------------------ helpers

    private static Native.POINT? HeaderPoint(Window window)
    {
        // the header element knows where it is; a point near its left end is over the title text
        // and not over the buttons that sit on the right
        if (window.FindName("Header") is not FrameworkElement header || header.ActualWidth < 60)
            return null;
        var point = header.PointToScreen(new Point(26, 8));
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return null;
        return new Native.POINT { X = (int)Math.Round(point.X), Y = (int)Math.Round(point.Y) };
    }

    private static Native.RECT CardRect(Border card)
    {
        var origin = card.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(card);
        return new Native.RECT
        {
            Left = (int)Math.Round(origin.X),
            Top = (int)Math.Round(origin.Y),
            Right = (int)Math.Round(origin.X + card.ActualWidth * dpi.DpiScaleX),
            Bottom = (int)Math.Round(origin.Y + card.ActualHeight * dpi.DpiScaleY)
        };
    }

    private static Rect Viewbox(Border card)
        => card.Background is ImageBrush image ? image.Viewbox : Rect.Empty;

    private static string DescribeRect(Native.RECT rect)
        => $"[{rect.Left},{rect.Top} {rect.Width}x{rect.Height}]";

    private static string Describe(Brush? brush) => brush switch
    {
        ImageBrush image => $"image {image.ImageSource?.Width:F0}x{image.ImageSource?.Height:F0} " +
                            $"viewbox={image.Viewbox}",
        SolidColorBrush solid => "solid " + solid.Color,
        null => "none",
        _ => brush.GetType().Name
    };
}
