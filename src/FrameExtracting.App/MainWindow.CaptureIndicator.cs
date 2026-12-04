using System;
using System.Diagnostics;
using Avalonia.Interactivity;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private WindowsCaptureIndicator? _captureIndicator;

    private void UpdateCaptureIndicator()
    {
        var recording = !_stoppingRecording && _session?.Started.IsCompletedSuccessfully == true;
        var replay = !_recordingRequested && !_stoppingReplay && _replay is not null;
        if (_closing || CaptureIndicatorToggle.IsChecked != true || (!recording && !replay))
        {
            _captureIndicator?.Close();
            _captureIndicator = null;
            return;
        }

        _captureIndicator ??= WindowsCaptureIndicator.TryCreate();
        if (_captureIndicator is { } indicator)
        {
            indicator.ShowCapture(recording);
        }
        else
        {
            CaptureIndicatorToggle.IsChecked = false;
            CaptureOptionsStatus.Text = "Windows could not exclude the indicator from the capture.";
            CaptureOptionsStatus.IsVisible = true;
        }
    }

    private void OpenBorderSettings(object? sender, RoutedEventArgs args)
    {
        try
        {
            using var settings = Process.Start(new ProcessStartInfo("ms-settings:privacy-graphicscapturewithoutborder")
            {
                UseShellExecute = true
            });
            CaptureOptionsStatus.IsVisible = false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            CaptureOptionsStatus.Text = "Open Screenshot borders in Windows privacy settings.";
            CaptureOptionsStatus.IsVisible = true;
        }
    }
}
