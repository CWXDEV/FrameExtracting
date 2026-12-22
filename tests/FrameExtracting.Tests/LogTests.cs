using System;
using System.IO;
using FrameExtracting.App;
using Xunit;

namespace FrameExtracting.Tests;

public sealed class LogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("FrameExtracting-logs-").FullName;

    [Fact]
    public void OldRecordingLogGetsItsNewName()
    {
        File.WriteAllText(Path.Combine(_folder, "capture.log"), "old");
        AppLog.RenameOldLog(_folder, "capture.log", "recording.log");
        Assert.Equal("old", File.ReadAllText(Path.Combine(_folder, "recording.log")));
        Assert.False(File.Exists(Path.Combine(_folder, "capture.log")));
    }

    [Fact]
    public void OldRecordingLogNeverReplacesTheNewOne()
    {
        File.WriteAllText(Path.Combine(_folder, "capture.log"), "old");
        File.WriteAllText(Path.Combine(_folder, "recording.log"), "new");
        AppLog.RenameOldLog(_folder, "capture.log", "recording.log");
        Assert.Equal("new", File.ReadAllText(Path.Combine(_folder, "recording.log")));
        Assert.True(File.Exists(Path.Combine(_folder, "capture.log")));
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
