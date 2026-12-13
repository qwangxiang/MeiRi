using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MeiRi.Interop;
using MeiRi.Services;
using MeiRi.Views;

namespace MeiRi;

/// <summary>
/// Dev-only (<c>MeiRi.exe --glass</c>): checks the frosted glass, the centred hotkey card, the
/// desktop-calendar switch, the dragged cards and the pinned note, and measures how evenly the
/// open/close animations are drawn. It writes PNGs of the real screen into
/// <c>%TEMP%\meiri-glass</c> so the result can be looked at instead of guessed at.
/// </summary>
public static class DevGlass
{
    private static readonly string OutDir = Path.Combine(Path.GetTempPath(), "meiri-glass");

    public static void Run(CalendarHost host, QuickNoteManager notes, Action done)
    {
        Directory.CreateDirectory(OutDir);
        var settings = App.Instance.Settings;
        bool hasEditor = settings.HasEditorPos, hasBacklog = settings.HasBacklogPos;
        double ex = settings.EditorX, ey = settings.EditorY, bx = settings.BacklogX, by = settings.BacklogY;
        bool hasPos = settings.HasPosition;
        double ox = settings.OffsetX, oy = settings.OffsetY;
        bool showWidget = settings.ShowWidget;

        Native.GetCursorPos(out var originalCursor);
        var foreground = Native.GetForegroundWindow();

        var frames = new List<double>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        double lastFrame = -1;
        EventHandler onFrame = (_, _) =>
        {
            double now = watch.Elapsed.TotalMilliseconds;
            if (lastFrame >= 0) frames.Add(now - lastFrame);
            lastFrame = now;
        };

        void StartFrames()
        {
            frames.Clear();
            lastFrame = -1;
            CompositionTarget.Rendering -= onFrame;
            CompositionTarget.Rendering += onFrame;
        }

        void StopFrames() => CompositionTarget.Rendering -= onFrame;

        QuickNoteWindow? note = null;
        DayEditorWindow? editor = null;
        var editorBase = default(Native.RECT);
        var calBase = default(Native.RECT);
        var pressPoint = default(Native.POINT);
        IntPtr calHwnd = IntPtr.Zero;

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
                        Log.Write($"glass# frost build={Frost.LastBuildMs}ms count={Frost.BuildCount} " +
                                  $"err={Frost.LastError ?? "none"} monitors={host.Windows.Count}");
                        CalendarHost.LogTimings = true;
                        foreach (var window in host.Windows)
                        {
                            Log.Write($"glass# card brush={Describe(window.CardElement.Background)}");
                            break;
                        }
                        // the centred card follows the pointer's monitor, so park it on the primary
                        Native.SetCursorPos(1900, 1000);
                        CaptureScreen("calendar.png");
                        StartFrames();
                        host.ShowSpotlight();
                        phase = 1;
                        tick = 0;
                        break;

                    case 1:
                        if (tick < 25) break;
                        Log.Write($"glass# spotlight open frames={frames.Count} {Stats(frames)} " +
                                  $"open={host.IsSpotlightOpen}");
                        LogSpotlight(host);
                        CaptureScreen("spotlight.png");
                        StartFrames();
                        host.HideSpotlight();
                        phase = 2;
                        tick = 0;
                        break;

                    case 2:
                        if (tick < 25) break;
                        Log.Write($"glass# spotlight close frames={frames.Count} {Stats(frames)} " +
                                  $"open={host.IsSpotlightOpen}");
                        // A/B: the same open/close with a flat colour instead of the blurred image,
                        // which separates the cost of the capture from the cost of painting it
                        CalendarHost.SpotlightFlatBackdrop = true;
                        StartFrames();
                        host.ShowSpotlight();
                        phase = 3;
                        tick = 0;
                        break;

                    case 3:
                        if (tick < 25) break;
                        Log.Write($"glass# flat backdrop open frames={frames.Count} {Stats(frames)}");
                        StartFrames();
                        host.HideSpotlight();
                        phase = 4;
                        tick = 0;
                        break;

                    case 4:
                        if (tick < 25) break;
                        Log.Write($"glass# flat backdrop close frames={frames.Count} {Stats(frames)}");
                        StopFrames();
                        CalendarHost.SpotlightFlatBackdrop = false;
                        CalendarHost.LogTimings = false;
                        host.SetWidgetVisible(false);
                        phase = 5;
                        tick = 0;
                        break;

                    case 5:
                    {
                        if (tick < 8) break;
                        bool anyVisible = host.Windows.Any(w => w.IsVisible);
                        Log.Write($"glass# widget hidden anyVisible={anyVisible} setting={settings.ShowWidget}");
                        CaptureScreen("no-widget.png");
                        host.SetWidgetVisible(true);
                        phase = 6;
                        tick = 0;
                        break;
                    }

                    case 6:
                    {
                        if (tick < 10) break;
                        bool visible = host.Windows.Any(w => w.IsVisible);
                        Log.Write($"glass# widget shown anyVisible={visible} setting={settings.ShowWidget}");
                        host.OpenDay(DateOnly.FromDateTime(DateTime.Today), null);
                        phase = 7;
                        tick = 0;
                        break;
                    }

                    case 7:
                    {
                        if (tick < 8) break;
                        editor = host.EditorWindow;
                        if (editor is null)
                        {
                            Log.Write("glass# no editor window");
                            phase = 11;
                            tick = 0;
                            break;
                        }
                        Native.GetWindowRect(WindowEffects.Handle(editor), out editorBase);
                        Native.GetWindowRect(host.Windows[0].Handle, out calBase);
                        // the header band, left of the buttons
                        pressPoint = new Native.POINT { X = editorBase.Left + 60, Y = editorBase.Top + 30 };
                        Log.Write($"glass# editor rect=[{editorBase.Left},{editorBase.Top} " +
                                  $"{editorBase.Width}x{editorBase.Height}] cal=[{calBase.Left},{calBase.Top}] " +
                                  $"offset={editorBase.Left - calBase.Left},{editorBase.Top - calBase.Top} " +
                                  $"hit={Native.ClassNameOf(Native.WindowFromPoint(pressPoint))}");
                        Native.SetCursorPos(pressPoint.X, pressPoint.Y);
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
                        phase = 8;
                        tick = 0;
                        break;
                    }

                    case 8:
                    {
                        if (tick < 16)
                        {
                            Native.SetCursorPos(pressPoint.X - tick * 5, pressPoint.Y + tick * 6);
                            break;
                        }
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
                        Native.GetWindowRect(WindowEffects.Handle(editor!), out var moved);
                        Native.GetWindowRect(host.Windows[0].Handle, out calBase);
                        Log.Write($"glass# editor dragged to=[{moved.Left},{moved.Top}] " +
                                  $"offset={moved.Left - calBase.Left},{moved.Top - calBase.Top} " +
                                  $"saved={settings.HasEditorPos}:{(int)settings.EditorX},{(int)settings.EditorY}");
                        phase = 9;
                        tick = 0;
                        break;
                    }

                    case 9:
                    {
                        if (tick < 12) break;
                        Log.Write($"glass# editor saved after drag={settings.HasEditorPos}:" +
                                  $"{(int)settings.EditorX},{(int)settings.EditorY}");
                        // drag the calendar itself: the card must travel with it, keeping the offset
                        Native.GetWindowRect(host.Windows[0].Handle, out calBase);
                        Native.GetWindowRect(WindowEffects.Handle(editor!), out var before);
                        var point = HeaderPoint(host.Windows[0]);
                        if (point is null)
                        {
                            Log.Write("glass# no reachable calendar header");
                            phase = 11;
                            tick = 0;
                            break;
                        }
                        calHwnd = host.Windows[0].Handle;
                        pressPoint = point.Value;
                        Native.SetCursorPos(pressPoint.X, pressPoint.Y);
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
                        Log.Write($"glass# calendar press={pressPoint.X},{pressPoint.Y} " +
                                  $"editorBefore=[{before.Left},{before.Top}] rel=" +
                                  $"{before.Left - calBase.Left},{before.Top - calBase.Top}");
                        phase = 10;
                        tick = 0;
                        break;
                    }

                    case 10:
                    {
                        if (tick < 14)
                        {
                            Native.SetCursorPos(pressPoint.X - tick * 6, pressPoint.Y + tick * 3);
                            break;
                        }
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
                        Native.GetWindowRect(calHwnd, out var calAfter);
                        Native.GetWindowRect(WindowEffects.Handle(editor!), out var after);
                        Log.Write($"glass# calendar moved to=[{calAfter.Left},{calAfter.Top}] " +
                                  $"editorAfter=[{after.Left},{after.Top}] rel=" +
                                  $"{after.Left - calAfter.Left},{after.Top - calAfter.Top}");
                        note = notes.OpenAt(1000, 560);
                        phase = 11;
                        tick = 0;
                        break;
                    }

                    case 11:
                    {
                        if (tick < 6) break;
                        if (note is not null)
                        {
                            note.SetPinned(true);
                            Log.Write($"glass# note pinned={note.IsPinned} topmost={note.Topmost} " +
                                      $"title='{note.Title}'");
                            CaptureScreen("note-pinned.png");
                            note.SetPinned(false);
                            Log.Write($"glass# note unpinned={!note.IsPinned} topmost={note.Topmost}");
                            note.Close();
                        }
                        note = null;
                        // the real thing: the global hotkey, not a direct call
                        PressHotkey();
                        phase = 12;
                        tick = 0;
                        break;
                    }

                    case 12:
                    {
                        if (tick < 8) break;
                        Log.Write($"glass# hotkey open={host.IsSpotlightOpen}");
                        if (!host.IsSpotlightOpen) host.ShowSpotlight();
                        PressHotkey();
                        phase = 13;
                        tick = 0;
                        break;
                    }

                    case 13:
                    {
                        if (tick < 12) break;
                        Log.Write($"glass# hotkey toggled closed={!host.IsSpotlightOpen}");
                        // a day opened from the centred card must stay usable once the backdrop goes
                        host.CloseEditor();
                        host.ShowSpotlight();
                        phase = 14;
                        tick = 0;
                        break;
                    }

                    case 14:
                    {
                        if (tick < 8) break;
                        var spotlight = host.SpotlightWindow;
                        if (spotlight is null || !spotlight.IsVisible)
                        {
                            Log.Write("glass# no spotlight card to open a day from");
                            timer.Stop();
                            Finish();
                            break;
                        }
                        host.OpenDay(DateOnly.FromDateTime(DateTime.Today), spotlight, toggle: false);
                        phase = 15;
                        tick = 0;
                        break;
                    }

                    case 15:
                    {
                        if (tick < 10) break;
                        editor = host.EditorWindow;
                        Log.Write($"glass# editor from spotlight open={editor?.IsVisible} " +
                                  $"topmost={editor?.Topmost}");
                        host.HideSpotlight();
                        phase = 16;
                        tick = 0;
                        break;
                    }

                    case 16:
                    {
                        if (tick < 20) break;
                        editor = host.EditorWindow;
                        Log.Write($"glass# after spotlight closed editorOpen={editor?.IsVisible} " +
                                  $"topmost={editor?.Topmost} owner={editor?.Owner is not null}");
                        timer.Stop();
                        Finish();
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("glass# failed: " + ex);
                timer.Stop();
                Finish();
            }
        };

        timer.Start();
        return;

        void Finish()
        {
            try
            {
                StopFrames();
                note?.Close();
                host.CloseEditor();
                settings.HasEditorPos = hasEditor;
                settings.EditorX = ex;
                settings.EditorY = ey;
                settings.HasBacklogPos = hasBacklog;
                settings.BacklogX = bx;
                settings.BacklogY = by;
                settings.HasPosition = hasPos;
                settings.OffsetX = ox;
                settings.OffsetY = oy;
                SettingsService.Save(settings);
                if (hasPos) host.ForceRebuild();
                host.SetWidgetVisible(showWidget);
                Native.SetCursorPos(originalCursor.X, originalCursor.Y);
                if (foreground != IntPtr.Zero) Native.SetForegroundWindow(foreground);
                Log.Write($"glass# restored offsets={ox},{oy} showWidget={showWidget}");
                Log.Write("glass# done");
            }
            catch (Exception ex2)
            {
                Log.Write("glass# restore failed: " + ex2);
            }
            done();
        }
    }

    private static void PressHotkey()
    {
        Native.keybd_event((byte)Native.VK_CONTROL, 0, 0, IntPtr.Zero);
        Native.keybd_event((byte)Native.VK_OEM_3, 0, 0, IntPtr.Zero);
        Native.keybd_event((byte)Native.VK_OEM_3, 0, Native.KEYEVENTF_KEYUP, IntPtr.Zero);
        Native.keybd_event((byte)Native.VK_CONTROL, 0, Native.KEYEVENTF_KEYUP, IntPtr.Zero);
    }

    private static void LogSpotlight(CalendarHost host)
    {
        if (host.Windows.Count == 0) return;
        var monitor = ScreenUtil.MonitorAt(0, 0);
        Log.Write($"glass# monitor=[{monitor.Bounds.Left},{monitor.Bounds.Top} " +
                  $"{monitor.Bounds.Width}x{monitor.Bounds.Height}] work=[{monitor.Work.Left},{monitor.Work.Top} " +
                  $"{monitor.Work.Width}x{monitor.Work.Height}]");
        Log.Write("glass# layout " + host.DescribeLayout());
    }

    private static string Stats(List<double> frames)
    {
        if (frames.Count == 0) return "no frames";
        var sorted = frames.OrderBy(f => f).ToList();
        double p50 = sorted[sorted.Count / 2];
        int at = Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95));
        return $"p50={p50:F1}ms p95={sorted[at]:F1}ms max={sorted[^1]:F1}ms";
    }

    private static string Describe(Brush? brush) => brush switch
    {
        ImageBrush image => $"image {image.ImageSource?.Width:F0}x{image.ImageSource?.Height:F0} " +
                            $"viewbox={image.Viewbox}",
        SolidColorBrush solid => "solid " + solid.Color,
        null => "none",
        _ => brush.GetType().Name
    };

    private static Native.POINT? HeaderPoint(CalendarWindow window)
    {
        Native.GetWindowRect(window.Handle, out var rect);
        double dpi = VisualTreeHelper.GetDpi(window).DpiScaleX;
        if (dpi <= 0) dpi = 1;
        for (int y = rect.Top + (int)(40 * dpi); y <= rect.Top + (int)(50 * dpi); y += 3)
        {
            for (int x = rect.Left + (int)(46 * dpi); x <= rect.Right - (int)(130 * dpi); x += 5)
            {
                var p = new Native.POINT { X = x, Y = y };
                if (Native.WindowFromPoint(p) == window.Handle) return p;
            }
        }
        return null;
    }

    private static void CaptureScreen(string name)
    {
        var monitor = ScreenUtil.MonitorAt(0, 0);
        int w = monitor.Bounds.Width, h = monitor.Bounds.Height;
        if (w <= 0 || h <= 0) return;
        var path = Path.Combine(OutDir, name);
        Native.CaptureScreen(monitor.Bounds.Left, monitor.Bounds.Top, w, h, path);
        Log.Write($"glass# captured {path} ({w}x{h})");
    }
}
