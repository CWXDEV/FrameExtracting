using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;

namespace FrameExtracting.App.Recording.Replay;

// The running replay: one unbroken timeline from capture through a single encoder into the buffer. A source that
// changes size is scaled to the same video size. A failed or stalled encoder is replaced while the buffer and its timeline stay.
internal sealed class WindowsReplaySession : IReplaySession
{
    private static readonly long KeyframeTicks = TimeSpan.TicksPerSecond / 2;
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(8);
    // Resizing by hand goes through many sizes.
    private static readonly TimeSpan ReshapeDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    // Failures without any footage in between mean the encoder cannot recover.
    private const int MaximumFailures = 6;

    private readonly RecordingOptions _options;
    private readonly WindowsForegroundWindow? _foreground;
    private readonly Func<CaptureSource, CaptureSource> _resolve;
    private readonly Func<CaptureSource, string> _getProgram;
    private readonly WindowsActiveWindow? _active;
    private readonly ReplayRing _ring;
    private readonly ReplayRecorder _recorder;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _stop = new();
    private volatile bool _keyframeWanted;
    // Nothing to show: the active window was closed or minimized and no other took its place yet.
    private volatile bool _paused;
    private int _failures;
    private VideoSettings? _settings;

    public WindowsReplaySession(RecordingOptions options, ReplayOptions replay, Func<CaptureSource, CaptureSource> resolve,
        WindowsForegroundWindow foreground, Func<CaptureSource, string> getProgram)
    {
        _options = options;
        _resolve = resolve;
        _getProgram = getProgram;
        _ring = new ReplayRing(replay);
        _recorder = new ReplayRecorder(_ring, options.DesktopAudio || options.Microphone, () => ReplayClock.Now)
        {
            KeyframeWanted = () => _keyframeWanted = true
        };
        if (options.Source.Kind == CaptureSourceKind.ActiveWindow)
        {
            _active = new WindowsActiveWindow(foreground);
        }
        else
        {
            _ring.Mark(ReplayClock.Now, getProgram(options.Source));
            if (!IsWindow)
            {
                _foreground = foreground;
                foreground.Changed += NoteProgram;
            }
        }

        Completion = _finished.Task;
        new Thread(Run) { IsBackground = true, Name = "Replay capture", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public TimeSpan Available => _ring.Available;
    public string? StorageNotice => _ring.Notice;
    public bool IsSaving => _recorder.IsSaving;
    public Task Started => _started.Task;
    public Task Completion { get; }

    public Task<string> SaveAsync(string folder) => _stop.IsSet
        ? throw new InvalidOperationException("Replay is stopping.") : _recorder.SaveAsync(folder);

    public void Stop() => _stop.Set();

    private bool IsWindow => _options.Source.Kind is CaptureSourceKind.Window or CaptureSourceKind.ActiveWindow;

    private void NoteProgram(WindowsForegroundWindow.Target? target) => _ring.Mark(ReplayClock.Now, _getProgram(_options.Source));

    private void Run()
    {
        Exception? failure = null;
        WindowsAudioRecorder? audio = null;
        try
        {
            PInvoke.MFStartup(PInvoke.MF_VERSION, 0).ThrowOnFailure();
            if (_options.DesktopAudio || _options.Microphone)
            {
                audio = new WindowsAudioRecorder(_options, ReplayClock.Now, AddAudio);
            }

            while (!_stop.IsSet)
            {
                try
                {
                    if (_active is null || WaitForWindow())
                    {
                        Capture();
                    }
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
        _active?.Dispose();
        if (_foreground is not null)
        {
            _foreground.Changed -= NoteProgram;
        }

        _ = FinishAsync(failure);
    }

    // Sound without a picture would push out the sound that belongs to the kept footage.
    private void AddAudio(AudioPacket packet)
    {
        if (!_paused)
        {
            _recorder.AddAudio(packet);
        }
    }

    // Returns false when replay stops first. Until there is a new window, the footage of the last one can be saved.
    private bool WaitForWindow()
    {
        while (!_stop.IsSet)
        {
            if (!_recorder.IsSaving && _active!.Update())
            {
                StartOver();
            }

            if (_active!.IsOpen)
            {
                return true;
            }

            _paused = true;
            _stop.Wait(TimeSpan.FromMilliseconds(100));
        }

        return false;
    }

    // Another window or size needs another video size, which cannot join the footage so far.
    private void StartOver()
    {
        var now = ReplayClock.Now;
        _settings = null;
        _failures = 0;
        _ring.Reset(now);
        _ring.Mark(now, _getProgram(GetSource()));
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
        // One size for the whole replay: footage of another size could not join the same clip.
        var settings = _settings ??= GetSettings();
        using var scaler = new WindowsFrameScaler(device, settings.Width, settings.Height);
        using var pacer = new FramePacer(settings.FramesPerSecond);
        WindowsFrameCapture? capture = null;
        WindowsVideoEncoder? encoder = null;
        long lastKeyframe = long.MinValue;
        long retryAt = 0;
        var missing = false;
        (int Width, int Height)? shape = null;
        long reshapedAt = 0;
        var waiting = Stopwatch.StartNew();
        try
        {
            encoder = CreateEncoder(device, settings);
            var redraw = false;
            while (!_stop.IsSet)
            {
                var time = pacer.Wait();
                if (_active is not null)
                {
                    if (!_active.IsOpen)
                    {
                        return;
                    }

                    if (!_recorder.IsSaving && (_active.Update() ||
                        reshapedAt != 0 && Stopwatch.GetElapsedTime(reshapedAt) > ReshapeDelay))
                    {
                        StartOver();
                        return;
                    }

                    _paused = _active.IsMinimized;
                }

                if (capture is null && Stopwatch.GetTimestamp() >= retryAt)
                {
                    try
                    {
                        capture = Open(device);
                        missing = false;
                    }
                    catch (Exception error) when (!IsWindow && _started.Task.IsCompleted && !device.IsLost)
                    {
                        // A display can be gone while its monitor is off. Keep the last picture until it is back.
                        if (!missing)
                        {
                            Trace.TraceWarning("Replay waits for the display: {0}", error.Message);
                        }

                        missing = true;
                        retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    }
                }

                if (capture is { IsClosed: true })
                {
                    if (_active is not null)
                    {
                        return;
                    }

                    if (IsWindow)
                    {
                        throw new SourceClosedException();
                    }

                    capture.Dispose();
                    capture = null;
                    retryAt = 0;
                }

                redraw |= capture?.Update() == true;
                if (capture is not null && capture.Texture is not null && (redraw || !encoder.HasPicture) &&
                    encoder.GetCanvas() is var canvas && canvas is not null)
                {
                    scaler.Draw(capture.Texture, capture.Area, canvas);
                    encoder.UseCanvas();
                    redraw = false;
                    var size = (capture.Area.Width, capture.Area.Height);
                    shape ??= size;
                    if (size == shape)
                    {
                        reshapedAt = 0;
                    }
                    else if (reshapedAt == 0)
                    {
                        reshapedAt = Stopwatch.GetTimestamp();
                    }
                }

                if (encoder.HasPicture && !_paused)
                {
                    var keyframe = _keyframeWanted || lastKeyframe == long.MinValue || time - lastKeyframe >= KeyframeTicks;
                    if (encoder.Encode(time, keyframe) && keyframe)
                    {
                        _keyframeWanted = false;
                        lastKeyframe = time;
                    }
                }
                else if (!_paused && !_started.Task.IsCompleted && waiting.Elapsed > StartLimit)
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

    private CaptureSource GetSource() => _active?.Current is { } window
        ? new CaptureSource("Window", CaptureSourceKind.Window, window.Handle.ToString(CultureInfo.InvariantCulture))
        : _resolve(_options.Source);

    private WindowsFrameCapture Open(WindowsGraphicsDevice device)
    {
        var source = GetSource();
        return IsWindow ? new WindowsFrameCapture(device, nint.Parse(source.Id, CultureInfo.InvariantCulture), null)
            : new WindowsFrameCapture(device, 0, source.Id);
    }

    private VideoSettings GetSettings()
    {
        var source = GetSource();
        var size = IsWindow ? WindowsFrameCapture.GetSize(nint.Parse(source.Id, CultureInfo.InvariantCulture), null)
            : WindowsFrameCapture.GetSize(0, source.Id);
        var (width, height) = _options.GetVideoSize(size.Width, size.Height);
        return new VideoSettings(_options.Codec, width, height, _options.FramesPerSecond,
            checked(_options.BitrateMbps * 1_000_000));
    }
}
