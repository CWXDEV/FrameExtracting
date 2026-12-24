using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;
using Path = System.IO.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace FrameExtracting.App;

internal enum NotificationKind
{
    Saved,
    Warning
}

// Saved by number in the settings file: append new values only.
internal enum NotificationPosition
{
    BottomRight,
    TopRight,
    BottomLeft,
    TopLeft
}

// The app's own notification: a small card in the corner of the primary screen.
// It never takes focus, so a game keeps keyboard input while it shows.
internal sealed class NotificationOverlay : Window
{
    private const double CardWidth = 380;
    private const double CardHeight = 88;
    private const uint NoActivate = 0x08000000;
    private const uint ToolWindow = 0x00000080;
    private const uint ExcludeFromCapture = 0x00000011;
    private const int CornerPreference = 33;
    private const int RoundCorners = 2;

    private static readonly IBrush SavedAccent = new SolidColorBrush(Color.Parse("#5FC9BC"));
    private static readonly IBrush WarningAccent = new SolidColorBrush(Color.Parse("#F0BE5E"));
    private static readonly IBrush Text = new SolidColorBrush(Color.Parse("#EDEEF0"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#989CA6"));

    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = new()
    {
        Foreground = Text,
        FontSize = 14,
        FontWeight = FontWeight.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock _details = new()
    {
        Foreground = Muted,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 2
    };
    private readonly Button _openButton = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Padding = new Thickness(12, 6),
        CornerRadius = new CornerRadius(6),
        FontWeight = FontWeight.SemiBold,
        Background = new SolidColorBrush(Color.Parse("#1A3330")),
        BorderBrush = new SolidColorBrush(Color.Parse("#2C5450")),
        BorderThickness = new Thickness(1),
        Foreground = SavedAccent
    };
    private string? _folder;
    private Action? _open;

    public NotificationOverlay()
    {
        Win32Properties.AddWindowStylesCallback(this, (style, extended) =>
            (style, extended | NoActivate | ToolWindow));

        Width = CardWidth;
        Height = CardHeight;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowDecorations = WindowDecorations.None;
        Background = new SolidColorBrush(Color.Parse("#1E2024"));
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, sans-serif");

        var text = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _dot, _title } },
                _details
            }
        };
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        layout.Children.Add(text);
        Grid.SetColumn(_openButton, 1);
        layout.Children.Add(_openButton);

        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#30333A")),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12),
            Child = layout
        };

        _openButton.Click += (_, _) =>
        {
            Hide();
            if (_open is { } open) open();
            else OpenFolder(_folder);
        };
        _hideTimer.Tick += (_, _) => Hide();
        PointerEntered += (_, _) => _hideTimer.Stop();
        PointerExited += (_, _) => _hideTimer.Start();
        PointerPressed += (_, args) =>
        {
            if (args.Source is not Visual source || !_openButton.IsVisualAncestorOf(source))
            {
                Hide();
                _open?.Invoke();
            }
        };
    }

    // With an open action, a click anywhere on the card runs it. Otherwise only the button opens the folder.
    public void ShowNotification(string title, string details, string? folder, NotificationKind kind,
        NotificationPosition position, Action? open = null)
    {
        _title.Text = title;
        _details.Text = details;
        _folder = folder;
        _open = open;
        _openButton.Content = open is null ? "Open folder" : "Open";
        _openButton.IsVisible = open is not null || folder is not null;
        _dot.Fill = kind == NotificationKind.Warning ? WarningAccent : SavedAccent;

        if (Screens.Primary is { } screen)
        {
            var area = screen.WorkingArea;
            var margin = (int)Math.Round(16 * screen.Scaling);
            var width = (int)Math.Ceiling(CardWidth * screen.Scaling);
            var height = (int)Math.Ceiling(CardHeight * screen.Scaling);
            // The capture indicator sits in the top-right corner, so a top-right card goes below it.
            var indicatorGap = (int)Math.Round(48 * screen.Scaling);
            var left = position is NotificationPosition.BottomLeft or NotificationPosition.TopLeft;
            var x = left ? area.X + margin : area.Right - width - margin;
            var y = position switch
            {
                NotificationPosition.TopRight => area.Y + margin + indicatorGap,
                NotificationPosition.TopLeft => area.Y + margin,
                _ => area.Bottom - height - margin
            };
            Position = new PixelPoint(x, y);
        }

        if (!IsVisible)
        {
            Show();
            if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } platform)
            {
                // Keep the card out of recordings, and round it like other Windows 11 surfaces.
                SetWindowDisplayAffinity(platform.Handle, ExcludeFromCapture);
                var corners = RoundCorners;
                DwmSetWindowAttribute(platform.Handle, CornerPreference, ref corners, sizeof(int));
            }
        }

        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private static void OpenFolder(string? folder)
    {
        if (folder is null || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var process = Process.Start(new ProcessStartInfo(explorer) { ArgumentList = { folder } });
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
