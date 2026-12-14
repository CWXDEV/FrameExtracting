using System;
using System.IO;
using System.Linq;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using FrameExtracting.App.Recording;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private readonly string _capturePreferencesPath;
    private readonly DispatcherTimer _capturePreferencesTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private CaptureSourcePreference? _preferredSource;
    private bool _refreshingSources;
    private bool _replayEnabledPreference;

    private void RestoreCapturePreferences(CapturePreferences preferences)
    {
        _preferredSource = preferences.Source;
        _replayEnabledPreference = preferences.ReplayEnabled;
        if (GetSavedFolder(preferences.OutputFolder) is { } outputFolder)
        {
            SetOutputFolder(outputFolder);
        }

        if (GetSavedFolder(preferences.ReplayFolder) is { } replayFolder && !IsSameFolder(replayFolder, _outputFolder))
        {
            SetReplayFolder(replayFolder);
        }
        else if (IsSameFolder(_replayFolder, _outputFolder))
        {
            SetReplayFolder(Path.Combine(Path.GetDirectoryName(_replayFolder)!, "ReplayBuffer"));
        }

        VideoCodecPicker.SelectedItem = _backend!.VideoCodecs.FirstOrDefault(choice => choice.Codec == preferences.Codec)
            ?? _backend.VideoCodecs[0];
        FrameRate.SelectedIndex = preferences.FramesPerSecond == 30 ? 1 : 0;
        VideoBitrate.Value = Math.Clamp(preferences.BitrateMbps, 1, 200);
        CaptureResolutionPicker.SelectedIndex = preferences.UseSourceResolution ? 1 : 0;
        DesktopAudio.IsChecked = preferences.DesktopAudio;
        Microphone.IsChecked = preferences.Microphone;
        MicrophoneVolume.Value = Math.Clamp(preferences.MicrophoneVolume, 0, 200);
        UpdateMicrophoneVolumeLabel();
        SeparateMicrophoneTrack.IsChecked = preferences.SeparateMicrophoneTrack;
        CaptureIndicatorToggle.IsChecked = preferences.ShowIndicator;
        ShowNotificationsToggle.IsChecked = preferences.ShowNotifications;
        NotificationSoundToggle.IsChecked = preferences.NotificationSound;
        NotificationPositionPicker.SelectedIndex = Enum.IsDefined(preferences.NotificationPosition) ? (int)preferences.NotificationPosition : 0;
        ReplaySeconds.Value = Math.Clamp(preferences.ReplaySeconds, 5, 1200);
        // Settings from before VRAM storage only have UseDiskReplay.
        ReplayStorage.SelectedIndex = (int)(preferences.ReplayStorage
            ?? (preferences.UseDiskReplay ? ReplayStorageKind.Disk : ReplayStorageKind.Memory));
        SeparateReplayToggle.IsChecked = preferences.SeparateReplayByWindow;
        StartAsAdministratorToggle.IsChecked = preferences.StartAsAdministrator;
        foreach (var (name, toggle) in SectionToggles)
        {
            toggle.IsChecked = preferences.CollapsedSections?.Contains(name) == true;
        }
    }

    // Keys are stored in the settings file, so keep them stable when headings change.
    private (string Name, ToggleButton Toggle)[] SectionToggles =>
    [
        ("Recording", RecordingSectionToggle),
        ("Replay", ReplaySectionToggle),
        ("Notifications", NotificationsSectionToggle),
        ("CaptureSettings", CaptureSettingsSectionToggle),
        ("Audio", AudioSectionToggle),
        ("Folders", FoldersSectionToggle),
        ("Windows", WindowsSectionToggle),
        ("Shortcuts", ShortcutsSectionToggle),
        ("Updates", UpdatesSectionToggle)
    ];

    private void UpdateMicrophoneVolumeLabel() => MicrophoneVolumeLabel.Text = $"{SelectedMicrophoneVolume}%";

    private static string? GetSavedFolder(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException) { return null; }
    }

    private void TrackCapturePreferences()
    {
        _capturePreferencesTimer.Tick += (_, _) => SaveCapturePreferences();
        SourcePicker.SelectionChanged += (_, _) =>
        {
            if (!_refreshingSources && SourcePicker.SelectedItem is CaptureSource source)
            {
                _preferredSource = CaptureSourcePreference.FromSource(source);
                ScheduleCapturePreferencesSave();
            }
        };
        VideoCodecPicker.SelectionChanged += (_, _) => ScheduleCapturePreferencesSave();
        FrameRate.SelectionChanged += (_, _) => ScheduleCapturePreferencesSave();
        CaptureResolutionPicker.SelectionChanged += (_, _) => ScheduleCapturePreferencesSave();
        ReplayStorage.SelectionChanged += (_, _) => ScheduleCapturePreferencesSave();
        VideoBitrate.ValueChanged += (_, _) => ScheduleCapturePreferencesSave();
        ReplaySeconds.ValueChanged += (_, _) => ScheduleCapturePreferencesSave();
        DesktopAudio.IsCheckedChanged += (_, _) =>
        {
            UpdateControls();
            ScheduleCapturePreferencesSave();
        };
        SeparateMicrophoneTrack.IsCheckedChanged += (_, _) => ScheduleCapturePreferencesSave();
        Microphone.IsCheckedChanged += (_, _) =>
        {
            UpdateControls();
            ScheduleCapturePreferencesSave();
        };
        MicrophoneVolume.ValueChanged += (_, _) =>
        {
            UpdateMicrophoneVolumeLabel();
            ScheduleCapturePreferencesSave();
        };
        CaptureIndicatorToggle.IsCheckedChanged += (_, _) => ScheduleCapturePreferencesSave();
        ShowNotificationsToggle.IsCheckedChanged += (_, _) => ScheduleCapturePreferencesSave();
        NotificationSoundToggle.IsCheckedChanged += (_, _) => ScheduleCapturePreferencesSave();
        NotificationPositionPicker.SelectionChanged += (_, _) => ScheduleCapturePreferencesSave();
        SeparateReplayToggle.IsCheckedChanged += (_, _) => ScheduleCapturePreferencesSave();
        StartAsAdministratorToggle.IsCheckedChanged += (_, _) => SaveCapturePreferences();
        foreach (var (_, toggle) in SectionToggles)
        {
            toggle.IsCheckedChanged += (_, _) => ScheduleCapturePreferencesSave();
        }
        Closed += (_, _) => FlushCapturePreferences();
    }

    internal void FlushCapturePreferences()
    {
        if (_capturePreferencesTimer.IsEnabled)
        {
            SaveCapturePreferences();
        }
    }

    private void ScheduleCapturePreferencesSave()
    {
        _capturePreferencesTimer.Stop();
        _capturePreferencesTimer.Start();
    }

    private bool SaveCapturePreferences()
    {
        _capturePreferencesTimer.Stop();
        var preferences = new CapturePreferences
        {
            Source = _preferredSource,
            Codec = SelectedCodec,
            FramesPerSecond = SelectedFrameRate,
            BitrateMbps = SelectedBitrate,
            UseSourceResolution = CaptureResolutionPicker.SelectedIndex == 1,
            DesktopAudio = DesktopAudio.IsChecked == true,
            Microphone = Microphone.IsChecked == true,
            MicrophoneVolume = SelectedMicrophoneVolume,
            SeparateMicrophoneTrack = SeparateMicrophoneTrack.IsChecked == true,
            ShowIndicator = CaptureIndicatorToggle.IsChecked == true,
            ShowNotifications = ShowNotificationsToggle.IsChecked == true,
            NotificationSound = NotificationSoundToggle.IsChecked == true,
            NotificationPosition = SelectedNotificationPosition,
            ReplaySeconds = (int)(ReplaySeconds.Value ?? 30),
            UseDiskReplay = SelectedReplayStorage == ReplayStorageKind.Disk,
            ReplayStorage = SelectedReplayStorage,
            SeparateReplayByWindow = SeparateReplayToggle.IsChecked == true,
            ReplayEnabled = _replayEnabledPreference,
            StartAsAdministrator = StartAsAdministratorToggle.IsChecked == true,
            CheckForUpdatesOnStartup = CheckForUpdatesOnStartupBox.IsChecked == true,
            OutputFolder = _outputFolder,
            ReplayFolder = _replayFolder,
            CollapsedSections = [.. SectionToggles.Where(section => section.Toggle.IsChecked == true).Select(section => section.Name)]
        };

        var saved = preferences.TrySave(_capturePreferencesPath);
        if (!saved)
        {
            CaptureOptionsStatus.Text = "Could not save capture settings.";
            CaptureOptionsStatus.IsVisible = true;
        }
        return saved;
    }
}
