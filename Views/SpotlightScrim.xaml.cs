using System;
using System.Windows;
using System.Windows.Media;
using MeiRi.Interop;

namespace MeiRi.Views;

/// <summary>
/// The full-screen backdrop behind the hotkey calendar: one opaque window per monitor holding a
/// blurred, veiled copy of that monitor's desktop.
/// <para>
/// Two deliberate choices. It is <em>not</em> a layered window, because an opaque window is
/// composited by the system and the blur costs nothing while it is up — only the small calendar
/// card above it re-renders per frame. And it does not fade: the window covers the whole screen,
/// so every frame of an opacity animation would repaint eight million pixels (measured: ~40 ms a
/// frame). The card's own fade is what the eye follows anyway.
/// </para>
/// </summary>
public partial class SpotlightScrim : Window
{
    public SpotlightScrim()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowEffects.MakeToolWindow(this);
    }

    /// <summary>Raised when the user clicks the blurred part of the screen.</summary>
    public event Action? Dismissed;

    /// <summary>Stretches the window over one monitor, in physical pixels.</summary>
    public void Cover(Native.RECT bounds)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale <= 0) scale = 1;
        Width = Math.Max(1, bounds.Width / scale);
        Height = Math.Max(1, bounds.Height / scale);
        WindowEffects.SetPhysicalRect(this, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
    }

    public void SetBackdrop(Brush brush) => Backdrop.Fill = brush;

    private void Root_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        Dismissed?.Invoke();
    }
}
