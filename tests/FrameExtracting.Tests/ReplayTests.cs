using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FrameExtracting.App.Recording;
using FrameExtracting.App.Recording.Replay;
using Xunit;

namespace FrameExtracting.Tests;

public sealed class ReplayTests : IDisposable
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const int GroupFrames = 30;
    private static readonly VideoFormat Format = new(VideoCodec.Hevc, 64, 64, [1, 2, 3]);
    private readonly string _folder = Directory.CreateTempSubdirectory("fe-tests-").FullName;
    private long _now;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ReplayRing CreateRing(int seconds, ReplayStorageKind storage = ReplayStorageKind.Memory) =>
        new(new ReplayOptions(TimeSpan.FromSeconds(seconds), storage, _folder));

    private ReplayRecorder CreateRecorder(ReplayRing ring) =>
        new(ring, false, () => Volatile.Read(ref _now));

    // 60 frames per second of [from, to) seconds with a keyframe every half second. Each frame's bytes hold its time.
    private static void Feed(ReplayRing ring, double from, double to, VideoFormat? format = null)
    {
        var first = (long)Math.Round(from * 60);
        for (var i = first; i < (long)Math.Round(to * 60); i++)
        {
            ring.AddVideo(format ?? Format, i * Second / 60, (i - first) % GroupFrames == 0, BitConverter.GetBytes(i * Second / 60));
        }
    }

    private static void FeedAudio(ReplayRing ring, double from, double to)
    {
        for (var i = (long)(from * 48000 / 1024); ReplayAudio.ToTicks(i * 1024) < to * Second; i++)
        {
            ring.AddAudio(new AudioPacket(AudioTrack.Main, ReplayAudio.ToTicks(i * 1024), [1, 2, 3, 4]));
        }
    }

    [Fact]
    public async Task ClipIsExactlyTheReplayLength()
    {
        // An end that is neither on a keyframe nor on a frame.
        var end = (long)(47.123 * Second);
        await using var ring = CreateRing(10);
        Feed(ring, 0, 47.2);
        using var footage = ring.Take(end);
        var clip = footage.Clip!;
        Assert.Equal(end, clip.End);
        Assert.Equal(end - 10 * Second, clip.Start);
        Assert.InRange(clip.Preroll, 1, GroupFrames - 1);
        Assert.True(clip.Frames[clip.Preroll].Sample.Time <= clip.Start);
        Assert.True(clip.Frames[clip.Preroll + 1].Sample.Time > clip.Start);
        var info = Mp4Info.Read(WriteClip(ring, clip));
        Assert.Equal(10 * 90000, info.Tracks[0].Durations.Sum(x => x));
        Assert.All(info.Tracks[0].Durations.Take(clip.Preroll), duration => Assert.Equal(1, duration));
    }

    [Fact]
    public async Task ClipKeepsItsLengthWhileTheEncodersCatchUp()
    {
        await using var ring = CreateRing(5);
        Feed(ring, 0, 20);
        using var footage = ring.Take((long)(18.3 * Second));
        var clip = footage.Clip!;
        Assert.Equal(5 * Second, clip.End - clip.Start);
    }

    [Fact]
    public async Task ClipIsNamedAfterTheProgramUsedLongest()
    {
        await using var ring = CreateRing(10);
        ring.Mark(0, "desktop");
        Feed(ring, 0, 20);
        ring.Mark(12 * Second, "game");
        ring.Mark(18 * Second, "browser");
        using var footage = ring.Take(20 * Second);
        Assert.Equal("game", footage.Clip!.Program);
    }

    // The sequence behind the lock screen clip of 20 December 2026.
    [Fact]
    public async Task SecondSaveSoonAfterTheFirstNeverGoesBackToOlderFootage()
    {
        await using var ring = CreateRing(360);
        var recorder = CreateRecorder(ring);
        Feed(ring, 0, 300);   // lock screen
        ring.EndGroup();      // encoder restart
        Feed(ring, 301, 450); // lock screen
        ring.EndGroup();
        Feed(ring, 451, 2100); // game
        _now = (long)(2099.9 * Second);
        var first = await recorder.SaveAsync(_folder);
        Feed(ring, 2100, 2133);
        _now = (long)(2132.9 * Second);
        var second = await recorder.SaveAsync(_folder);
        Assert.Equal(360 * 90000, Mp4Info.Read(first).Tracks[0].Durations.Sum(x => x));
        var info = Mp4Info.Read(second);
        Assert.Equal(33 * 90000, info.Tracks[0].Durations.Sum(x => x));
        Assert.All(info.FrameValues(0).Skip(info.Tracks[0].Durations.TakeWhile(d => d == 1).Count() + 1),
            time => Assert.True(time >= 2099.9 * Second));
    }

    [Fact]
    public async Task FootageExpiresByAgeEvenWhenCaptureStopped()
    {
        await using var ring = CreateRing(30);
        Feed(ring, 0, 30);
        Feed(ring, 7200, 7205);
        using var footage = ring.Take(7205 * Second);
        var clip = footage.Clip!;
        Assert.Equal(7200 * Second, clip.Start);
        Assert.InRange(ring.Available.TotalSeconds, 4.9, 5);
    }

    [Fact]
    public async Task EncoderRestartKeepsRecentFootageAtItsRealTime()
    {
        await using var ring = CreateRing(20);
        Feed(ring, 0, 30);
        ring.EndGroup();
        ring.AddVideo(Format, 31 * Second, false, [1]); // cannot be decoded without its keyframe
        Feed(ring, 33, 40);
        using var footage = ring.Take(40 * Second);
        var clip = footage.Clip!;
        Assert.Equal(20 * Second, clip.End - clip.Start);
        var info = Mp4Info.Read(WriteClip(ring, clip));
        Assert.Equal(20 * 90000, info.Tracks[0].Durations.Sum(x => x));
        Assert.Contains(info.Tracks[0].Durations, duration => duration > 3 * 90000);
    }

    [Fact]
    public async Task ChangedVideoFormatStartsOver()
    {
        await using var ring = CreateRing(20);
        Feed(ring, 0, 10);
        Feed(ring, 10, 12, Format with { Width = 128 });
        using var footage = ring.Take(12 * Second);
        Assert.Equal(10 * Second, footage.Clip!.Start);
    }

    [Fact]
    public async Task AnotherWindowOfTheSameSizeStartsOver()
    {
        await using var ring = CreateRing(20);
        Feed(ring, 0, 10);
        ring.Reset(10 * Second);
        Feed(ring, 10.5, 15);
        using var footage = ring.Take(15 * Second);
        Assert.Equal((long)(10.5 * Second), footage.Clip!.Start);
    }

    [Fact]
    public async Task SaveIsRefusedUntilTheCurrentOneIsDone()
    {
        await using var ring = CreateRing(10);
        var recorder = CreateRecorder(ring);
        Feed(ring, 0, 20);
        _now = 20 * Second; // the frame at 20 s has not arrived, so the save waits for it
        var save = recorder.SaveAsync(_folder);
        Assert.True(recorder.IsSaving);
        Assert.Throws<ReplayBusyException>(() => { _ = recorder.SaveAsync(_folder); });
        Feed(ring, 20, 21);
        Assert.True(File.Exists(await save));
        Assert.False(recorder.IsSaving);
        // Footage captured during the save belongs to the next clip.
        _now = (long)(20.9 * Second);
        var next = await recorder.SaveAsync(_folder);
        Assert.Equal(81000, Mp4Info.Read(next).Tracks[0].Durations.Sum(x => x));
    }

    [Fact]
    public async Task FailedSaveKeepsTheFootage()
    {
        await using var ring = CreateRing(10);
        var recorder = CreateRecorder(ring);
        Feed(ring, 0, 20);
        _now = (long)(19.9 * Second);
        var blocked = Path.Combine(_folder, "file");
        File.WriteAllText(blocked, "");
        await Assert.ThrowsAnyAsync<Exception>(() => recorder.SaveAsync(blocked));
        var saved = await recorder.SaveAsync(_folder);
        Assert.Equal(10 * 90000, Mp4Info.Read(saved).Tracks[0].Durations.Sum(x => x));
    }

    [Fact]
    public async Task SoundIsAsLongAsThePicture()
    {
        await using var ring = CreateRing(30);
        Feed(ring, 0, 75);
        FeedAudio(ring, 0, 75);
        using var footage = ring.Take((long)(74.5 * Second));
        var tracks = Mp4Info.Read(WriteClip(ring, footage.Clip!)).Tracks;
        Assert.InRange(tracks[1].Durations.Sum(x => x) / 48000.0 - tracks[0].Durations.Sum(x => x) / 90000.0, -0.022, 0.0001);
    }

    [Theory]
    [InlineData(5120, 1440, false, nameof(VideoCodec.Hevc), 3840, 1080)]
    [InlineData(2560, 1440, false, nameof(VideoCodec.H264), 1920, 1080)]
    [InlineData(1080, 1920, false, nameof(VideoCodec.H264), 1080, 1920)]
    [InlineData(801, 601, false, nameof(VideoCodec.H264), 800, 600)]
    [InlineData(5120, 1440, true, nameof(VideoCodec.Hevc), 5120, 1440)]
    [InlineData(1366, 768, true, nameof(VideoCodec.Av1), 1360, 768)]
    public void VideoHasTheShapeOfItsSource(int width, int height, bool sourceResolution, string codec, int videoWidth, int videoHeight)
    {
        var options = new RecordingOptions(new CaptureSource("", CaptureSourceKind.Display, ""), 60, true, false,
            Enum.Parse<VideoCodec>(codec), sourceResolution);
        Assert.Equal((videoWidth, videoHeight), options.GetVideoSize(width, height));
    }

    [Theory]
    [InlineData(nameof(ReplayStorageKind.Memory))]
    [InlineData(nameof(ReplayStorageKind.Disk))]
    [InlineData(nameof(ReplayStorageKind.Gpu))]
    public async Task EveryStorageReturnsTheSameFrames(string storage)
    {
        var ring = CreateRing(10, Enum.Parse<ReplayStorageKind>(storage));
        Feed(ring, 0, 30);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        using (var footage = ring.Take((long)(29.9 * Second)))
        {
            Feed(ring, 30, 60); // the save must keep what the buffer drops meanwhile
            await Task.Delay(100, TestContext.Current.CancellationToken);
            var clip = footage.Clip!;
            Assert.Equal(clip.Frames.Select(frame => frame.Sample.Time), Mp4Info.Read(WriteClip(ring, clip)).FrameValues(0));
        }

        await ring.DisposeAsync();
        Assert.Empty(Directory.EnumerateDirectories(_folder, "FrameExtracting-*"));
    }

    private string WriteClip(ReplayRing ring, ReplayClip clip)
    {
        var path = Path.Combine(_folder, $"{Guid.NewGuid():N}.mp4");
        using var file = File.Create(path);
        ReplayClipWriter.Write(file, clip, ring.Gate);
        return path;
    }
}
