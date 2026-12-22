using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FrameExtracting.App.Recording.Replay;
using ScreenRecorderLib;

namespace FrameExtracting.App.Recording;

internal sealed partial class WindowsRecordingBackend : IRecordingBackend, IDisposable
{
    private const long MaximumNativeLogBytes = 10 * 1024 * 1024;
    private readonly WindowsForegroundWindow _foreground = new();
    private readonly bool _supportsAv1;

    public IReadOnlyList<VideoCodecChoice> VideoCodecs { get; }

    public WindowsRecordingBackend()
    {
        try
        {
            _supportsAv1 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26200) && Recorder.SupportsHardwareAv1();
        }
        catch (Exception error)
        {
            // At sign-in the graphics driver may not be ready to answer: offer the other codecs.
            Trace.TraceWarning("Could not check for AV1 hardware encoding: {0}", error);
        }
        var h264 = new VideoCodecChoice(VideoCodec.H264, "H.264");
        var hevc = new VideoCodecChoice(VideoCodec.Hevc, "HEVC (H.265)");
        var av1 = new VideoCodecChoice(VideoCodec.Av1, "AV1");
        VideoCodecs = _supportsAv1 ? [h264, hevc, av1] : [h264, hevc];
    }

    public IReadOnlyList<CaptureSource> GetSources()
    {
        var sources = new List<CaptureSource>
        {
            new("Desktop · main display", CaptureSourceKind.Desktop, ""),
            new("Active window", CaptureSourceKind.ActiveWindow, "")
        };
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

    // The desktop is whichever display is the main one now, and the active window is the one in use now.
    private CaptureSource ResolveSource(CaptureSource source) => source.Kind switch
    {
        CaptureSourceKind.Desktop => new CaptureSource(source.Name, CaptureSourceKind.Display, GetMainDisplayName()),
        CaptureSourceKind.ActiveWindow => WindowsForegroundWindow.GetMainWindow(_foreground.GetTarget()) is { } window
            ? new CaptureSource(source.Name, CaptureSourceKind.Window, window.Handle.ToString(CultureInfo.InvariantCulture))
            : throw new InvalidOperationException("Click the window you want to record first."),
        _ => source
    };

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
        var program = GetProgram(options.Source);
        outputFolder = Path.Combine(outputFolder, program);
        Directory.CreateDirectory(outputFolder);
        return new FileSession(recorder, outputFolder, program);
    }

    public IReplaySession StartReplay(RecordingOptions options, ReplayOptions replay)
    {
        CheckCodec(options);
        return new WindowsReplaySession(options, replay, ResolveSource, _foreground, GetProgram);
    }

    private void CheckCodec(RecordingOptions options)
    {
        if (options.Codec == VideoCodec.Av1 && !_supportsAv1)
        {
            throw new InvalidOperationException("AV1 requires Windows 11 25H2 or later and a supported hardware encoder.");
        }
    }

    // The program of a captured window, or the one in use on a captured display.
    private string GetProgram(CaptureSource source) => source.Kind == CaptureSourceKind.Window
        ? GetProgramFolderName(nint.Parse(source.Id, CultureInfo.InvariantCulture))
        : _foreground.GetTarget() is { } target ? GetProgramFolderName(target.Handle) : "desktop";

    private static string GetProgramFolderName(nint window)
    {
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
        CheckCodec(options);
        var target = options.Source;
        RecordingSourceBase source = target.Kind switch
        {
            CaptureSourceKind.Display => CreateDisplaySource(target.Id),
            CaptureSourceKind.Window => CreateWindowSource(nint.Parse(target.Id, CultureInfo.InvariantCulture)),
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };

        var initialSize = Recorder.GetOutputDimensionsForRecordingSources([source]).CombinedOutputSize;
        if (initialSize.Width < 2 || initialSize.Height < 2)
        {
            throw new InvalidOperationException("Could not determine the capture source resolution.");
        }

        var (width, height) = options.GetVideoSize((int)initialSize.Width, (int)initialSize.Height);
        var frameSize = new ScreenSize(width, height);
        // The aligned size can be a few pixels narrower than the source.
        source.OutputSize = frameSize;
        source.Stretch = StretchMode.UniformToFill;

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
            LogOptions = new LogOptions
            {
                IsLogEnabled = true,
                LogSeverityLevel = ScreenRecorderLib.LogLevel.Info,
                LogFilePath = PrepareNativeLog()
            },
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

    // The capture library appends to its log without limit, so keep one older log beside the current one
    // and check its size whenever a capture starts.
    private static string PrepareNativeLog()
    {
        var path = Path.Combine(AppLog.Folder, "capture.log");
        try
        {
            Directory.CreateDirectory(AppLog.Folder);
            if (new FileInfo(path) is { Exists: true, Length: > MaximumNativeLogBytes })
            {
                File.Move(path, Path.ChangeExtension(path, ".old.log"), overwrite: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not rotate the capture log: {0}", error.Message);
        }

        return path;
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

        public FileSession(RecorderOptions options, string folder, string program)
        {
            var timestamp = DateTime.Now;
            var partial = CaptureFile.TemporaryPath(folder);
            _native = new NativeSession(Recorder.CreateRecorder(options), recorder => recorder.Record(partial));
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

    private sealed class NativeSession
    {
        private readonly Recorder _recorder;
        private bool _stopping;
        private readonly object _recorderLock = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;
        public Task Completion { get; }

        public NativeSession(Recorder recorder, Action<Recorder> start)
        {
            _recorder = recorder;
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
                    _recorder.Dispose();
                }
            }
        }
    }
}
