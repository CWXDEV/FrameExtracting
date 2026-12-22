using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using FrameExtracting.App.Updates;

namespace FrameExtracting.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Windows starts sign-in entries in System32: work from the app folder instead.
        try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }

        AppLog.Start(args);
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            var error = eventArgs.ExceptionObject as Exception ?? new Exception(eventArgs.ExceptionObject?.ToString());
            AppLog.Crash("FrameExtracting stopped because of an unexpected error", error);
            AppLog.ShowFatal($"FrameExtracting stopped because of an unexpected error.{Environment.NewLine}{AppLog.Describe(error)}");
        };
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            AppLog.Error("A background task failed", eventArgs.Exception);
            eventArgs.SetObserved();
        };

        try
        {
            var result = Run(args);
            AppLog.Info($"Exited with code {result}");
            return result;
        }
        catch (Exception error)
        {
            AppLog.Crash("FrameExtracting could not keep running", error);
            AppLog.ShowFatal($"FrameExtracting could not keep running.{Environment.NewLine}{AppLog.Describe(error)}");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (GitHubUpdates.AssetName is not null && args is ["--apply-portable-update", var parent] && int.TryParse(parent, out var parentId))
            return PortableUpdater.ApplyAndRestart(parentId);

        var stateDirectory = Path.GetDirectoryName(CapturePreferences.DefaultPath)!;
        var showExisting = !Array.Exists(args, arg => arg == WindowsStartup.LaunchArgument);
        string? startupStatus = null;
#if WINDOWS_CAPTURE
        if (OperatingSystem.IsWindows() && CapturePreferences.Load(CapturePreferences.DefaultPath).StartAsAdministrator)
        {
            // A relaunched administrator process needs to take ownership itself.
            if (args is not ["--finish-portable-update", _, _])
            {
                using var probe = SingleInstance.TryAcquire(stateDirectory, showExisting);
                if (probe is null)
                {
                    AppLog.Info("Already running: handed over to the open copy");
                    return 0;
                }
            }

            var (relaunched, status) = WindowsStartup.StartAsAdministrator(args);
            if (relaunched)
            {
                AppLog.Info("Relaunched as administrator");
                return 0;
            }

            startupStatus = status;
            if (status is not null) AppLog.Warning(status);
        }
#endif

        string? updateStatus = null;
        if (GitHubUpdates.AssetName is not null && args is ["--finish-portable-update", var work, var helper] && int.TryParse(helper, out var helperId))
        {
            updateStatus = PortableUpdater.Finish(work, helperId);
            args = [];
        }

        using var instance = SingleInstance.TryAcquire(stateDirectory, showExisting);
        if (instance is null)
        {
            AppLog.Info("Already running: handed over to the open copy");
            return 0;
        }

        FileStream? packageLock = null;
        if (GitHubUpdates.AssetName is not null && File.Exists(Path.Combine(PortablePackage.Root, PortablePackage.Manifest)))
        {
            try
            {
                using var alone = PortablePackage.OpenLock(PortablePackage.Root, FileShare.None);
                PackageLeftovers.Remove(PortablePackage.Root);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Another copy runs from this folder. A later start cleans up.
            }

            try { packageLock = PortablePackage.OpenLock(PortablePackage.Root, FileShare.ReadWrite); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Could not lock the app folder, so this copy closed. An update may still be running", error);
                return 1;
            }
        }

        using var lifetimeLock = packageLock;
        var previousFailure = AppLog.TakePreviousFailure();
        AppLog.MarkRunning();
        var result = AppBuilder.Configure(() => new App
        {
            Instance = instance,
            StartupStatus = startupStatus,
            UpdateStatus = updateStatus,
            PreviousFailure = previousFailure
        })
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
        AppLog.MarkStopped();
        return result;
    }
}
