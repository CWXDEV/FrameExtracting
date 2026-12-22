using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording;

// Settings files store these as numbers, so keep them.
// The source list offers displays and the active window. Window is what the active window resolves to.
internal enum CaptureSourceKind { Display = 0, Window = 1, ActiveWindow = 2 }

internal sealed record CaptureSource(string Name, CaptureSourceKind Kind, string Id)
{
    public override string ToString() => Name;
}

internal enum VideoCodec { H264, Hevc, Av1 }

internal sealed record VideoCodecChoice(VideoCodec Codec, string Name)
{
    public override string ToString() => Name;
}

internal sealed record RecordingOptions(CaptureSource Source, int FramesPerSecond, bool DesktopAudio, bool Microphone,
    VideoCodec Codec = VideoCodec.H264, bool UseSourceResolution = false, int BitrateMbps = 12,
    int MicrophoneVolumePercent = 100, bool SeparateMicrophoneTrack = false)
{
    // The video size for a source: its own shape, so there are no black bars, and at most 1080 pixels on the short
    // side unless the source resolution is wanted.
    public (int Width, int Height) GetVideoSize(int sourceWidth, int sourceHeight)
    {
        var scale = UseSourceResolution ? 1 : Math.Min(1, 1080.0 / Math.Min(sourceWidth, sourceHeight));
        // Hardware AV1 can show its eight-pixel width padding as green pixels in the clip.
        var align = Codec == VideoCodec.Av1 ? 8 : 2;
        return (Math.Max(128, (int)Math.Round(sourceWidth * scale) / align * align),
            Math.Max(128, (int)Math.Round(sourceHeight * scale) / 2 * 2));
    }
}

internal interface IRecordingBackend
{
    IReadOnlyList<VideoCodecChoice> VideoCodecs { get; }
    IReadOnlyList<CaptureSource> GetSources();
    IRecordingSession Start(RecordingOptions options, string outputFolder);
    IReplaySession StartReplay(RecordingOptions options, ReplayOptions replay);
}

internal interface IRecordingSession
{
    Task Started { get; }
    Task<string> Completion { get; }
    void Stop();
}

internal enum ReplayStorageKind { Memory, Disk, Gpu }

internal sealed record ReplayOptions(TimeSpan Duration, ReplayStorageKind Storage, string DiskFolder);

internal interface IReplaySession
{
    TimeSpan Available { get; }
    string? StorageNotice { get; }
    Task Started { get; }
    Task Completion { get; }
    // Returns the path of the finished clip.
    Task<string> SaveAsync(string folder);
    void Stop();
}
