using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;

namespace FrameExtracting.App.Recording.Replay;

// The running replay: one unbroken timeline from capture through a single encoder into the buffer. Switching windows
// changes only the picture. A failed or stalled encoder is replaced while the buffer and its timeline stay.
internal sealed class WindowsReplaySession : IReplaySession
{
    private static readonly long KeyframeTicks = TimeSpan.TicksPerSecond / 2;
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    // Failures without any footage in between mean the encoder cannot recover.
    private const int MaximumFailures = 6;

    private readonly RecordingOptions _options;
    private readonly WindowsReplayFollower? _follower;
    private readonly Func<CaptureSource, string> _getProgram;
    private readonly string _mainDisplay;
    private readonly ReplayRing _ring;
    private readonly ReplayRecorder _recorder;
    private readonly bool _separate;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _stop = new();
    private volatile bool _keyframeWanted;
    private int _failures;
    private string? _shown;
    private string? _marking;

    public WindowsReplaySession(RecordingOptions options, ReplayOptions replay, WindowsForegroundWindow? foreground,
        string mainDisplay, Func<CaptureSource, string> getProgram)
    {
        _options = options;
        _getProgram = getProgram;
        _mainDisplay = mainDisplay;
        _separate = replay.SeparateByWindow && foreground is not null;
        _ring = new ReplayRing(replay);
        _recorder = new ReplayRecorder(_ring, _separate, options.DesktopAudio || options.Microphone, () => ReplayClock.Now)
        {
            KeyframeWanted = () => _keyframeWanted = true
        };
        _follower = foreground is null ? null : new WindowsReplayFollower(foreground, _separate);
        Completion = _finished.Task;
        new Thread(Run) { IsBackground = true, Name = "Replay capture", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public TimeSpan Available => _ring.Available;
    public string? StorageNotice => _ring.Notice;
    public bool IsSaving => _recorder.IsSaving;
    public Task Started => _started.Task;
    public Task Completion { get; }

    public Task<ReplaySaveResult> SaveAsync(string folder) => _stop.IsSet
        ? throw new InvalidOperationException("Replay is stopping.") : _recorder.SaveAsync(folder);

    public void Stop() => _stop.Set();

    private void Run()
    {
        Exception? failure = null;
        WindowsAudioRecorder? audio = null;
        try
        {
            PInvoke.MFStartup(PInvoke.MF_VERSION, 0).ThrowOnFailure();
            if (_options.DesktopAudio || _options.Microphone)
            {
                audio = new WindowsAudioRecorder(_options, ReplayClock.Now, _recorder.AddAudio);
            }

            while (!_stop.IsSet)
            {
                try
                {
                    Capture();
                }
                catch (Exception error)
                {
                    // Before the first frame the settings or the source are at fault, not a passing problem.
                    if (!_started.Task.IsCompleted || error is SourceClosedException ||
                        Interlocked.Increment(ref _failures) >= MaximumFailures)
                    {
                        failure = error;
                        break;
                    }

                    Trace.TraceWarning("Replay capture failed and is restarting: {0}", error.Message);
                    _ring.EndGroup();
                    _stop.Wait(RetryDelay);
                }
            }
        }
        catch (Exception error)
        {
            failure = error;
        }

        _stop.Set();
        _started.TrySetCanceled();
        audio?.Dispose();
        _follower?.Dispose();
        _ = FinishAsync(failure);
    }

    private async Task FinishAsync(Exception? failure)
    {
        // A save that already began still gets its file.
        await _recorder.Idle.ConfigureAwait(false);
        await _ring.DisposeAsync().ConfigureAwait(false);
        PInvoke.MFShutdown();
        if (failure is null)
        {
            _finished.SetResult();
        }
        else
        {
            _finished.SetException(failure);
        }
    }

    private sealed class SourceClosedException() : InvalidOperationException("The captured window was closed.");

    private unsafe void Capture()
    {
        using var device = new WindowsGraphicsDevice();
        var settings = GetSettings();
        using var scaler = new WindowsFrameScaler(device, settings.Width, settings.Height);
        using var pacer = new FramePacer(settings.FramesPerSecond);
        WindowsFrameCapture? capture = null;
        WindowsVideoEncoder? encoder = null;
        var enlarge = _follower is null;
        long lastKeyframe = long.MinValue;
        long retryAt = 0;
        var waiting = Stopwatch.StartNew();
        try
        {
            encoder = CreateEncoder(device, settings);
            var redraw = false;
            while (!_stop.IsSet)
            {
                var time = pacer.Wait();
                if (_follower?.Update() == true || capture is null && Stopwatch.GetTimestamp() >= retryAt)
                {
                    try
                    {
                        var next = Open(device, out var program);
                        _marking = program ?? _marking;
                        capture?.Dispose();
                        capture = next;
                    }
                    catch (Exception error) when (_follower is not null && !device.IsLost)
                    {
                        // The window is often already gone again. Keep the last picture meanwhile.
                        Trace.TraceWarning("Replay could not capture the current window: {0}", error.Message);
                        retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
                        capture?.Dispose();
                        capture = null;
                    }
                }

                if (capture is { IsClosed: true })
                {
                    if (_follower is null)
                    {
                        throw new SourceClosedException();
                    }

                    capture.Dispose();
                    capture = null;
                    retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
                }

                redraw |= capture?.Update() == true;
                if (capture is not null && capture.Texture is not null && (redraw || !encoder.HasPicture) &&
                    encoder.GetCanvas() is var canvas && canvas is not null)
                {
                    scaler.Draw(capture.Texture, capture.Area, enlarge || capture.FillsDisplay, canvas);
                    encoder.UseCanvas();
                    redraw = false;
                    if (_marking is not null)
                    {
                        _ring.Mark(time, _marking);
                        _marking = null;
                        _keyframeWanted = true;
                    }
                }

                if (encoder.HasPicture)
                {
                    var keyframe = _keyframeWanted || lastKeyframe == long.MinValue || time - lastKeyframe >= KeyframeTicks;
                    if (encoder.Encode(time, keyframe) && keyframe)
                    {
                        _keyframeWanted = false;
                        lastKeyframe = time;
                    }
                }
                else if (waiting.Elapsed > StartLimit)
                {
                    throw new InvalidOperationException("Windows did not deliver a picture of the capture source.");
                }

                if (encoder.Error is { } error2)
                {
                    throw new InvalidOperationException($"The video encoder failed. {error2.Message}", error2);
                }

                if (encoder.HasPicture && encoder.Stalled > (_started.Task.IsCompleted ? StallLimit : StartLimit))
                {
                    throw new InvalidOperationException("The video encoder stopped responding.");
                }
            }
        }
        finally
        {
            capture?.Dispose();
            // The device stays alive until its last user lets go of it.
            var closing = encoder?.CloseAsync();
            closing?.Wait(TimeSpan.FromSeconds(3));
        }
    }

    private WindowsVideoEncoder CreateEncoder(WindowsGraphicsDevice device, VideoSettings settings)
    {
        var encoder = new WindowsVideoEncoder(device, settings, (format, time, keyframe, data) =>
        {
            _ring.AddVideo(format, time, keyframe, data);
            Interlocked.Exchange(ref _failures, 0);
            _started.TrySetResult();
        });
        Trace.TraceInformation("Replay encodes {0}x{1} at {2} fps with {3}", settings.Width, settings.Height,
            settings.FramesPerSecond, encoder.Name);
        return encoder;
    }

    private WindowsFrameCapture Open(WindowsGraphicsDevice device, out string? program)
    {
        var source = GetSource();
        // Opening the same source again, for example after an encoder restart, continues its clip.
        program = source.Id == _shown ? null : _getProgram(source);
        var capture = source.Kind == CaptureSourceKind.Display ? new WindowsFrameCapture(device, 0, source.Id)
            : new WindowsFrameCapture(device, nint.Parse(source.Id, CultureInfo.InvariantCulture), null);
        _shown = source.Id;
        return capture;
    }

    private CaptureSource GetSource()
    {
        if (_follower is null)
        {
            return _options.Source;
        }

        return _follower.Current is { } target && WindowsForegroundWindow.IsAvailable(target)
            ? new CaptureSource("Window", CaptureSourceKind.Window, target.Handle.ToString(CultureInfo.InvariantCulture))
            : new CaptureSource("Desktop", CaptureSourceKind.Display, _mainDisplay);
    }

    // The canvas keeps its size for the whole replay: the display's when following windows, otherwise the source's.
    private VideoSettings GetSettings()
    {
        var (width, height) = (1920, 1080);
        if (_options.UseSourceResolution)
        {
            var size = _follower is null && _options.Source.Kind == CaptureSourceKind.Window
                ? WindowsFrameCapture.GetSize(nint.Parse(_options.Source.Id, CultureInfo.InvariantCulture), null)
                : WindowsFrameCapture.GetSize(0, _follower is null ? _options.Source.Id : _mainDisplay);
            // Hardware AV1 can show its eight-pixel width padding as green pixels in the clip.
            var align = _options.Codec == VideoCodec.Av1 ? 8 : 2;
            width = Math.Max(128, size.Width / align * align);
            height = Math.Max(128, size.Height / 2 * 2);
        }

        return new VideoSettings(_options.Codec, width, height, _options.FramesPerSecond,
            checked(_options.BitrateMbps * 1_000_000));
    }
}
