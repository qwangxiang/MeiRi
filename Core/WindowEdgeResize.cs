using System;
using System.Windows;
using System.Windows.Media;
using MeiRi.Interop;

namespace MeiRi;

/// <summary>Which edges of a window a drag is allowed to move.</summary>
[Flags]
public enum ResizeEdge
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
}

/// <summary>
/// Drags one edge or corner of a borderless window to resize it. Like <see cref="WindowMover"/>
/// it measures in physical screen pixels and recomputes the whole rectangle from where the drag
/// started on every update: a pointer at 1 kHz then never accumulates rounding error, and the edge
/// opposite to the dragged one stays exactly where it was.
/// </summary>
public sealed class WindowEdgeResize
{
    private Window? _window;
    private ResizeEdge _edge;
    private Native.RECT _startRect;
    private Native.POINT _startCursor;
    private double _scaleX = 1;
    private double _scaleY = 1;

    public double MinWidth { get; set; } = 300;
    public double MinHeight { get; set; } = 190;
    public double MaxWidth { get; set; } = double.PositiveInfinity;
    public double MaxHeight { get; set; } = double.PositiveInfinity;

    public bool Active => _edge != ResizeEdge.None;

    public void Begin(Window window, ResizeEdge edge)
    {
        if (edge == ResizeEdge.None) return;
        _window = window;
        _edge = edge;
        Native.GetWindowRect(WindowEffects.Handle(window), out _startRect);
        Native.GetCursorPos(out _startCursor);
        var dpi = VisualTreeHelper.GetDpi(window);
        _scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
        _scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
    }

    public void Update()
    {
        if (!Active || _window is null) return;
        if (!Native.GetCursorPos(out var cursor)) return;

        int minW = Math.Max(1, (int)Math.Round(MinWidth * _scaleX));
        int minH = Math.Max(1, (int)Math.Round(MinHeight * _scaleY));
        int maxW = double.IsPositiveInfinity(MaxWidth)
            ? int.MaxValue / 4
            : Math.Max(minW, (int)Math.Round(MaxWidth * _scaleX));
        int maxH = double.IsPositiveInfinity(MaxHeight)
            ? int.MaxValue / 4
            : Math.Max(minH, (int)Math.Round(MaxHeight * _scaleY));

        int dx = cursor.X - _startCursor.X;
        int dy = cursor.Y - _startCursor.Y;

        int left = _startRect.Left;
        int top = _startRect.Top;
        int right = _startRect.Right;
        int bottom = _startRect.Bottom;

        // the opposite edge never moves, so the dragged one is clamped against it
        if ((_edge & ResizeEdge.Left) != 0)
            left = Math.Clamp(_startRect.Left + dx, _startRect.Right - maxW, _startRect.Right - minW);
        if ((_edge & ResizeEdge.Right) != 0)
            right = Math.Clamp(_startRect.Right + dx, _startRect.Left + minW, _startRect.Left + maxW);
        if ((_edge & ResizeEdge.Top) != 0)
            top = Math.Clamp(_startRect.Top + dy, _startRect.Bottom - maxH, _startRect.Bottom - minH);
        if ((_edge & ResizeEdge.Bottom) != 0)
            bottom = Math.Clamp(_startRect.Bottom + dy, _startRect.Top + minH, _startRect.Top + maxH);

        int width = right - left;
        int height = bottom - top;

        // the logical size has to follow, or the next layout pass would put the window back to its
        // old Width/Height and fight the drag
        _window.Width = width / _scaleX;
        _window.Height = height / _scaleY;
        WindowEffects.SetPhysicalRect(_window, left, top, width, height);

        // The new size invalidates the text views inside the window, and WPF queues a caret update
        // at Input priority — above layout. If that update runs while a view is still unformatted,
        // TextBoxView.GetFormattedLine hits Environment.FailFast and the whole process dies with
        // "不可恢复的系统错误" (COR_E_FAILFAST, 0x80131623). Formatting here, inside the same frame,
        // leaves every view valid before the queued update can get its turn.
        _window.UpdateLayout();
    }

    public void End()
    {
        _edge = ResizeEdge.None;
        _window = null;
    }
}
