using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

    // Task Manager's on/off switch for Run entries: the first byte is even while the entry may run.
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private static readonly byte[] Approved = [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    // On only when the Run entry exists and Task Manager has not disabled it.
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(EntryName) is not string { Length: > 0 })
        {
            return false;
        }

        using var approval = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return approval?.GetValue(EntryName) is not byte[] { Length: > 0 } flags || (flags[0] & 1) == 0;
    }

    public static void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            existing?.DeleteValue(EntryName, throwOnMissingValue: false);
            using var existingApproval = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            existingApproval?.DeleteValue(EntryName, throwOnMissingValue: false);
            return;
        }

        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            key.SetValue(EntryName, GetCommand(), RegistryValueKind.String);
        }

        // Clear a disabled mark Task Manager may have left, or Windows skips the entry at sign-in.
        using var approval = Registry.CurrentUser.CreateSubKey(ApprovedKey);
        approval.SetValue(EntryName, Approved, RegistryValueKind.Binary);
    }

    // Points an existing entry back at this executable when its target is gone, for example after
    // the install folder moved or the executable was renamed. A missing entry stays missing.
    public static void Repair()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(EntryName) is not string { Length: > 0 } command)
        {
            return;
        }

        if (GetExecutable(command) is { } target && File.Exists(target)
            && command.Contains(LaunchArgument, StringComparison.Ordinal))
        {
            return;
        }

        key.SetValue(EntryName, GetCommand(), RegistryValueKind.String);
    }

    private const string CompatibilityKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    // "Run this program as an administrator" in the exe's Compatibility tab makes Windows refuse
    // the Run entry at sign-in without a message, though the same command works from Win+R.
    public static bool IsBlockedByRunAsAdministrator()
    {
        var (executable, _) = GetLaunchTarget();
        return HasRunAsAdministrator(Registry.CurrentUser, executable)
               || HasRunAsAdministrator(Registry.LocalMachine, executable);
    }

    private static bool HasRunAsAdministrator(RegistryKey root, string executable)
    {
        using var key = root.OpenSubKey(CompatibilityKey);
        if (key is null)
        {
            return false;
        }

        foreach (var name in key.GetValueNames())
        {
            if (string.Equals(name, executable, StringComparison.OrdinalIgnoreCase)
                && key.GetValue(name) is string flags
                && flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains("RUNASADMIN", StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetCommand()
    {
        var (executable, assembly) = GetLaunchTarget();
        var command = $"\"{executable}\"";
        if (assembly is not null)
        {
            command += $" \"{assembly}\"";
        }

        return $"{command} {LaunchArgument}";
    }

    private static string? GetExecutable(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }

        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? command[..(exe + 4)] : null;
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
