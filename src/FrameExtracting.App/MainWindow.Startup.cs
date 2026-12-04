using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FrameExtracting.App.Recording;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _restoreReplayTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _syncingStartupOption;

    internal void OpenInTray()
    {
        ShowActivated = false;
        WindowState = WindowState.Minimized;
        Opened += HideOnFirstOpen;
        void HideOnFirstOpen(object? sender, EventArgs args)
        {
            Opened -= HideOnFirstOpen;
            if (!_closing && WindowState == WindowState.Minimized)
            {
                Hide();
            }

            ShowActivated = true;
        }
    }

    private void InitializeStartupOption()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            StartWithWindowsToggle.IsChecked = WindowsStartup.IsEnabled();
            StartWithWindowsToggle.IsCheckedChanged += (_, _) => ChangeStartupOption();
        }
        catch (Exception error) when (IsStartupError(error))
        {
            StartWithWindowsToggle.IsEnabled = false;
            ShowCaptureOptionsStatus("Could not update the Windows startup setting.");
        }
    }

    private void ChangeStartupOption()
    {
        if (_syncingStartupOption || !OperatingSystem.IsWindows())
        {
            return;
        }

        var enabled = StartWithWindowsToggle.IsChecked == true;
        try
        {
            WindowsStartup.SetEnabled(enabled);
        }
        catch (Exception error) when (IsStartupError(error))
        {
            _syncingStartupOption = true;
            StartWithWindowsToggle.IsChecked = !enabled;
            _syncingStartupOption = false;
            ShowCaptureOptionsStatus("Could not update the Windows startup setting.");
        }
    }

    private void AddToStartMenuClick(object? sender, RoutedEventArgs args)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            WindowsStartMenu.AddShortcut();
            ShowCaptureOptionsStatus("Added FrameExtracting to the Start menu.");
        }
        catch (Exception error) when (IsStartupError(error) || error is COMException)
        {
            ShowCaptureOptionsStatus("Could not add FrameExtracting to the Start menu. " + error.Message);
        }
    }

    private static bool IsStartupError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException;

    internal void ShowCaptureOptionsStatus(string message)
    {
        CaptureOptionsStatus.Text = message;
        CaptureOptionsStatus.IsVisible = true;
    }

    private void RestoreReplayOnOpen(object? sender, EventArgs args)
    {
        Opened -= RestoreReplayOnOpen;
        if (!_replayEnabledPreference || _backend is null)
        {
            return;
        }

        _restoreReplayTimer.Tick += (_, _) => TryRestoreReplay();
        _restoreReplayTimer.Start();
        Dispatcher.UIThread.Post(TryRestoreReplay, DispatcherPriority.Background);
    }

    private void TryRestoreReplay()
    {
        if (!_restoreReplayTimer.IsEnabled || _closing || _recordingRequested || _replay is not null || _backend is null)
        {
            return;
        }

        RefreshSources(this, new RoutedEventArgs());
        if (SourcePicker.SelectedItem is CaptureSource source)
        {
            _restoreReplayTimer.Stop();
            _replayRun = RunReplayAsync(GetRecordingOptions(source), restoring: true);
            return;
        }

        ReplayStatus.Text = "Waiting for a capture source…";
        UpdateControls();
    }

    private void RememberReplayEnabled(bool enabled)
    {
        _replayEnabledPreference = enabled;
        SaveCapturePreferences();
    }
}
