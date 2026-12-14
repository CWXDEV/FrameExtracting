using System;
using System.IO;
using System.Text.Json;
using FrameExtracting.App.Recording;

namespace FrameExtracting.App;

internal sealed record CaptureSourcePreference(CaptureSourceKind Kind, string Key)
{
    public static CaptureSourcePreference FromSource(CaptureSource source) =>
        new(source.Kind, source.Kind == CaptureSourceKind.Window ? source.Name : source.Id);
}

internal sealed record CapturePreferences
{
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameExtracting", "capture-settings.json");

    public CaptureSourcePreference? Source { get; init; }
    public VideoCodec Codec { get; init; }
    public int FramesPerSecond { get; init; } = 60;
    public int BitrateMbps { get; init; } = 12;
    public bool UseSourceResolution { get; init; }
    public bool DesktopAudio { get; init; } = true;
    public bool Microphone { get; init; }
    public int MicrophoneVolume { get; init; } = 100;
    public bool SeparateMicrophoneTrack { get; init; }
    public bool ShowIndicator { get; init; }
    public bool ShowNotifications { get; init; } = true;
    public bool NotificationSound { get; init; } = true;
    public NotificationPosition NotificationPosition { get; init; }
    public int ReplaySeconds { get; init; } = 30;
    public bool UseDiskReplay { get; init; }
    public ReplayStorageKind? ReplayStorage { get; init; }
    public bool SeparateReplayByWindow { get; init; }
    public bool ReplayEnabled { get; init; }
    public bool StartAsAdministrator { get; init; }
    public bool CheckForUpdatesOnStartup { get; init; }
    public string? OutputFolder { get; init; }
    public string? ReplayFolder { get; init; }
    public string[] CollapsedSections { get; init; } = [];

    public static CapturePreferences Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<CapturePreferences>(file) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public bool TrySave(string path)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = File.Create(temp))
            {
                JsonSerializer.Serialize(file, this);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }
    }
}
