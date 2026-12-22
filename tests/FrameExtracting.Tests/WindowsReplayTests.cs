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
    // The way the app uses it: the desktop in its own shape, as a replay and as a recording.
    [Fact]
    public async Task DesktopIsCapturedInItsOwnShape()
    {
        var folder = Environment.GetEnvironmentVariable("REPLAY_HARDWARE");
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "REPLAY_HARDWARE is not set.");
        folder = Path.Combine(folder!, "desktop");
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
        var desktop = backend!.GetSources()[0];
        Assert.Equal(CaptureSourceKind.Desktop, desktop.Kind);
        var options = new RecordingOptions(desktop, 60, true, true, VideoCodec.Hevc, SeparateMicrophoneTrack: true);
        var length = TimeSpan.FromSeconds(6);
        var replay = backend.StartReplay(options, new ReplayOptions(length, ReplayStorageKind.Gpu, folder));
        await Task.WhenAny(replay.Started, replay.Completion);
        await Task.Delay(length + TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var clip = await replay.SaveAsync(folder);
        replay.Stop();
        await replay.Completion;
        Assert.Equal(6 * 90000L, Mp4Info.Read(clip).Tracks[0].Durations.Sum(x => (long)x));

        var recording = backend.Start(options, folder);
        await Task.WhenAny(recording.Started, recording.Completion);
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        recording.Stop();
        TestContext.Current.SendDiagnosticMessage("{0}, {1}", Path.GetFileName(clip), Path.GetFileName(await recording.Completion));
        stop.Cancel();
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
        using var foreground = new WindowsForegroundWindow();
        var session = new WindowsReplaySession(options,
            new ReplayOptions(TimeSpan.FromSeconds(seconds), ReplayStorageKind.Memory, folder), source => source, foreground, () => "test");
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
        var path = await saving;
        TestContext.Current.SendDiagnosticMessage("{0} saved in {1} ms", codec, clock.ElapsedMilliseconds);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        var second = await session.SaveAsync(folder);
        session.Stop();
        await session.Completion;

        var info = Mp4Info.Read(path);
        Assert.Equal(seconds * 90000L, info.Tracks[0].Durations.Sum(x => (long)x));
        var next = Mp4Info.Read(second).Tracks[0].Durations.Sum(x => (long)x) / 90000.0;
        TestContext.Current.SendDiagnosticMessage("{0} second clip: {1} s", codec, next.ToString(CultureInfo.InvariantCulture));
        Assert.InRange(next, 1.4, 2.5);
    }
}
