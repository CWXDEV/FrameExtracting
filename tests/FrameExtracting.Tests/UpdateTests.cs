using System;
using System.IO;
using System.Linq;
using FrameExtracting.App.Updates;
using Xunit;

namespace FrameExtracting.Tests;

public sealed class UpdateTests : IDisposable
{
    private static readonly string Runtime = OperatingSystem.IsWindows() ? "coreclr.dll" : "libcoreclr.so";
    private readonly string _root = Directory.CreateTempSubdirectory("FrameExtractingTests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void UpdateRemovesFilesTheNewVersionDropped()
    {
        var work = Work("0");
        WritePackage(_root, "0.2.7", "old.dll", "kept.dll");
        WritePackage(Path.Combine(work, "payload"), "0.3.0", "kept.dll", "new.dll");
        File.WriteAllText(Path.Combine(_root, "mine.txt"), "");

        PortablePackage.Apply(_root, Path.Combine(work, "payload"), Path.Combine(work, "backup"));

        Assert.False(File.Exists(Path.Combine(_root, "old.dll")));
        Assert.True(File.Exists(Path.Combine(_root, "new.dll")));
        Assert.Equal("0.3.0", File.ReadAllText(Path.Combine(_root, "kept.dll")));
        Assert.True(File.Exists(Path.Combine(_root, "mine.txt")));
    }

    [Fact]
    public void LeftoversOfAnOlderVersionAreRemoved()
    {
        WritePackage(_root, "0.3.0", "mscordaccore_amd64_amd64_2.dll");
        foreach (var file in new[] { "FrameExtracting.App.exe", "mscordaccore_amd64_amd64_1.dll", "mine.txt", "mine.dll" })
        {
            File.WriteAllText(Path.Combine(_root, file), "");
        }

        PackageLeftovers.Remove(_root);

        Assert.Equal(new[] { "mine.dll", "mine.txt", "mscordaccore_amd64_amd64_2.dll" },
            Directory.GetFiles(_root).Select(Path.GetFileName).Where(name => name!.StartsWith('m')).Order());
        Assert.False(File.Exists(Path.Combine(_root, "FrameExtracting.App.exe")));
        Assert.Equal("0.3.0", PortablePackage.Read(_root, verifyFiles: true).Version);
    }

    [Fact]
    public void OnlyFinishedUpdateFoldersAreRemoved()
    {
        WritePackage(_root, "0.3.0");
        var prepared = Work("1");
        File.WriteAllText(Path.Combine(prepared, "download"), "");
        var finished = Work("2");
        WriteBackup(finished);
        File.WriteAllText(Path.Combine(finished, "result.txt"), "FrameExtracting updated successfully.");
        var interrupted = Work("3");
        WriteBackup(interrupted);
        var mine = Directory.CreateDirectory(Path.Combine(_root, ".frameextracting-update-notes")).FullName;

        PackageLeftovers.Remove(_root);

        Assert.False(Directory.Exists(prepared));
        Assert.False(Directory.Exists(finished));
        Assert.True(File.Exists(Path.Combine(interrupted, "backup", "FrameExtracting.dll")));
        Assert.True(Directory.Exists(mine));
    }

    // Set UPDATE_ROOT to an extracted older release and UPDATE_PAYLOAD to a newer package. Both are changed.
    [Fact]
    public void RealReleaseUpdatesCleanly()
    {
        var root = Environment.GetEnvironmentVariable("UPDATE_ROOT");
        var payload = Environment.GetEnvironmentVariable("UPDATE_PAYLOAD");
        Assert.SkipWhen(string.IsNullOrEmpty(root) || string.IsNullOrEmpty(payload), "UPDATE_ROOT and UPDATE_PAYLOAD are not set.");
        PortablePackage.Apply(root!, payload!, Path.Combine(_root, "backup"));
        var package = PortablePackage.Read(root!, verifyFiles: true);
        Assert.Equal(package.Files.Order(), Directory.GetFiles(root!, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root!, file).Replace('\\', '/')).Order());
    }

    private string Work(string digit) =>
        Directory.CreateDirectory(Path.Combine(_root, PortablePackage.WorkPrefix + new string(digit[0], 32))).FullName;

    private static void WriteBackup(string work)
    {
        Directory.CreateDirectory(Path.Combine(work, "backup"));
        File.WriteAllText(Path.Combine(work, "backup", "FrameExtracting.dll"), "");
    }

    private static void WritePackage(string root, string version, params string[] extra)
    {
        Directory.CreateDirectory(root);
        var files = extra.Concat([PortablePackage.Executable, "FrameExtracting.dll", Runtime]).ToArray();
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(root, file), version);
        }

        File.WriteAllLines(Path.Combine(root, PortablePackage.Manifest), files.Prepend(version));
    }
}
