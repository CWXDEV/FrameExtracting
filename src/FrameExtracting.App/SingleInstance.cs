using System;
using System.Diagnostics;
using System.IO;

namespace FrameExtracting.App;

internal sealed class SingleInstance(FileStream lease, string directory) : IDisposable
{
    private const string RequestName = "show-window.request";
    private readonly object _requestGate = new();
    private FileSystemWatcher? _watcher;

    internal static SingleInstance? TryAcquire(string directory, bool showExisting)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var lease = new FileStream(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new SingleInstance(lease, directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
            if (showExisting) RequestWindow(directory);
            return null;
        }
    }

    private static void RequestWindow(string directory)
    {
        var temporary = Path.Combine(directory, $"{RequestName}.{Guid.NewGuid():N}");
        try
        {
            using (File.Create(temporary)) { }
            File.Move(temporary, Path.Combine(directory, RequestName), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
        }
    }

    internal void Listen(Action showWindow)
    {
        var request = Path.Combine(directory, RequestName);
        try
        {
            _watcher = new FileSystemWatcher(directory, RequestName) { NotifyFilter = NotifyFilters.FileName };
            _watcher.Created += (_, _) => ShowPending();
            _watcher.Renamed += (_, _) => ShowPending();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
        ShowPending();

        void ShowPending()
        {
            lock (_requestGate)
            {
                try
                {
                    var pending = new FileInfo(request);
                    if (!pending.Exists) return;
                    var age = DateTime.UtcNow - pending.LastWriteTimeUtc;
                    pending.Delete();
                    if (age > TimeSpan.FromSeconds(30)) return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); return; }
            }

            showWindow();
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        lease.Dispose();
    }
}
