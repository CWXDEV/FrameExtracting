using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FrameExtracting.App.Updates;

internal static class PortableUpdater
{
    private const string ResultFile = "result.txt";
    private const string PackagePrefix = "FrameExtracting/";
    private const long ExpandedLimit = 1024L * 1024 * 1024;
    private const string HelperFolder = "helper";
    private const string BackupFolder = "backup";
    private const string Success = "FrameExtracting updated successfully.";

    internal static string CreateWork(string root)
    {
        PortablePackage.RejectLink(root);
        return Directory.CreateDirectory(Path.Combine(root, PortablePackage.WorkPrefix + Guid.NewGuid().ToString("N"))).FullName;
    }

    internal static async Task PrepareAsync(string work, PortablePackage installed, ReleaseUpdate update,
        IProgress<int> progress, CancellationToken cancellation)
    {
        var archive = Path.Combine(work, "download");
        await GitHubUpdates.DownloadAsync(update, archive, progress, cancellation).ConfigureAwait(false);
        await Task.Run(() =>
        {
            var payload = Path.Combine(work, "payload");
            Extract(archive, payload, update.Asset.EndsWith(".zip", StringComparison.Ordinal), cancellation);
            if (PortablePackage.Read(payload, verifyFiles: true).Version != update.Tag[1..])
                throw new InvalidDataException("The package version did not match the GitHub release.");
            File.Delete(archive);

            // The helper runs from a separate copy so the runtime files in the installation can be replaced.
            var helper = Path.Combine(work, HelperFolder);
            foreach (var file in installed.Files)
            {
                cancellation.ThrowIfCancellationRequested();
                var source = PortablePackage.SafePath(PortablePackage.Root, file);
                var destination = PortablePackage.SafePath(helper, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
        }, cancellation).ConfigureAwait(false);
    }

    internal static void Extract(string archive, string payload, bool windowsZip, CancellationToken cancellation)
    {
        long remaining = ExpandedLimit;
        Directory.CreateDirectory(payload);
        if (windowsZip)
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                    throw new InvalidDataException("Links are not allowed in an update archive.");
                if (entry.FullName.EndsWith('/'))
                {
                    ExtractDirectory(payload, entry.FullName);
                    continue;
                }
                using var content = entry.Open();
                ExtractFile(payload, entry.FullName, content, entry.Length, ref remaining, cancellation);
            }
            return;
        }

        using var compressed = File.OpenRead(archive);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.EntryType == TarEntryType.Directory)
            {
                ExtractDirectory(payload, entry.Name);
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                throw new InvalidDataException("The update archive contains an unsupported file type.");

            var path = ExtractFile(payload, entry.Name, entry.DataStream ?? Stream.Null, entry.Length, ref remaining, cancellation);
            if (!OperatingSystem.IsWindows() && entry.Name == PackagePrefix + PortablePackage.Executable)
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static void ExtractDirectory(string payload, string name)
    {
        if (name.TrimEnd('/') == PackagePrefix.TrimEnd('/')) return;
        Directory.CreateDirectory(ArchivePath(payload, name.TrimEnd('/')));
    }

    private static string ExtractFile(string payload, string name, Stream source, long length, ref long remaining,
        CancellationToken cancellation)
    {
        if (length < 0 || length > remaining) throw new InvalidDataException("The extracted update would be too large.");
        remaining -= length;
        var path = ArchivePath(payload, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            length -= read;
            if (length < 0) throw new InvalidDataException("Invalid file size in the update archive.");
            destination.Write(buffer, 0, read);
        }
        if (length != 0) throw new InvalidDataException("The update archive is incomplete.");
        return path;
    }

    private static string ArchivePath(string payload, string name) => name.StartsWith(PackagePrefix, StringComparison.Ordinal)
        ? PortablePackage.SafePath(payload, name[PackagePrefix.Length..])
        : throw new InvalidDataException("The update archive has an invalid layout.");

    internal static void Start(string work) => StartProcess(Path.Combine(work, HelperFolder), "--apply-portable-update",
        Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

    internal static int ApplyAndRestart(int parentId)
    {
        var helper = PortablePackage.Root;
        var work = Path.GetDirectoryName(helper);
        var root = work is null ? null : Path.GetDirectoryName(work);
        if (root is null || work is null || Path.GetFileName(helper) != HelperFolder || !IsWorkName(Path.GetFileName(work))) return 1;
        string result;
        try
        {
            PortablePackage.RejectLink(helper);
            PortablePackage.RejectLink(work);
            if (!WaitForExit(parentId)) throw new IOException("Close FrameExtracting before applying the update.");
            FileStream gate;
            try { gate = PortablePackage.OpenLock(root, FileShare.None); }
            catch (IOException error) { throw new IOException("Close any other copies from this folder and try again.", error); }
            using (gate)
                PortablePackage.Apply(root, Path.Combine(work, "payload"), Path.Combine(work, BackupFolder));
            result = Success;
        }
        catch (AggregateException error)
        {
            ReportFailure(work, error.Message);
            return 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception)
        {
            result = "Could not install the update. " + error.Message;
        }

        try
        {
            File.WriteAllText(PortablePackage.SafePath(work, ResultFile), result);
            StartProcess(root, "--finish-portable-update", Path.GetFileName(work), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            ReportFailure(work, result + Environment.NewLine + error.Message);
            return 1;
        }
    }

    internal static string? Finish(string workName, int helperId)
    {
        if (!IsWorkName(workName) || !WaitForExit(helperId)) return null;
        var work = Path.Combine(PortablePackage.Root, workName);
        try
        {
            PortablePackage.RejectLink(work);
            var result = File.ReadAllText(PortablePackage.SafePath(work, ResultFile));
            RemoveWork(work);
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // An update that stopped halfway leaves files of the installation in its backup, and they may exist nowhere else.
    internal static bool HoldsOnlyCopy(string work)
    {
        PortablePackage.RejectLink(work);
        var backup = Path.Combine(work, BackupFolder);
        PortablePackage.RejectLink(backup);
        var result = Path.Combine(work, ResultFile);
        return Directory.Exists(backup) && Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories).Any() &&
            !(File.Exists(result) && File.ReadAllText(result) == Success);
    }

    internal static void RemoveWork(string work)
    {
        if (!IsWorkName(Path.GetFileName(work))) return;
        try
        {
            PortablePackage.RejectLink(work);
            Directory.Delete(work, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
    }

    private static void StartProcess(string folder, params string[] arguments)
    {
        PortablePackage.RejectLink(folder);
        var exe = PortablePackage.SafePath(folder, PortablePackage.Executable);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = folder };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FrameExtracting could not restart.");
    }

    private static bool IsWorkName(string name) => name.StartsWith(PortablePackage.WorkPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(PortablePackage.WorkPrefix.Length), "N", out _);

    private static bool WaitForExit(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(30_000);
        }
        catch (ArgumentException) { return true; }
    }

    private static void ReportFailure(string work, string message)
    {
        try
        {
            PortablePackage.RejectLink(work);
            File.WriteAllText(PortablePackage.SafePath(work, ResultFile), message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
        if (OperatingSystem.IsWindows()) MessageBox(IntPtr.Zero, message, "FrameExtracting update", 0x10);
        else Console.Error.WriteLine(message);
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(IntPtr window, string message, string title, uint type);
}
