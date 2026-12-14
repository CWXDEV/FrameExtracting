using System;
using System.IO;
using Avalonia.Interactivity;
using FrameExtracting.App.Shortcuts;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private WindowsShortcuts? _shortcuts;
    private ShortcutAction? _recordingShortcut;
    private string[] _shortcutPreferences = ["Ctrl+Shift+F9", "Ctrl+Shift+F10"];

    private static string ShortcutFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameExtracting", "shortcuts.txt");

    private void InitializeShortcuts()
    {
        if (_shortcuts is not null || !OperatingSystem.IsWindows() || _backend is null ||
            TryGetPlatformHandle() is not { Handle: var handle })
        {
            return;
        }

        _shortcuts = new WindowsShortcuts(this, handle, RunShortcut);
        Closed += (_, _) => _shortcuts.Dispose();
        Deactivated += (_, _) =>
        {
            if (!_shortcuts.CaptureIsComplete)
            {
                CancelShortcutCapture();
            }
        };
        ShortcutsSectionToggle.IsCheckedChanged += (_, _) =>
        {
            if (ShortcutsSectionToggle.IsChecked == true) CancelShortcutCapture();
        };
        ShortcutsPanel.IsVisible = true;
        try
        {
            if (File.Exists(ShortcutFile) && File.ReadAllLines(ShortcutFile) is { Length: 2 } lines)
            {
                _shortcutPreferences = lines;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        UpdateShortcutButtons();
        if (!_shortcuts.IsAvailable)
        {
            RecordingShortcut.IsEnabled = ReplayShortcut.IsEnabled = false;
            ShortcutStatus.Text = "Windows keyboard input is unavailable.";
            return;
        }

        var recordingAvailable = ShortcutGesture.TryParse(_shortcutPreferences[0], out var recording) &&
                                 _shortcuts.TrySet(ShortcutAction.Record, recording);
        var replayAvailable = ShortcutGesture.TryParse(_shortcutPreferences[1], out var replay) &&
                              _shortcuts.TrySet(ShortcutAction.SaveReplay, replay);
        ShortcutStatus.Text = (recordingAvailable, replayAvailable) switch
        {
            (false, false) => "Recording and replay shortcuts are unavailable. Choose different shortcuts.",
            (false, true) => "The recording shortcut is unavailable. Choose a different shortcut.",
            (true, false) => "The replay shortcut is unavailable. Choose a different shortcut.",
            _ => ""
        };
    }

    private void RecordRecordingShortcut(object? sender, RoutedEventArgs args) =>
        RecordShortcut(ShortcutAction.Record);

    private void RecordReplayShortcut(object? sender, RoutedEventArgs args) =>
        RecordShortcut(ShortcutAction.SaveReplay);

    private void ClearRecordingShortcut(object? sender, RoutedEventArgs args) =>
        ApplyShortcut(ShortcutAction.Record, null);

    private void ClearReplayShortcut(object? sender, RoutedEventArgs args) =>
        ApplyShortcut(ShortcutAction.SaveReplay, null);

    private void RecordShortcut(ShortcutAction action)
    {
        if (_shortcuts is not { IsAvailable: true })
        {
            return;
        }

        if (_recordingShortcut == action)
        {
            CancelShortcutCapture();
            return;
        }

        _recordingShortcut = action;
        _shortcuts.BeginCapture(gesture => ApplyShortcut(action, gesture));
        UpdateShortcutButtons();
        ShortcutStatus.Text = "Press a key or hold a combination, then release.";
    }

    private void CancelShortcutCapture()
    {
        if (_recordingShortcut is null)
        {
            return;
        }

        _shortcuts?.CancelCapture();
        _recordingShortcut = null;
        UpdateShortcutButtons();
        ShortcutStatus.Text = "";
    }

    private void UpdateShortcutButtons()
    {
        RecordingShortcut.Content = ShortcutButtonText(ShortcutAction.Record);
        ReplayShortcut.Content = ShortcutButtonText(ShortcutAction.SaveReplay);
    }

    private string ShortcutButtonText(ShortcutAction action)
    {
        if (_recordingShortcut == action)
        {
            return "Cancel";
        }

        return ShortcutGesture.TryParse(_shortcutPreferences[(int)action], out var gesture)
            ? gesture?.Format(WindowsShortcuts.KeyName) ?? "Set shortcut"
            : "Set shortcut";
    }

    private void ApplyShortcut(ShortcutAction action, ShortcutGesture? gesture)
    {
        CancelShortcutCapture();
        if (_shortcuts is null)
        {
            return;
        }

        if (!_shortcuts.TrySet(action, gesture))
        {
            ShortcutStatus.Text = "That combination already has a shortcut in FrameExtracting.";
            return;
        }

        _shortcutPreferences[(int)action] = gesture?.ToPreference() ?? "Off";
        UpdateShortcutButtons();
        var path = ShortcutFile;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(temp, _shortcutPreferences);
            File.Move(temp, path, overwrite: true);
            ShortcutStatus.Text = gesture is null ? "Shortcut cleared" : "Shortcut saved";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShortcutStatus.Text = "Shortcut active for this session. The preference could not be saved.";
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async void RunShortcut(ShortcutAction action)
    {
        if (_closing || _pickingFolder || _recordingShortcut is not null)
        {
            return;
        }

        switch (action)
        {
            case ShortcutAction.Record when RecordingButton.IsEnabled:
                ToggleRecording(null, new RoutedEventArgs());
                break;
            case ShortcutAction.SaveReplay when _replay is { } replay && replay.Available > TimeSpan.Zero:
                await SaveReplayAsync(fromShortcut: true);
                break;
        }
    }
}
