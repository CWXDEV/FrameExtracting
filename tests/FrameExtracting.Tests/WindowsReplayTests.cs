using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FrameExtracting.App.Recording;
using FrameExtracting.App.Recording.Replay;
using Xunit;

namespace FrameExtracting.Tests;

// Records the real screen with the real encoder, so it only runs when asked to:
// REPLAY_HARDWARE is the folder that receives the clips. REPLAY_WINDOW optionally names a window handle to record.
public sealed class WindowsReplayTests
{
    [Theory]
    [InlineData(nameof(VideoCodec.H264))]
    [InlineData(nameof(VideoCodec.Hevc))]
    [InlineData(nameof(VideoCodec.Av1))]
    public async Task RealClipIsExactlyTheReplayLength(string codec)
    {
        var folder = Environment.GetEnvironmentVariable("REPLAY_HARDWARE");
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "REPLAY_HARDWARE is not set.");
        const int seconds = 5;
        var window = Environment.GetEnvironmentVariable("REPLAY_WINDOW");
        var source = string.IsNullOrEmpty(window) ? new CaptureSource("Display", CaptureSourceKind.Display, @"\\.\DISPLAY1")
            : new CaptureSource("Window", CaptureSourceKind.Window, window);
        var options = new RecordingOptions(source, 60, true, false, Enum.Parse<VideoCodec>(codec), true, 20);
        folder = Path.Combine(folder!, codec);
        var session = new WindowsReplaySession(options,
            new ReplayOptions(TimeSpan.FromSeconds(seconds), ReplayStorageKind.Memory, folder), null, "", _ => "test");
        var clock = Stopwatch.StartNew();
        await Task.WhenAny(session.Started, session.Completion);
        if (session.Completion.IsFaulted)
        {
            await session.Completion;
        }

        TestContext.Current.SendDiagnosticMessage("{0} started after {1} ms", codec, clock.ElapsedMilliseconds);
        await Task.Delay(TimeSpan.FromSeconds(seconds + 1.5), TestContext.Current.CancellationToken);
        clock.Restart();
        var saving = session.SaveAsync(folder);
        Assert.Throws<ReplayBusyException>(() => { _ = session.SaveAsync(folder); });
        var path = Assert.Single((await saving).Paths);
        TestContext.Current.SendDiagnosticMessage("{0} saved in {1} ms", codec, clock.ElapsedMilliseconds);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        var second = Assert.Single((await session.SaveAsync(folder)).Paths);
        session.Stop();
        await session.Completion;

        var info = Mp4Info.Read(path);
        Assert.Equal(seconds * 90000L, info.Tracks[0].Durations.Sum(x => (long)x));
        var next = Mp4Info.Read(second).Tracks[0].Durations.Sum(x => (long)x) / 90000.0;
        TestContext.Current.SendDiagnosticMessage("{0} second clip: {1} s", codec, next.ToString(CultureInfo.InvariantCulture));
        Assert.InRange(next, 1.4, 2.5);
    }
}
