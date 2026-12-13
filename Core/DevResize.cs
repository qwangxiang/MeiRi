using System;
using System.Windows.Media;
using System.Windows.Threading;
using MeiRi.Interop;
using MeiRi.Services;
using MeiRi.Views;

namespace MeiRi;

/// <summary>
/// Dev-only (<c>MeiRi.exe --resize</c>): drags all eight grips of a note window with synthetic
/// input — the same code path a real mouse takes — and logs the rectangle it ended up with against
/// the one it should have. A grip that is not where it claims to be shows up as <c>ok=False</c>, and
/// a window that not only moves but also jumps in size shows up as a mismatch in <c>got</c>.
/// </summary>
public static class DevResize
{
    private const int Steps = 4;

    // x = -1 left edge, +1 right edge, 0 centre; the same for y. dx/dy are the physical drag.
    private static readonly (string Name, int X, int Y, int Dx, int Dy)[] Cases =
    {
        ("left", -1, 0, -36, 0),
        ("right", +1, 0, +36, 0),
        ("top", 0, -1, 0, -36),
        ("bottom", 0, +1, 0, +36),
        ("topleft", -1, -1, -36, -28),
        ("topright", +1, -1, +36, -28),
        ("bottomleft", -1, +1, -36, +28),
        ("bottomright", +1, +1, +36, +28),
    };

    public static void Run(QuickNoteManager notes, Action done)
    {
        Native.GetCursorPos(out var originalCursor);
        var foreground = Native.GetForegroundWindow();

        var window = notes.OpenAt(760, 200);
        var hwnd = WindowEffects.Handle(window);
        var dpi = VisualTreeHelper.GetDpi(window);
        int inset = Math.Max(4, (int)Math.Round(12 * dpi.DpiScaleX));
        Log.Write($"resize# note rect={Rect()} dpi={dpi.DpiScaleX:F2} inset={inset}");

        int caseIndex = 0;
        int phase = 0;
        int tick = 0;
        int passed = 0;
        var before = default(Native.RECT);
        var settled = default(Native.RECT);
        var press = default(Native.POINT);
        int dx = 0, dy = 0, xSign = 0, ySign = 0;
        string name = string.Empty;

        var timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(14)
        };

        timer.Tick += (_, _) =>
        {
            tick++;
            try
            {
                switch (phase)
                {
                    case 0:
                        if (tick < 8) break;
                        BeginCase();
                        break;

                    case 1:
                        if (tick <= Steps)
                        {
                            double progress = (double)tick / Steps;
                            Native.SetCursorPos(press.X + (int)Math.Round(dx * progress),
                                press.Y + (int)Math.Round(dy * progress));
                            break;
                        }
                        // the last move is delivered as its own message, so the release can arrive
                        // before the window has caught up: wait until the rectangle stops changing
                        Native.GetWindowRect(hwnd, out var held);
                        bool stable = held.Left == settled.Left && held.Top == settled.Top
                                      && held.Width == settled.Width && held.Height == settled.Height;
                        settled = held;
                        if (!stable && tick < Steps + 10) break;
                        Native.mouse_event(Native.MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
                        if (CheckCase()) passed++;
                        phase = 2;
                        tick = 0;
                        break;

                    case 2:
                        if (tick < 4) break;
                        caseIndex++;
                        if (caseIndex >= Cases.Length)
                        {
                            Log.Write($"resize# done sessions={Cases.Length} ok={passed}");
                            timer.Stop();
                            Finish();
                            break;
                        }
                        BeginCase();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Write("resize# failed: " + ex);
                timer.Stop();
                Finish();
            }
        };

        timer.Start();
        return;

        void BeginCase()
        {
            (name, xSign, ySign, dx, dy) = Cases[caseIndex];
            Native.GetWindowRect(hwnd, out before);
            settled = before;
            press = Anchored(before, xSign, ySign);
            Native.SetCursorPos(press.X, press.Y);
            var under = Native.WindowFromPoint(press);
            Native.GetWindowThreadProcessId(under, out uint pid);
            Native.GetWindowRect(under, out var underRect);
            Native.GetCursorPos(out var actual);
            var local = window.PointFromScreen(new System.Windows.Point(press.X, press.Y));
            var hit = window.InputHitTest(local) as System.Windows.DependencyObject;
            string hitName = hit switch
            {
                System.Windows.FrameworkElement fe => $"{fe.GetType().Name}#{fe.Name} tag={fe.Tag}",
                null => "null",
                _ => hit.GetType().Name
            };
            Native.mouse_event(Native.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
            Log.Write($"resize#{name} press={press.X},{press.Y} ours={under == hwnd || pid == Environment.ProcessId} " +
                      $"rect={before.Left},{before.Top} {before.Width}x{before.Height} " +
                      $"same={under == hwnd} cursor={actual.X},{actual.Y} local={local.X:F1},{local.Y:F1} " +
                      $"hit={hitName}");
            phase = 1;
            tick = 0;
        }

        // the press point sits a few physical pixels inside the card, which is where the grips are:
        // the card's own one-pixel border eats the first one, so this has to clear it
        Native.POINT Anchored(Native.RECT r, int sx, int sy) => new(
            sx < 0 ? r.Left + inset + 4 : sx > 0 ? r.Right - inset - 4 : r.Left + r.Width / 2,
            sy < 0 ? r.Top + inset + 4 : sy > 0 ? r.Bottom - inset - 4 : r.Top + r.Height / 2);

        bool CheckCase()
        {
            Native.GetWindowRect(hwnd, out var now);
            int ex = before.Left + (xSign < 0 ? dx : 0);
            int ey = before.Top + (ySign < 0 ? dy : 0);
            int ew = before.Width + xSign * dx;
            int eh = before.Height + ySign * dy;
            bool ok = Near(now.Left, ex) && Near(now.Top, ey) && Near(now.Width, ew) && Near(now.Height, eh);
            Log.Write($"resize#{name} got={now.Left},{now.Top} {now.Width}x{now.Height} " +
                      $"expect={ex},{ey} {ew}x{eh} ok={ok}");
            return ok;
        }

        void Finish()
        {
            try
            {
                window.Close();
                Native.SetCursorPos(originalCursor.X, originalCursor.Y);
                if (foreground != IntPtr.Zero) Native.SetForegroundWindow(foreground);
            }
            catch (Exception ex)
            {
                Log.Write("resize# restore failed: " + ex);
            }
            done();
        }

        string Rect()
        {
            Native.GetWindowRect(hwnd, out var r);
            return $"{r.Left},{r.Top} {r.Width}x{r.Height}";
        }
    }

    /// <summary>One physical pixel of slack: the DIP/device-pixel round trip is not exact.</summary>
    private static bool Near(int actual, int expected) => Math.Abs(actual - expected) <= 2;
}
