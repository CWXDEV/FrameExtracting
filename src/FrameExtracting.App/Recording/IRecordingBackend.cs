using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording;

internal enum CaptureSourceKind { Display, Window, ActiveWindow }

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
    int MicrophoneVolumePercent = 100, bool SeparateMicrophoneTrack = false);

internal interface IRecordingBackend
{
    IReadOnlyList<VideoCodecChoice> VideoCodecs { get; }
    IReadOnlyList<CaptureSource> GetSources();
    CaptureSource ResolveSource(CaptureSource source);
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

internal sealed record ReplayOptions(TimeSpan Duration, ReplayStorageKind Storage, string DiskFolder, bool SeparateByWindow = false);

internal sealed record ReplaySaveResult(IReadOnlyList<string> Paths, int FailedCount = 0, string? Error = null);

internal interface IReplaySession
{
    TimeSpan Available { get; }
    string? StorageNotice { get; }
    Task Started { get; }
    Task Completion { get; }
    Task<ReplaySaveResult> SaveAsync(string folder);
    void Stop();
}
