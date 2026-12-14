using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ScreenRecorderLib;

namespace FrameExtracting.App.Recording;

internal sealed partial class WindowsRecordingBackend : IRecordingBackend, IDisposable
{
    private readonly WindowsForegroundWindow _foreground = new();
    private readonly bool _supportsAv1;

    public IReadOnlyList<VideoCodecChoice> VideoCodecs { get; }

    public WindowsRecordingBackend()
    {
        _supportsAv1 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26200) && Recorder.SupportsHardwareAv1();
        var h264 = new VideoCodecChoice(VideoCodec.H264, "H.264");
        var hevc = new VideoCodecChoice(VideoCodec.Hevc, "HEVC (H.265)");
        var av1 = new VideoCodecChoice(VideoCodec.Av1, "AV1");
        VideoCodecs = _supportsAv1 ? [h264, hevc, av1] : [h264, hevc];
    }

    public IReadOnlyList<CaptureSource> GetSources()
    {
        var sources = new List<CaptureSource> { new("Follow active window", CaptureSourceKind.ActiveWindow, "") };
        foreach (var display in Recorder.GetDisplays())
        {
            var name = string.IsNullOrWhiteSpace(display.FriendlyName) ? display.DeviceName : display.FriendlyName;
            var label = GetDisplayNumber(display.DeviceName) is { } number ? $"Display {number} · {name}" : $"Display · {name}";
            sources.Add(new CaptureSource(label, CaptureSourceKind.Display, display.DeviceName));
        }

        foreach (var window in Recorder.GetWindows())
        {
            if (!string.IsNullOrWhiteSpace(window.Title) && !window.IsMinmimized())
            {
                sources.Add(ToCaptureSource(window));
            }
        }

        return sources;
    }

    public CaptureSource ResolveSource(CaptureSource source)
    {
        if (source.Kind != CaptureSourceKind.ActiveWindow || source.Id.Length > 0)
        {
            return source;
        }

        if (_foreground.GetTarget() is { } target)
        {
            foreach (var window in Recorder.GetWindows())
            {
                if (window.Handle == target.Handle && window.Pid == target.ProcessId && !window.IsMinmimized())
                {
                    return ToCaptureSource(window) with { Kind = CaptureSourceKind.ActiveWindow };
                }
            }

            if (WindowsForegroundWindow.IsAvailable(target))
            {
                return new CaptureSource("Window", CaptureSourceKind.ActiveWindow, target.Handle.ToString(CultureInfo.InvariantCulture));
            }
        }

        return new CaptureSource("Desktop", CaptureSourceKind.ActiveWindow, GetMainDisplayName());
    }

    // Windows names displays \\.\DISPLAYn, where n is the number shown in Display settings.
    private static int? GetDisplayNumber(string deviceName)
    {
        const string prefix = @"\\.\DISPLAY";
        return deviceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(deviceName.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : null;
    }

    private static CaptureSource ToCaptureSource(RecordableWindow window) =>
        new($"Window · {window.Title}", CaptureSourceKind.Window, window.Handle.ToString(CultureInfo.InvariantCulture));

    public void Dispose() => _foreground.Dispose();

    public IRecordingSession Start(RecordingOptions options, string outputFolder)
    {
        options = options with { Source = ResolveSource(options.Source) };
        var recorder = CreateOptions(options);
        var program = GetProgramFolderName(options.Source);
        outputFolder = Path.Combine(outputFolder, program);
        Directory.CreateDirectory(outputFolder);
        return new FileSession(recorder, outputFolder, program, GetFollower(options));
    }

    public IReplaySession StartReplay(RecordingOptions options, ReplayOptions replay)
    {
        if (replay.SeparateByWindow && options.Source.Kind == CaptureSourceKind.ActiveWindow)
        {
            return new SegmentedReplaySession(this, options, replay);
        }

        options = options with { Source = ResolveSource(options.Source) };
        var (native, buffer, program) = StartBufferedCapture(options, replay);
        return new ReplaySession(native, buffer, program);
    }

    private (NativeSession Native, ReplayBuffer Buffer, string Program) StartBufferedCapture(
        RecordingOptions options, ReplayOptions replay)
    {
        var recorder = CreateOptions(options);
        var program = GetProgramFolderName(options.Source);
        recorder.VideoEncoderOptions.IsFragmentedMp4Enabled = true;
        var capture = Recorder.CreateRecorder(recorder);
        ReplayBuffer buffer;
        try
        {
            buffer = new ReplayBuffer(replay, options.Codec);
        }
        catch
        {
            capture.Dispose();
            throw;
        }

        var native = new NativeSession(capture, encoder => encoder.Record(buffer.Input),
            recorder.SourceOptions.RecordingSources[0], GetFollower(options));
        return (native, buffer, program);
    }

    private static string GetProgramFolderName(CaptureSource source)
    {
        if (source.Kind == CaptureSourceKind.Display ||
            !nint.TryParse(source.Id, CultureInfo.InvariantCulture, out var window))
        {
            return "unknown";
        }

        try
        {
            var processId = WindowsForegroundWindow.GetProcessId(window);
            if (processId is 0 or > int.MaxValue)
            {
                return "unknown";
            }

            using var process = Process.GetProcessById((int)processId);
            var name = process.ProcessName.TrimEnd(' ', '.');
            if (WindowsForegroundWindow.GetProcessId(window) == processId && name.Length > 0 &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                !Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|\z)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return name;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { }

        return "unknown";
    }

    private WindowsForegroundWindow? GetFollower(RecordingOptions options) =>
        options.Source.Kind == CaptureSourceKind.ActiveWindow ? _foreground : null;

    private static string GetMainDisplayName() => DisplayRecordingSource.MainMonitor?.DeviceName
        ?? throw new InvalidOperationException("No display is available for desktop capture.");

    private static DisplayRecordingSource CreateDisplaySource(string deviceName) => new(deviceName)
    {
        RecorderApi = RecorderApi.WindowsGraphicsCapture,
        IsBorderRequired = false
    };

    private static WindowRecordingSource CreateWindowSource(nint window) => new(window)
    {
        IsBorderRequired = false,
        IsClientAreaOnly = true
    };

    private RecorderOptions CreateOptions(RecordingOptions options)
    {
        if (options.Codec == VideoCodec.Av1 && !_supportsAv1)
        {
            throw new InvalidOperationException("AV1 requires Windows 11 25H2 or later and a supported hardware encoder.");
        }

        var target = options.Source;
        RecordingSourceBase source = target.Kind switch
        {
            CaptureSourceKind.Display => CreateDisplaySource(target.Id),
            CaptureSourceKind.Window => CreateWindowSource(nint.Parse(target.Id, CultureInfo.InvariantCulture)),
            CaptureSourceKind.ActiveWindow => nint.TryParse(target.Id, CultureInfo.InvariantCulture, out var window)
                ? CreateWindowSource(window) : CreateDisplaySource(target.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };

        var frameSize = options.UseSourceResolution ? ScreenSize.Empty : new ScreenSize(1920, 1080);
        var followsWindow = target.Kind == CaptureSourceKind.ActiveWindow;
        var alignsAv1 = options.UseSourceResolution && options.Codec == VideoCodec.Av1;
        if (options.UseSourceResolution && (followsWindow || alignsAv1))
        {
            var initialSize = Recorder.GetOutputDimensionsForRecordingSources([source]).CombinedOutputSize;
            if (initialSize.Width < 2 || initialSize.Height < 2)
            {
                throw new InvalidOperationException("Could not determine the capture source resolution.");
            }

            // Hardware AV1 can expose its eight-pixel width padding as green pixels in the clip.
            var widthAlignment = alignsAv1 ? 8 : 2;
            frameSize = new ScreenSize(Math.Max(widthAlignment, Math.Floor(initialSize.Width / widthAlignment) * widthAlignment),
                Math.Floor(initialSize.Height / 2) * 2);
        }

        if (followsWindow || alignsAv1)
        {
            // Keep the capture canvas fixed so a focus change can use the same video track and encoder.
            source.OutputSize = frameSize;
            source.Stretch = StretchMode.UniformToFill;
        }

        var audio = new AudioOptions
        {
            IsAudioEnabled = options.DesktopAudio || options.Microphone,
            IsCaptureAudioSeparateTrack = options.DesktopAudio && options.Microphone && options.SeparateMicrophoneTrack
        };
        if (options.DesktopAudio)
        {
            audio.AudioSources.Add(LoopbackAudioSource.Default);
        }

        if (options.Microphone && CaptureAudioSource.Default is { } microphone)
        {
            microphone.Volume = options.MicrophoneVolumePercent / 100f;
            audio.AudioSources.Add(microphone);
        }

        return new RecorderOptions
        {
            SourceOptions = new SourceOptions { RecordingSources = { source } },
            AudioOptions = audio,
            OutputOptions = new OutputOptions
            {
                OutputFrameSize = frameSize,
                Stretch = StretchMode.Uniform
            },
            VideoEncoderOptions = new VideoEncoderOptions
            {
                Encoder = options.Codec switch
                {
                    VideoCodec.H264 => new H264VideoEncoder { BitrateMode = H264BitrateControlMode.CBR },
                    VideoCodec.Hevc => new H265VideoEncoder { BitrateMode = H265BitrateControlMode.CBR },
                    VideoCodec.Av1 => new Av1VideoEncoder(),
                    _ => throw new ArgumentOutOfRangeException(nameof(options))
                },
                Bitrate = checked(options.BitrateMbps * 1_000_000),
                Framerate = options.FramesPerSecond,
                IsFixedFramerate = false,
                IsHardwareEncodingEnabled = true,
                IsThrottlingDisabled = false
            }
        };
    }

    private sealed class Av1VideoEncoder : IVideoEncoder
    {
        public VideoEncoderFormat EncodingFormat => VideoEncoderFormat.AV1;
        public uint GetBitrateMode() => (uint)H264BitrateControlMode.CBR;
        public uint GetEncoderProfile() => 1; // Media Foundation Main 4:2:0, 8-bit
    }

    private sealed class FileSession : IRecordingSession
    {
        private readonly NativeSession _native;

        public Task Started => _native.Started;
        public Task<string> Completion { get; }

        public FileSession(RecorderOptions options, string folder, string program, WindowsForegroundWindow? follower)
        {
            var timestamp = DateTime.Now;
            var partial = CaptureFile.TemporaryPath(folder);
            _native = new NativeSession(Recorder.CreateRecorder(options), recorder => recorder.Record(partial),
                options.SourceOptions.RecordingSources[0], follower);
            Completion = FinalizeAsync(partial, folder, program, timestamp);
        }

        public void Stop() => _native.Stop();

        private async Task<string> FinalizeAsync(string partial, string folder, string program, DateTime timestamp)
        {
            try
            {
                await _native.Completion.ConfigureAwait(false);
            }
            catch
            {
                try { File.Delete(partial); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }

            return CaptureFile.Complete(partial, folder, program, timestamp);
        }
    }

    private sealed class ReplaySession : IReplaySession
    {
        private readonly ReplayBuffer _buffer;
        private readonly NativeSession _native;
        private readonly string _programFolder;

        public TimeSpan Available => _buffer.Available;
        public string? StorageNotice => _buffer.StorageNotice;
        public Task Started => _native.Started;
        public Task Completion { get; }

        public ReplaySession(NativeSession native, ReplayBuffer buffer, string programFolder)
        {
            _buffer = buffer;
            _programFolder = programFolder;
            _native = native;
            Completion = FinishAsync();
        }

        public void Stop()
        {
            _buffer.StopBuffering();
            _native.Stop();
        }

        public async Task<ReplaySaveResult> SaveAsync(string folder) =>
            new([await _buffer.SaveAsync(Path.Combine(folder, _programFolder), _programFolder).ConfigureAwait(false)]);

        private async Task FinishAsync()
        {
            try
            {
                var ended = await Task.WhenAny(_native.Completion, _buffer.Error).ConfigureAwait(false);
                if (ended == _buffer.Error)
                {
                    Stop();
                    try { await _native.Completion.ConfigureAwait(false); }
                    catch (InvalidOperationException) { }
                    throw await _buffer.Error.ConfigureAwait(false);
                }

                await _native.Completion.ConfigureAwait(false);
            }
            finally
            {
                await _buffer.DisposeAsync().ConfigureAwait(false);
            }

            if (_buffer.Error.IsCompletedSuccessfully)
            {
                throw await _buffer.Error.ConfigureAwait(false);
            }
        }
    }

    private sealed class NativeSession
    {
        private readonly Recorder _recorder;
        private readonly WindowsForegroundWindow? _foreground;
        private RecordingSourceBase? _followedSource;
        private WindowRecordingSource? _followedWindow;
        private DisplayRecordingSource? _followedDisplay;
        private WindowsForegroundWindow.Target? _pendingWindow;
        private bool _stopping;
        private readonly object _recorderLock = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;
        public Task Completion { get; }

        public NativeSession(Recorder recorder, Action<Recorder> start, RecordingSourceBase source,
            WindowsForegroundWindow? foreground)
        {
            _recorder = recorder;
            _foreground = foreground;
            if (foreground is not null)
            {
                _followedSource = source;
                _followedWindow = source as WindowRecordingSource;
                _followedDisplay = source as DisplayRecordingSource;
                _pendingWindow = foreground.LastTarget;
                foreground.Changed += Follow;
            }
            _recorder.OnStatusChanged += (_, args) =>
            {
                if (args.Status == RecorderStatus.Recording)
                {
                    _started.TrySetResult();
                }
            };
            _recorder.OnRecordingComplete += (_, _) =>
            {
                _started.TrySetCanceled();
                _finished.TrySetResult();
            };
            _recorder.OnRecordingFailed += (_, args) => Fail(new InvalidOperationException(args.Error));

            try
            {
                start(recorder);
            }
            catch (Exception error)
            {
                Fail(error);
            }

            Completion = ReleaseAsync();
            if (foreground is not null)
            {
                _ = FollowAfterStartupAsync();
            }
        }

        public void Stop()
        {
            lock (_recorderLock)
            {
                if (!_stopping && !_finished.Task.IsCompleted)
                {
                    _stopping = true;
                    _recorder.Stop();
                }
            }
        }

        private void Follow(WindowsForegroundWindow.Target? target)
        {
            lock (_recorderLock)
            {
                _pendingWindow = target;
                ApplyPendingWindow();
            }
        }

        private async Task FollowAfterStartupAsync()
        {
            try
            {
                await Started.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_recorderLock)
            {
                ApplyPendingWindow();
            }
        }

        private void ApplyPendingWindow()
        {
            if (_stopping || _finished.Task.IsCompleted || !Started.IsCompletedSuccessfully ||
                _followedSource is not { } source)
            {
                return;
            }

            var window = _pendingWindow is { } target && WindowsForegroundWindow.IsAvailable(target) ? target.Handle : 0;
            if (window == 0 ? source is DisplayRecordingSource : source is WindowRecordingSource current && current.Handle == window)
            {
                return;
            }

            var previousWindow = _followedWindow?.Handle;
            RecordingSourceBase next;
            try
            {
                if (window == 0)
                {
                    next = _followedDisplay ??= CreateDisplaySource(GetMainDisplayName());
                }
                else
                {
                    _followedWindow ??= CreateWindowSource(window);
                    _followedWindow.Handle = window;
                    next = _followedWindow;
                }
            }
            catch (InvalidOperationException)
            {
                return;
            }

            next.UseIdentityOf(source);
            next.OutputSize = source.OutputSize;
            next.Stretch = source.Stretch;
            if (_recorder.GetDynamicOptionsBuilder().SetUpdatedRecordingSource(next).Apply())
            {
                _followedSource = next;
            }
            else if (_followedWindow is not null && previousWindow is { } previous)
            {
                _followedWindow.Handle = previous;
            }
        }

        private void Fail(Exception error)
        {
            _started.TrySetCanceled();
            _finished.TrySetException(error);
        }

        private async Task ReleaseAsync()
        {
            try
            {
                await _finished.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_recorderLock)
                {
                    if (_foreground is not null)
                    {
                        _foreground.Changed -= Follow;
                    }

                    _recorder.Dispose();
                }
            }
        }
    }
}
