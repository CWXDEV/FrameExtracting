using System;
using Avalonia;

namespace FrameExtracting.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        string? startupStatus = null;
#if WINDOWS_CAPTURE
        if (WindowsSavedNotification.RegisterActivation())
        {
            return;
        }

        if (OperatingSystem.IsWindows() && CapturePreferences.Load(CapturePreferences.DefaultPath).StartAsAdministrator)
        {
            var (relaunched, status) = WindowsStartup.StartAsAdministrator(args);
            if (relaunched)
            {
                return;
            }

            startupStatus = status;
        }
#endif

        AppBuilder.Configure(() => new App { StartupStatus = startupStatus })
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }
}
