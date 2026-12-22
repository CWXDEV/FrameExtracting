using System;
using System.Collections.Generic;

namespace FrameExtracting.App.Recording.Replay;

// All replay times are 100-nanosecond ticks of the system performance counter, so video and audio packets,
// the save request and the age limit can be compared directly.

// What a decoder needs to know about the video. `Config` is the content of the MP4 codec configuration box.
internal sealed record VideoFormat(VideoCodec Codec, int Width, int Height, byte[] Config)
{
    public bool Matches(VideoFormat other) => Codec == other.Codec && Width == other.Width &&
        Height == other.Height && Config.AsSpan().SequenceEqual(other.Config);
}

internal enum AudioTrack { Main, Microphone }

// One AAC frame of `ReplayAudio.FrameSamples` samples.
internal readonly record struct AudioPacket(AudioTrack Track, long Time, byte[] Data);

internal static class ReplayAudio
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int FrameSamples = 1024;
    public const int BytesPerSecond = 20000;
    public static readonly long FrameTicks = ToTicks(FrameSamples);

    public static long ToTicks(long samples) => (long)((Int128)samples * TimeSpan.TicksPerSecond / SampleRate);
    public static long ToSamples(long ticks) =>
        (long)Math.Round((decimal)ticks * SampleRate / TimeSpan.TicksPerSecond);
}

// One encoded video frame inside its group's payload.
internal readonly record struct VideoSample(long Time, int Offset, int Size);

// A video frame that belongs to a clip.
internal readonly record struct ClipFrame(int Group, VideoSample Sample);

// Exactly the footage of [Start, End). `Frames` begins with a keyframe; the first `Preroll` frames are older than
// Start and only there so the decoder can build the first visible one.
internal sealed record ReplayClip(string Program, VideoFormat Format, long Start, long End,
    IReadOnlyList<ReplayGroup> Groups, IReadOnlyList<ClipFrame> Frames, int Preroll,
    IReadOnlyList<AudioPacket>[] Audio);
