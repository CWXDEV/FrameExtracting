using System;
using System.Diagnostics;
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
            WindowsStartup.Repair();
            StartWithWindowsToggle.IsChecked = WindowsStartup.IsEnabled();
            StartWithWindowsToggle.IsCheckedChanged += (_, _) => ChangeStartupOption();
            WarnIfStartupBlocked();
            Activated += (_, _) => SyncStartupOption();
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
            WarnIfStartupBlocked();
        }
        catch (Exception error) when (IsStartupError(error))
        {
            _syncingStartupOption = true;
            StartWithWindowsToggle.IsChecked = !enabled;
            _syncingStartupOption = false;
            ShowCaptureOptionsStatus("Could not update the Windows startup setting.");
        }
    }

    // Task Manager can turn the entry off while the app runs: show its current state.
    private void SyncStartupOption()
    {
        if (!OperatingSystem.IsWindows() || !StartWithWindowsToggle.IsEnabled)
        {
            return;
        }

        try
        {
            var enabled = WindowsStartup.IsEnabled();
            if (StartWithWindowsToggle.IsChecked != enabled)
            {
                _syncingStartupOption = true;
                StartWithWindowsToggle.IsChecked = enabled;
                _syncingStartupOption = false;
            }
        }
        catch (Exception error) when (IsStartupError(error))
        {
            Trace.WriteLine(error);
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

    private void WarnIfStartupBlocked()
    {
        if (!OperatingSystem.IsWindows() || StartWithWindowsToggle.IsChecked != true)
        {
            return;
        }

        try
        {
            if (!WindowsStartup.IsBlockedByRunAsAdministrator())
            {
                return;
            }
        }
        catch (Exception error) when (IsStartupError(error))
        {
            Trace.WriteLine(error);
            return;
        }

        const string message = "Windows will not start FrameExtracting at sign-in while \"Run this program as an administrator\" " +
                               "is ticked in FrameExtracting.exe's Properties > Compatibility. Untick it there, including under " +
                               "\"Change settings for all users\", and turn on Start as administrator here instead.";
        AppLog.Warning("Start with Windows is blocked by the Run as administrator compatibility setting");
        ShowCaptureOptionsStatus(message);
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

        _restoreReplayTimer.Start();
        Dispatcher.UIThread.Post(TryRestoreReplay, DispatcherPriority.Background);
    }

    private void TryRestoreReplay()
    {
        if (!_restoreReplayTimer.IsEnabled || _closing || _recordingRequested || _replay is not null || _backend is null)
        {
            return;
        }

        if (!ReplayMayStart())
        {
            ReplayStatus.Text = "Waiting for the Windows desktop…";
            UpdateControls();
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
