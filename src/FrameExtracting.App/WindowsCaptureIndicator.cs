using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace FrameExtracting.App;

internal sealed class WindowsCaptureIndicator : Window
{
    private const double IndicatorWidth = 136;
    private const double IndicatorHeight = 32;
    private const uint NoActivate = 0x08000000;
    private const uint Layered = 0x00080000;
    private const uint ClickThrough = 0x00000020;
    private const uint ToolWindow = 0x00000080;
    private const uint Alpha = 0x00000002;
    private const uint ExcludeFromCapture = 0x00000011;

    private static readonly IBrush RecordingDot = new SolidColorBrush(Color.Parse("#FF6669"));
    private static readonly IBrush ReplayDot = new SolidColorBrush(Color.Parse("#71D1ED"));
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _label = new() { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };

    private WindowsCaptureIndicator()
    {
        Win32Properties.AddWindowStylesCallback(this, (style, extended) =>
            (style, extended | NoActivate | Layered | ClickThrough | ToolWindow));

        Width = IndicatorWidth;
        Height = IndicatorHeight;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowDecorations = WindowDecorations.None;
        Background = new SolidColorBrush(Color.Parse("#182334"));
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8,
            Children = { _dot, _label }
        };
    }

    public static WindowsCaptureIndicator? TryCreate()
    {
        var indicator = new WindowsCaptureIndicator();
        if (indicator.TryGetPlatformHandle() is { } platform &&
            SetLayeredWindowAttributes(platform.Handle, 0, byte.MaxValue, Alpha) &&
            SetWindowDisplayAffinity(platform.Handle, ExcludeFromCapture))
        {
            return indicator;
        }

        indicator.Close();
        return null;
    }

    public void ShowCapture(bool recording)
    {
        _dot.Fill = recording ? RecordingDot : ReplayDot;
        _label.Text = recording ? "Recording" : "Replay enabled";
        if (!IsVisible && Screens.Primary is { } screen)
        {
            var area = screen.WorkingArea;
            var margin = (int)Math.Round(16 * screen.Scaling);
            Position = new PixelPoint(area.Right - (int)Math.Ceiling(IndicatorWidth * screen.Scaling) - margin,
                area.Y + margin);
            Show();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
}
