using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace FrameExtracting.App.Updates;

internal sealed record PortablePackage(string Version, HashSet<string> Files)
{
    internal const string Manifest = "frameextracting-package.txt";
    internal const string WorkPrefix = ".frameextracting-update-";
    internal static string Executable => OperatingSystem.IsWindows() ? "FrameExtracting.App.exe" : "FrameExtracting.App";
    internal static string Root => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static PortablePackage? Installed() => File.Exists(Path.Combine(Root, Manifest)) ? Read(Root) : null;

    internal static PortablePackage Read(string root, bool verifyFiles = false)
    {
        RejectLink(root);
        using var manifest = File.OpenText(SafePath(root, Manifest));
        var version = manifest.ReadLine();
        if (!GitHubUpdates.TryParseVersion(version, out _, out _)) throw new InvalidDataException("The portable package version is invalid.");
        var files = new HashSet<string>(Paths) { Manifest };
        while (manifest.ReadLine() is { } relative)
        {
            var path = SafePath(root, relative);
            if (!files.Add(relative) || (verifyFiles && !File.Exists(path)))
                throw new InvalidDataException($"Invalid portable package entry: {relative}");
        }

        if (!files.Contains(Executable) || !files.Contains("FrameExtracting.App.dll") ||
            !files.Contains(OperatingSystem.IsWindows() ? "coreclr.dll" : "libcoreclr.so"))
            throw new InvalidDataException("The portable package is missing required files.");
        return new(version!, files);
    }

    internal static string SafePath(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split('/'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.Any(char.IsControl) ||
                part.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                part.StartsWith(WorkPrefix, StringComparison.OrdinalIgnoreCase) ||
                (OperatingSystem.IsWindows() && IsWindowsDevice(part.Split('.')[0])))
                throw new InvalidDataException($"Invalid portable package path: {relative}");
            path = Path.Combine(path, part);
            RejectLink(path);
        }

        return path;
    }

    private static bool IsWindowsDevice(string name)
    {
        name = name.TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
             "123456789¹²³".Contains(name[3]));
    }

    internal static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The updater cannot use a redirected file or folder: {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static FileStream OpenLock(string root, FileShare share)
    {
        var state = Path.GetDirectoryName(CapturePreferences.DefaultPath)!;
        Directory.CreateDirectory(state);
        var key = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return new FileStream(Path.Combine(state, $"update-{id}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
    }

    internal static void Apply(string root, string payload, string backup)
    {
        RejectLink(backup);
        var current = Read(root);
        var next = Read(payload, verifyFiles: true);
        if (!GitHubUpdates.TryParseVersion(next.Version, out var version, out var prerelease) || prerelease ||
            !GitHubUpdates.IsNewer(version, current.Version))
            throw new InvalidDataException("The update is not newer than this copy.");

        var files = current.Files.Union(next.Files, Paths).OrderBy(file => Paths.Equals(file, Executable)).ToArray();
        foreach (var file in files)
        {
            var destination = SafePath(root, file);
            if (Directory.Exists(destination) || (!current.Files.Contains(file) && File.Exists(destination)))
                throw new IOException($"A file or folder conflicts with the update: {file}");
        }

        var moved = new List<(string Destination, string Backup)>();
        var installed = new List<string>();
        try
        {
            foreach (var file in files)
            {
                var destination = SafePath(root, file);
                if (File.Exists(destination))
                {
                    var old = SafePath(backup, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(old)!);
                    File.Move(destination, old);
                    moved.Add((destination, old));
                }
                if (!next.Files.Contains(file)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(SafePath(payload, file), destination);
                installed.Add(destination);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var failures = new List<Exception> { error };
            for (var index = installed.Count - 1; index >= 0; index--)
            {
                try { File.Delete(installed[index]); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { failures.Add(failure); }
            }
            for (var index = moved.Count - 1; index >= 0; index--)
            {
                var (destination, old) = moved[index];
                try { File.Move(old, destination); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { failures.Add(failure); }
            }
            if (failures.Count > 1) throw new AggregateException($"Some files could not be restored. The backup is in {backup}.", failures);
            throw;
        }
    }
}
