using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using FrameExtracting.App.Recording;
using FrameExtracting.App.Recording.Replay;
using Xunit;

namespace FrameExtracting.Tests;

// Records the real screen with the real encoder, so it only runs when asked to:
// REPLAY_HARDWARE is the folder that receives the clips. REPLAY_WINDOW optionally names a window handle to record.
public sealed class WindowsReplayTests
{
    // Follows the active window for REPLAY_FOLLOW seconds while something outside the test switches windows.
    // REPLAY_SEPARATE=1 saves a clip per window.
    [Fact]
    public async Task FollowsTheActiveWindow()
    {
        var separate = Environment.GetEnvironmentVariable("REPLAY_SEPARATE") == "1";
        var folder = Environment.GetEnvironmentVariable("REPLAY_HARDWARE");
        var seconds = Environment.GetEnvironmentVariable("REPLAY_FOLLOW");
        Assert.SkipWhen(string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(seconds), "REPLAY_FOLLOW is not set.");
        folder = Path.Combine(folder!, separate ? "separate" : "together");
        var length = TimeSpan.FromSeconds(int.Parse(seconds!, CultureInfo.InvariantCulture));
        WindowsRecordingBackend? backend = null;
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource();
        var ui = new Thread(() =>
        {
            AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
            backend = new WindowsRecordingBackend();
            ready.SetResult();
            Dispatcher.UIThread.MainLoop(stop.Token);
            backend.Dispose();
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await ready.Task;
        var session = backend!.StartReplay(new RecordingOptions(new CaptureSource("", CaptureSourceKind.ActiveWindow, ""),
            60, true, true, VideoCodec.Av1, true, 20, 100, true), new ReplayOptions(length, ReplayStorageKind.Gpu, folder, separate));
        await Task.WhenAny(session.Started, session.Completion);
        await Task.Delay(length + TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var result = await session.SaveAsync(folder);
        session.Stop();
        await session.Completion;
        stop.Cancel();
        Assert.Equal(0, result.FailedCount);
        var total = result.Paths.Sum(path => Mp4Info.Read(path).Tracks[0].Durations.Sum(x => (long)x)) / 90000.0;
        TestContext.Current.SendDiagnosticMessage("{0} s in: {1}", total.ToString(CultureInfo.InvariantCulture),
            string.Join(", ", result.Paths.Select(Path.GetFileName)));
        Assert.Equal(length.TotalSeconds, total, 0.01);
    }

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
