using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace FrameExtracting.App;

[SupportedOSPlatform("windows")]
internal static class WindowsStartup
{
    internal const string LaunchArgument = "--startup";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "FrameExtracting";
    private const int ElevationCancelled = 1223;

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(EntryName) is string { Length: > 0 };
    }

    public static void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            existing?.DeleteValue(EntryName, throwOnMissingValue: false);
            return;
        }

        var (executable, assembly) = GetLaunchTarget();
        var command = $"\"{executable}\"";
        if (assembly is not null)
        {
            command += $" \"{assembly}\"";
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(EntryName, $"{command} {LaunchArgument}", RegistryValueKind.String);
    }

    public static (bool Relaunched, string? Status) StartAsAdministrator(string[] args)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                return (false, null);
            }

            var (executable, assembly) = GetLaunchTarget();
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory
            };
            if (assembly is not null)
            {
                start.ArgumentList.Add(assembly);
            }

            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start);
            if (process is not null)
            {
                return (true, null);
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ElevationCancelled)
        {
            return (false, "Administrator request cancelled. Started in standard mode.");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
        }

        return (false, "Could not start in administrator mode. Started in standard mode.");
    }

    internal static (string Executable, string? Assembly) GetLaunchTarget()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The app executable could not be located.");
        var assembly = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? typeof(WindowsStartup).Assembly.Location : null;
        return (executable, assembly);
    }
}
