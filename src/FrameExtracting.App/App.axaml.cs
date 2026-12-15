using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FrameExtracting.App.Recording;

namespace FrameExtracting.App;

public partial class App : Application
{
    // More UI errors than this in a short time means the app is stuck failing: let it stop.
    private const int MaximumRecoveredErrors = 5;
    private static readonly TimeSpan RecoveredErrorWindow = TimeSpan.FromSeconds(30);
    private readonly long[] _recoveredErrors = new long[MaximumRecoveredErrors];
    private int _recoveredErrorCount;

    internal string? StartupStatus { get; init; }
    internal string? UpdateStatus { get; init; }
    internal string? PreviousFailure { get; init; }
    internal SingleInstance? Instance { get; init; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            IRecordingBackend? backend = null;
            string? backendStatus = null;
#if WINDOWS_CAPTURE
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                try
                {
                    var windowsBackend = new WindowsRecordingBackend();
                    backend = windowsBackend;
                    desktop.Exit += (_, _) => windowsBackend.Dispose();
                }
                catch (Exception error)
                {
                    AppLog.Error("Could not set up screen capture", error);
                    backendStatus = $"Could not set up screen capture. {AppLog.Describe(error)} Restart FrameExtracting to try again.";
                }
            }
#endif
            var window = new MainWindow(backend, updateStatus: UpdateStatus);
            desktop.MainWindow = window;
            if (StartupStatus is { } status)
            {
                window.ShowCaptureOptionsStatus(status);
            }
            if (backendStatus is not null)
            {
                window.ShowCaptureOptionsStatus(backendStatus);
            }
            if (OperatingSystem.IsWindows())
            {
                window.AttachTray(this);
                desktop.ShutdownRequested += (_, _) => window.FlushCapturePreferences();
                if (Array.Exists(desktop.Args ?? [], arg => arg == WindowsStartup.LaunchArgument))
                {
                    window.OpenInTray();
                }
            }

            Dispatcher.UIThread.UnhandledException += (_, args) =>
            {
                if (TryRecover(args.Exception))
                {
                    args.Handled = true;
                    window.ShowUnexpectedError(AppLog.Describe(args.Exception));
                }
            };

            window.Opened += ListenForSecondLaunch;
            void ListenForSecondLaunch(object? sender, EventArgs args)
            {
                window.Opened -= ListenForSecondLaunch;
                Instance?.Listen(() => Dispatcher.UIThread.Post(window.ShowFromTray));
                if (PreviousFailure is { } failure)
                {
                    Dispatcher.UIThread.Post(() => window.ShowPreviousFailure(failure), DispatcherPriority.Background);
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Logs a UI error and keeps the app running, unless errors keep coming.
    private bool TryRecover(Exception error)
    {
        var now = Stopwatch.GetTimestamp();
        var oldest = _recoveredErrors[_recoveredErrorCount % MaximumRecoveredErrors];
        var tooMany = _recoveredErrorCount >= MaximumRecoveredErrors
                      && Stopwatch.GetElapsedTime(oldest, now) < RecoveredErrorWindow;
        if (tooMany)
        {
            return false;
        }

        _recoveredErrors[_recoveredErrorCount % MaximumRecoveredErrors] = now;
        _recoveredErrorCount++;
        AppLog.Error("Recovered from an unexpected error", error);
        return true;
    }
}
