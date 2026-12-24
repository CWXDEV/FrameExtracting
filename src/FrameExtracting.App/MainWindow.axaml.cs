using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FrameExtracting.App.Recording;
using FrameExtracting.App.Recording.Replay;

namespace FrameExtracting.App;

public partial class MainWindow : Window
{
    private readonly IRecordingBackend? _backend;
    private IRecordingSession? _session;
    private IReplaySession? _replay;
    private Task _replayRun = Task.CompletedTask;
    private bool _recordingRequested;
    private bool _stoppingRecording;
    private readonly DispatcherTimer _replayTimer;
    private bool _stoppingReplay;
    private static readonly TimeSpan ShortestShortcutReplay = TimeSpan.FromSeconds(1);
    private bool _savingReplay;
    private string? _loggedReplayWait;
    private readonly HashSet<string> _notifiedStorageNotices = [];
    private string _shownStorageNotice = "";
    private bool _closing;
    private bool _pickingFolder;
    private bool _compactLayout;
    private TrayIcon? _trayIcon;
    private readonly NativeMenuItem _trayRecording = new();
    private readonly NativeMenuItem _trayReplay = new();
    private readonly NativeMenuItem _traySaveReplay = new("Save replay");
    private string _replayFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameExtracting", "ReplayCache");
    private string _outputFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "FrameExtracting");

    public MainWindow() : this(null) { }

    internal MainWindow(IRecordingBackend? backend, string? capturePreferencesPath = null, string? updateStatus = null)
    {
        InitializeComponent();
        _backend = backend;
        _capturePreferencesPath = capturePreferencesPath ?? CapturePreferences.DefaultPath;
        var preferences = CapturePreferences.Load(_capturePreferencesPath);
        InitializeUpdates(preferences.CheckForUpdatesOnStartup, updateStatus);
        WindowsCaptureControls.IsVisible = OperatingSystem.IsWindows() && backend is not null;
        CaptureIndicatorToggle.IsCheckedChanged += (_, _) => UpdateCaptureIndicator();
        Closed += (_, _) => _captureIndicator?.Close();
        Closed += (_, _) => CloseNotificationOverlay();
        Closed += (_, _) => _restoreReplayTimer.Stop();
        SetOutputFolder(_outputFolder);
        SetReplayFolder(_replayFolder);
        _replayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _replayTimer.Tick += (_, _) => UpdateReplayAvailability();
        ReplayStorage.SelectionChanged += (_, _) => UpdateControls();
        Closing += OnClosing;
        Opened += (_, _) => InitializeShortcuts();
        Opened += RestoreReplayOnOpen;
        _restoreReplayTimer.Tick += (_, _) => TryRestoreReplay();
        SourcePicker.SelectionChanged += (_, _) => UpdateControls();
        if (backend is null)
        {
            RecordingStatus.Text = "This build supports capture on Windows 11 x64.";
            UpdateControls();
            return;
        }

        VideoCodecPicker.ItemsSource = backend.VideoCodecs;
        RestoreCapturePreferences(preferences);
        RefreshSources(this, new RoutedEventArgs());
        TrackCapturePreferences();
        InitializeStartupOption();
        InitializeSessionEvents();
    }


    private void ArrangeCaptureWorkspace(object? sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 734;
        if (_compactLayout == compact)
        {
            return;
        }

        _compactLayout = compact;
        CaptureWorkspace.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        CaptureWorkspace.RowDefinitions[1].Height = compact ? GridLength.Auto : new GridLength(0);
        CaptureWorkspace.ColumnSpacing = compact ? 0 : 16;
        CaptureWorkspace.RowSpacing = compact ? 16 : 0;
        Grid.SetColumn(CaptureSettingsColumn, compact ? 0 : 1);
        Grid.SetRow(CaptureSettingsColumn, compact ? 1 : 0);
        Grid.SetColumn(UpdateBannerActions, compact ? 0 : 1);
        Grid.SetRow(UpdateBannerActions, compact ? 1 : 0);
        UpdateBannerActions.Margin = compact ? new Thickness(0, 12, 0, 0) : default;
    }

    internal void AttachTray(Application application)
    {
        var open = new NativeMenuItem("Open FrameExtracting");
        var quit = new NativeMenuItem("Quit");
        using var iconStream = AssetLoader.Open(new Uri("avares://FrameExtracting/Assets/FrameExtracting.ico"));
        var icon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "FrameExtracting",
            Menu = new NativeMenu
            {
                Items = { open, _trayRecording, _trayReplay, _traySaveReplay, new NativeMenuItemSeparator(), quit }
            }
        };

        _trayIcon = icon;
        icon.Clicked += (_, _) => ShowFromTray();
        open.Click += (_, _) => ShowFromTray();
        _trayRecording.Click += (_, _) => ToggleRecording(null, new RoutedEventArgs());
        _trayReplay.Click += (_, _) => ToggleReplay(null, new RoutedEventArgs());
        _traySaveReplay.Click += (_, _) => SaveReplay(null, new RoutedEventArgs());
        quit.Click += (_, _) =>
        {
            _closing = true;
            Close();
        };
        TrayIcon.SetIcons(application, new TrayIcons { icon });
        UpdateTray();
    }

    internal void ShowFromTray()
    {
        if (_closing)
        {
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void UpdateTray()
    {
        if (_trayIcon is null)
        {
            return;
        }

        _trayRecording.Header = (string)RecordingButton.Content!;
        _trayRecording.IsEnabled = !_closing && RecordingButton.IsEnabled;
        _trayReplay.Header = (string)ReplayButton.Content!;
        _trayReplay.IsEnabled = !_closing && ReplayButton.IsEnabled;
        _traySaveReplay.IsEnabled = !_closing && SaveReplayButton.IsEnabled;
        _trayIcon.ToolTipText = _session is not null ? "FrameExtracting · Recording"
            : _replay is not null ? "FrameExtracting · Replay enabled" : "FrameExtracting";
    }


    private void RefreshSources(object? sender, RoutedEventArgs args)
    {
        if (_backend is null)
        {
            return;
        }

        var selected = SourcePicker.SelectedItem as CaptureSource;
        _refreshingSources = true;
        try
        {
            var sources = _backend.GetSources();
            var matches = sources.Where(source => CaptureSourcePreference.FromSource(source) == _preferredSource).ToArray();
            var current = selected is null ? null
                : sources.FirstOrDefault(source => source.Kind == selected.Kind && source.Id == selected.Id);
            var keepCurrent = selected is not null && CaptureSourcePreference.FromSource(selected) == _preferredSource
                ? current : null;
            SourcePicker.ItemsSource = sources;
            SourcePicker.SelectedItem = keepCurrent ?? (matches.Length == 1 ? matches[0] : null)
                ?? sources.FirstOrDefault(source => source.Kind == CaptureSourceKind.ActiveWindow)
                ?? current ?? sources.FirstOrDefault();
            RecordingStatus.Text = sources.Count == 0 ? "No displays or windows are available." : "Ready";
        }
        catch (Exception error)
        {
            SourcePicker.ItemsSource = null;
            RecordingStatus.Text = $"Could not list capture sources. {error.Message}";
        }
        finally
        {
            _refreshingSources = false;
        }

        UpdateControls();
    }

    private async void ChooseOutputFolder(object? sender, RoutedEventArgs args)
    {
        if (await PickFolderAsync("Choose output folder", _outputFolder, _replayFolder) is { } path)
        {
            SetOutputFolder(path);
            ScheduleCapturePreferencesSave();
        }
    }

    private async Task<string?> PickFolderAsync(string title, string currentPath, string otherPath)
    {
        _pickingFolder = true;
        FolderStatus.IsVisible = false;
        try
        {
            var startPath = Directory.Exists(currentPath) ? currentPath : Path.GetDirectoryName(currentPath);
            using var startFolder = string.IsNullOrEmpty(startPath)
                ? null
                : await StorageProvider.TryGetFolderFromPathAsync(startPath);
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = startFolder
            });
            using var folder = folders.FirstOrDefault();
            var path = folder?.TryGetLocalPath();
            if (path is not null && IsSameFolder(path, otherPath))
            {
                FolderStatus.Text = "Choose a different folder for the output and replay cache.";
                FolderStatus.IsVisible = true;
                return null;
            }
            return path;
        }
        catch (Exception error)
        {
            FolderStatus.Text = $"Could not open the folder picker. {error.Message}";
            FolderStatus.IsVisible = true;
            return null;
        }
        finally
        {
            _pickingFolder = false;
        }
    }

    private static bool IsSameFolder(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private void SetOutputFolder(string path)
    {
        _outputFolder = path;
        SetFolderLabel(OutputFolderLabel, path);
    }

    private static void SetFolderLabel(TextBlock label, string path)
    {
        label.Text = path;
        ToolTip.SetTip(label, path);
    }

    private async void ToggleRecording(object? sender, RoutedEventArgs args)
    {
        if (_session is not null)
        {
            StopRecording();
            return;
        }

        if (_closing || _recordingRequested || _stoppingReplay || _backend is null ||
            SourcePicker.SelectedItem is not CaptureSource source)
        {
            return;
        }

        var options = GetRecordingOptions(source);
        var resumeReplay = _replay is not null;
        _recordingRequested = true;
        UpdateControls();
        try
        {
            if (resumeReplay)
            {
                RecordingStatus.Text = "Waiting for replay to stop…";
                StopReplay();
                await _replayRun;
            }

            if (_closing)
            {
                return;
            }

            RecordingStatus.Text = "Starting capture…";
            AppLog.Info($"Recording starts: {Describe(options)}");
            var session = _backend.Start(options, _outputFolder);
            _session = session;
            UpdateControls();

            try
            {
                await session.Started;
                if (!_stoppingRecording)
                {
                    var codec = _backend.VideoCodecs.First(choice => choice.Codec == options.Codec);
                    RecordingStatus.Text = $"Recording in {codec.Name}";
                    UpdateCaptureIndicator();
                }
            }
            catch (OperationCanceledException)
            {
                // Completion carries the outcome if capture ended during startup.
            }

            var path = await session.Completion;
            RecordingStatus.Text = $"Saved {path}";
            AppLog.Info($"Recording saved: {path}");
            Notify("Recording saved", path, Path.GetDirectoryName(path));
        }
        catch (Exception error)
        {
            AppLog.Error(_session is null ? "Could not start recording" : "Recording failed", error);
            RecordingStatus.Text = _session is null
                ? $"Could not start recording. {error.Message}"
                : $"Recording failed. {error.Message}";
        }
        finally
        {
            _session = null;
            _recordingRequested = false;
            _stoppingRecording = false;
            UpdateControls();
            if (_closing)
            {
                Close();
            }
            else if (resumeReplay && _replay is null)
            {
                _replayRun = RunReplayAsync(options);
            }
        }
    }

    private void StopRecording()
    {
        if (_session is not { } session || _stoppingRecording)
        {
            return;
        }

        _stoppingRecording = true;
        RecordingStatus.Text = "Saving recording…";
        UpdateControls();
        session.Stop();
    }

    private async void ChooseReplayFolder(object? sender, RoutedEventArgs args)
    {
        if (await PickFolderAsync("Choose replay cache folder", _replayFolder, _outputFolder) is { } path)
        {
            SetReplayFolder(path);
            ScheduleCapturePreferencesSave();
        }
    }

    private void SetReplayFolder(string path)
    {
        _replayFolder = path;
        SetFolderLabel(ReplayFolderLabel, path);
    }

    private void ToggleReplay(object? sender, RoutedEventArgs args)
    {
        if (_closing || _recordingRequested)
        {
            return;
        }

        if (_restoreReplayTimer.IsEnabled)
        {
            _restoreReplayTimer.Stop();
            _loggedReplayWait = null;
            RememberReplayEnabled(false);
            ReplayStatus.Text = "";
            UpdateControls();
            return;
        }

        if (_replay is not null)
        {
            RememberReplayEnabled(false);
            StopReplay();
            return;
        }

        if (_backend is not null && SourcePicker.SelectedItem is CaptureSource source)
        {
            _replayRun = RunReplayAsync(GetRecordingOptions(source));
            if (_replay is not null)
            {
                RememberReplayEnabled(true);
            }
        }
    }

    private static string Describe(RecordingOptions options) =>
        $"{options.Source.Name}, {options.Codec} at {options.FramesPerSecond} fps and {options.BitrateMbps} Mbps, " +
        $"desktop audio {(options.DesktopAudio ? "on" : "off")}, microphone {(options.Microphone ? "on" : "off")}";

    private async Task RunReplayAsync(RecordingOptions recordingOptions, bool restoring = false)
    {
        try
        {
            var options = new ReplayOptions(TimeSpan.FromSeconds((double)(ReplaySeconds.Value ?? 30)),
                SelectedReplayStorage, _replayFolder);
            if (!_replayLeftoversDeleted)
            {
                _replayLeftoversDeleted = true;
                ReplayRing.DeleteLeftovers(_replayFolder);
            }

            // While it waits to start, replay tries again every few seconds: log the first try only.
            if (_loggedReplayWait is null)
            {
                AppLog.Info($"Replay starts: {Describe(recordingOptions)}, {options.Duration.TotalSeconds:0} s kept in {options.Storage}");
            }

            var replay = _backend!.StartReplay(recordingOptions, options);
            _replay = replay;
            _notifiedStorageNotices.Clear();
            ReplayStatus.Text = "Enabling replay…";
            UpdateControls();
            _replayTimer.Start();
            await replay.Completion;
            _loggedReplayWait = null;
            AppLog.Info("Replay stopped");
            ReplayStatus.Text = _recordingRequested && !_closing ? "Replay paused during recording" : "";
        }
        catch (Exception error)
        {
            if (restoring && _replayEnabledPreference && !_closing && !_recordingRequested &&
                _replay?.Started.IsCompletedSuccessfully != true)
            {
                if (_loggedReplayWait != error.Message)
                {
                    _loggedReplayWait = error.Message;
                    AppLog.Error("Replay could not start yet and will try again", error);
                }

                ReplayStatus.Text = $"Waiting to start replay. {error.Message}";
                _restoreReplayTimer.Start();
            }
            else
            {
                _loggedReplayWait = null;
                AppLog.Error("Replay stopped because of an error", error);
                ReplayStatus.Text = $"Replay stopped. {error.Message}";
            }
        }
        finally
        {
            _replayTimer.Stop();
            _replay = null;
            _stoppingReplay = false;
            ReleaseReplayMemory();
            UpdateControls();
            if (_closing && !_recordingRequested)
            {
                Close();
            }
        }
    }

    private async void SaveReplay(object? sender, RoutedEventArgs args) => await SaveReplayAsync();

    private async Task SaveReplayAsync(bool fromShortcut = false)
    {
        if (_closing || _recordingRequested || _replay is not { } replay || _stoppingReplay)
        {
            return;
        }

        if (_savingReplay)
        {
            // One save at a time. The next one becomes possible once the buffer has started over.
            AppLog.Info("Replay save skipped: the previous clip is still being saved");
            Notify("Replay still saving", "Wait until the current clip is saved, then try again.", kind: NotificationKind.Warning);
            return;
        }

        // A key pressed twice by accident would save a clip of a split second.
        if (fromShortcut && replay.Available < ShortestShortcutReplay)
        {
            return;
        }

        _savingReplay = true;
        ReplayStatus.Text = "Saving replay…";
        UpdateControls();
        try
        {
            var output = _outputFolder;
            AppLog.Info($"Replay save asked for with {replay.Available.TotalSeconds:0.0} s available");
            var path = await replay.SaveAsync(output);
            AppLog.Info($"Replay saved: {path}");
            Notify("Replay saved", path, Path.GetDirectoryName(path));
            if (ReferenceEquals(_replay, replay) && !_stoppingReplay)
            {
                ReplayStatus.Text = $"Saved {path}";
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Could not save replay", error);
            if (ReferenceEquals(_replay, replay) && !_stoppingReplay)
            {
                ReplayStatus.Text = $"Could not save replay. {error.Message}";
            }

#if WINDOWS_CAPTURE
            // Saves from a shortcut usually happen with the window hidden.
            for (var cause = error; cause is not null; cause = cause.InnerException)
            {
                if (cause is GpuReplayCache.LostException)
                {
                    Notify("Replay not saved", GpuReplayCache.LostMessage, kind: NotificationKind.Warning);
                    break;
                }
            }
#endif
        }
        finally
        {
            _savingReplay = false;
            UpdateControls();
            UpdateReplayAvailability();
        }
    }

    // The buffer's fragments live on the large object heap, which an idle app would otherwise not collect
    // or hand back to Windows until something else triggers a full GC.
    private static void ReleaseReplayMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private void StopReplay()
    {
        if (_replay is not { } replay || _stoppingReplay)
        {
            return;
        }

        _stoppingReplay = true;
        _replayTimer.Stop();
        ReplayStatus.Text = _recordingRequested ? "Pausing replay…" : "Stopping replay…";
        UpdateControls();
        replay.Stop();
    }

    private void UpdateReplayAvailability()
    {
        if (_replay is not { } replay)
        {
            return;
        }

        var available = replay.Available;
        UpdateSaveReplayButton(available);
        // Once replay runs, the status line shows only a storage notice, and hides when there is none.
        if (ReplayStatus.Text == "Enabling replay…" && available > TimeSpan.Zero ||
            ReplayStatus.Text == _shownStorageNotice)
        {
            _shownStorageNotice = replay.StorageNotice ?? "";
            ReplayStatus.Text = _shownStorageNotice;
        }

        NotifyStorageNotice(replay.StorageNotice);
    }

    // VRAM problems reach the user even with the window in the tray: one notification per kind and replay
    // session, except that a lost graphics device is reported again once VRAM has worked in between.
    private void NotifyStorageNotice(string? notice)
    {
        if (notice is null)
        {
            _notifiedStorageNotices.Remove(GpuReplayCache.LostNotice);
            return;
        }

        if (!_notifiedStorageNotices.Add(notice))
        {
            return;
        }

#if WINDOWS_CAPTURE
        var (title, details) = notice switch
        {
            GpuReplayCache.LostNotice => ("Graphics driver reset",
                "Replay footage stored in VRAM was lost; buffering continues in RAM."),
            GpuReplayCache.FullNotice => ("Replay switched to RAM", "Not enough VRAM is free for the replay buffer."),
            _ => ("Replay switched to RAM", "VRAM storage is not available on this graphics card.")
        };
        Notify(title, details, kind: NotificationKind.Warning);
#endif
    }

    private int SelectedFrameRate => FrameRate.SelectedIndex == 1 ? 30 : 60;
    private ReplayStorageKind SelectedReplayStorage => ReplayStorage.SelectedIndex switch
    {
        1 => ReplayStorageKind.Disk,
        2 => ReplayStorageKind.Gpu,
        _ => ReplayStorageKind.Memory
    };
    private int SelectedBitrate => Math.Clamp((int)(VideoBitrate.Value ?? 12), 1, 200);
    private int SelectedMicrophoneVolume => (int)Math.Round(MicrophoneVolume.Value);
    private VideoCodec SelectedCodec => (VideoCodecPicker.SelectedItem as VideoCodecChoice)?.Codec ?? VideoCodec.H264;

    private RecordingOptions GetRecordingOptions(CaptureSource source) =>
        new(source, SelectedFrameRate, DesktopAudio.IsChecked == true, Microphone.IsChecked == true,
            SelectedCodec, CaptureResolutionPicker.SelectedIndex == 1, SelectedBitrate, SelectedMicrophoneVolume,
            SeparateMicrophoneTrack.IsChecked == true);


    private void UpdateControls()
    {
        var idle = !_closing && !_recordingRequested;
        var canConfigure = idle && _backend is not null && _replay is null;
        var hasSource = _backend is not null && SourcePicker.SelectedItem is not null;
        FolderButton.IsEnabled = idle && _backend is not null && !_savingReplay;
        SourcePicker.IsEnabled = RefreshSourcesButton.IsEnabled =
            DesktopAudio.IsEnabled = Microphone.IsEnabled = FrameRate.IsEnabled =
            CaptureResolutionPicker.IsEnabled = VideoBitrate.IsEnabled = canConfigure;
        VideoCodecPicker.IsEnabled = canConfigure;
        MicrophoneVolume.IsEnabled = canConfigure && Microphone.IsChecked == true;
        SeparateMicrophoneTrack.IsEnabled = canConfigure && Microphone.IsChecked == true && DesktopAudio.IsChecked == true;
        ReplaySeconds.IsEnabled = ReplayStorage.IsEnabled = ReplayFolderButton.IsEnabled = canConfigure;
        VramReplayWarning.IsVisible = SelectedReplayStorage == ReplayStorageKind.Gpu;
        RecordingButton.IsEnabled = !_closing && (_session is not null
            ? !_stoppingRecording
            : idle && !_stoppingReplay && hasSource);
        RecordingButton.Content = _session is null ? "Start recording" : "Stop recording";
        var replayEnabled = _replay is not null || _restoreReplayTimer.IsEnabled;
        ReplayButton.IsEnabled = idle && !_stoppingReplay && (replayEnabled || hasSource);
        ReplayButton.Content = replayEnabled ? "Disable replay" : "Enable replay";
        UpdateSaveReplayButton(_stoppingReplay ? TimeSpan.Zero : _replay?.Available ?? TimeSpan.Zero);
        UpdateCaptureIndicator();
    }

    private void UpdateSaveReplayButton(TimeSpan available)
    {
        SaveReplayButton.IsEnabled = available > TimeSpan.Zero && !_closing && !_recordingRequested &&
            !_savingReplay && !_stoppingReplay;
        UpdateTray();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_trayIcon is not null && !_closing && args.CloseReason == WindowCloseReason.WindowClosing)
        {
            args.Cancel = true;
            Hide();
            return;
        }

        if (CancelUpdatePreparation())
        {
            args.Cancel = true;
            return;
        }

        if (!_recordingRequested && _replay is null)
        {
            return;
        }

        // Windows is signing out, restarting or shutting down. The replay buffer ends with the app, so close
        // now instead of holding Windows on its sign-out screen, still capturing, while the replay stops.
        if (args.CloseReason == WindowCloseReason.OSShutdown && !_recordingRequested)
        {
            return;
        }

        args.Cancel = true;
        _closing = true;
        StopRecording();
        StopReplay();
    }
}
