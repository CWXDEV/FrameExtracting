using System;
using System.Diagnostics;
using System.IO;
using Avalonia;
using FrameExtracting.App.Updates;

namespace FrameExtracting.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (GitHubUpdates.AssetName is not null && args is ["--apply-portable-update", var parent] && int.TryParse(parent, out var parentId))
            return PortableUpdater.ApplyAndRestart(parentId);

#if WINDOWS_CAPTURE
        if (WindowsSavedNotification.RegisterActivation())
        {
            return 0;
        }
#endif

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
                if (probe is null) return 0;
            }

            var (relaunched, status) = WindowsStartup.StartAsAdministrator(args);
            if (relaunched)
            {
                return 0;
            }

            startupStatus = status;
        }
#endif

        string? updateStatus = null;
        if (GitHubUpdates.AssetName is not null && args is ["--finish-portable-update", var work, var helper] && int.TryParse(helper, out var helperId))
        {
            updateStatus = PortableUpdater.Finish(work, helperId);
            args = [];
        }

        using var instance = SingleInstance.TryAcquire(stateDirectory, showExisting);
        if (instance is null) return 0;

        FileStream? packageLock = null;
        if (GitHubUpdates.AssetName is not null && File.Exists(Path.Combine(PortablePackage.Root, PortablePackage.Manifest)))
        {
            try { packageLock = PortablePackage.OpenLock(PortablePackage.Root, FileShare.ReadWrite); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine(error);
                return 1;
            }
        }

        using var lifetimeLock = packageLock;
        return AppBuilder.Configure(() => new App
        {
            Instance = instance,
            StartupStatus = startupStatus,
            UpdateStatus = updateStatus
        })
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }
}
