using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FrameExtracting.App.Recording;

namespace FrameExtracting.App;

public partial class App : Application
{
    internal string? StartupStatus { get; init; }
    internal string? UpdateStatus { get; init; }
    internal SingleInstance? Instance { get; init; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            IRecordingBackend? backend = null;
#if WINDOWS_CAPTURE
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var windowsBackend = new WindowsRecordingBackend();
                backend = windowsBackend;
                desktop.Exit += (_, _) => windowsBackend.Dispose();
            }
#endif
            var window = new MainWindow(backend, updateStatus: UpdateStatus);
            desktop.MainWindow = window;
            if (StartupStatus is { } status)
            {
                window.ShowCaptureOptionsStatus(status);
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

            window.Opened += ListenForSecondLaunch;
            void ListenForSecondLaunch(object? sender, EventArgs args)
            {
                window.Opened -= ListenForSecondLaunch;
                Instance?.Listen(() => Dispatcher.UIThread.Post(window.ShowFromTray));
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
