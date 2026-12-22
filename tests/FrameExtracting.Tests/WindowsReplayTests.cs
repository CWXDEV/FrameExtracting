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
    // Needs REPLAY_SWITCH=1 and something outside the test that opens a window, then a second one of another size, and
    // keeps each in front for about 9 seconds. The clip may only show the last one.
    [Fact]
    public async Task ActiveWindowStartsOverForAnotherWindow()
    {
        var folder = Environment.GetEnvironmentVariable("REPLAY_HARDWARE");
        Assert.SkipWhen(string.IsNullOrEmpty(folder) || Environment.GetEnvironmentVariable("REPLAY_SWITCH") != "1", "REPLAY_SWITCH is not set.");
        folder = Path.Combine(folder!, "active");
        using var app = await TestBackend.StartAsync();
        var replay = app.Backend.StartReplay(new RecordingOptions(new CaptureSource("", CaptureSourceKind.ActiveWindow, ""), 60, true, false,
            VideoCodec.Hevc), new ReplayOptions(TimeSpan.FromSeconds(30), ReplayStorageKind.Memory, folder));
        for (var i = 0; i < 34; i++)
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            TestContext.Current.SendDiagnosticMessage("{0} s: {1:0.0} s available", (i + 1) / 2.0, replay.Available.TotalSeconds);
        }

        var clip = await replay.SaveAsync(folder);
        TestContext.Current.SendDiagnosticMessage("{0}", clip);
        replay.Stop();
        await replay.Completion;
    }

    // The way the app uses it: the desktop in its own shape, as a replay and as a recording.
    [Fact]
    public async Task DesktopIsCapturedInItsOwnShape()
    {
        var folder = Environment.GetEnvironmentVariable("REPLAY_HARDWARE");
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "REPLAY_HARDWARE is not set.");
        folder = Path.Combine(folder!, "desktop");
        using var app = await TestBackend.StartAsync();
        var backend = app.Backend;
        var sources = backend.GetSources();
        TestContext.Current.SendDiagnosticMessage(string.Join(" | ", sources));
        Assert.Equal(CaptureSourceKind.ActiveWindow, sources[0].Kind);
        Assert.All(sources.Skip(1), source => Assert.Equal(CaptureSourceKind.Display, source.Kind));
        var desktop = sources[1];
        var options = new RecordingOptions(desktop, 60, true, true, VideoCodec.Hevc, SeparateMicrophoneTrack: true);
        var length = TimeSpan.FromSeconds(6);
        var replay = backend.StartReplay(options, new ReplayOptions(length, ReplayStorageKind.Gpu, folder));
        await Task.WhenAny(replay.Started, replay.Completion);
        await Task.Delay(length + TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var clip = await replay.SaveAsync(folder);
        replay.Stop();
        await replay.Completion;
        Assert.Equal(6 * 90000L, Mp4Info.Read(clip).Tracks[0].Durations.Sum(x => (long)x));

        Assert.Equal("desktop", Path.GetFileName(Path.GetDirectoryName(clip)));

        var recording = backend.Start(options, folder);
        await Task.WhenAny(recording.Started, recording.Completion);
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        recording.Stop();
        TestContext.Current.SendDiagnosticMessage("{0}, {1}", Path.GetFileName(clip), Path.GetFileName(await recording.Completion));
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
            new ReplayOptions(TimeSpan.FromSeconds(seconds), ReplayStorageKind.Memory, folder), source => source, foreground, _ => "test");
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

// The backend on a thread with a message loop, which it needs to notice window switches. A process can have only one.
internal sealed class TestBackend : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    public WindowsRecordingBackend Backend { get; private set; } = null!;

    public static async Task<TestBackend> StartAsync()
    {
        var app = new TestBackend();
        var ready = new TaskCompletionSource();
        var ui = new Thread(() =>
        {
            AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
            app.Backend = new WindowsRecordingBackend();
            ready.SetResult();
            Dispatcher.UIThread.MainLoop(app._stop.Token);
            app.Backend.Dispose();
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await ready.Task;
        return app;
    }

    public void Dispose() => _stop.Cancel();
}
