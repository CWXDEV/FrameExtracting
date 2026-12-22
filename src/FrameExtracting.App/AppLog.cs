using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FrameExtracting.App;

// Writes FrameExtracting.log next to the settings, and remembers why the last run stopped so the
// next launch can say so. Every Trace call in the app lands in the log as well.
internal static class AppLog
{
    private const long MaximumLogBytes = 2 * 1024 * 1024;
    private const string CrashFile = "last-crash.txt";
    private const string RunningFile = "running.txt";
    private static readonly Lock Gate = new();
    private static StreamWriter? _writer;

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameExtracting", "logs");

    public static string FilePath { get; } = Path.Combine(Folder, "FrameExtracting.log");

    public static void Start(string[] args)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            RotateIfLarge();
            var file = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(file, new UTF8Encoding(false)) { AutoFlush = true };
            Trace.Listeners.Add(new LogListener());
            RenameOldLog(Folder, "capture.log", "recording.log");
            RenameOldLog(Folder, "capture.old.log", "recording.old.log");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _writer = null;
        }

        var version = typeof(AppLog).Assembly.GetName().Version;
        Info($"Started {version} (process {Environment.ProcessId}) from {Environment.ProcessPath}" +
             $" with [{string.Join(' ', args)}] in {Environment.CurrentDirectory}");
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warning(string message) => Write("WARN", message);

    public static void Error(string context, Exception error) => Write("ERROR", $"{context}{Environment.NewLine}{error}");

    // Marks this run as in progress. If the next launch still finds the mark, the app was ended
    // without a chance to log, for example by a crash inside the capture library.
    public static void MarkRunning()
    {
        TryWrite(Path.Combine(Folder, RunningFile), DateTime.UtcNow.ToString("O"));
    }

    public static void MarkStopped()
    {
        TryDelete(Path.Combine(Folder, RunningFile));
        Info("Stopped normally");
    }

    // Logs an error that ends the app and keeps a short reason for the next launch.
    public static void Crash(string context, Exception error)
    {
        Error(context, error);
        TryWrite(Path.Combine(Folder, CrashFile), $"{context}: {Describe(error)}");
    }

    public static void ClearCrash() => TryDelete(Path.Combine(Folder, CrashFile));

    // Why the previous run stopped, or null when it closed normally. Reads it only once.
    public static string? TakePreviousFailure()
    {
        var crash = Path.Combine(Folder, CrashFile);
        var running = Path.Combine(Folder, RunningFile);
        string? reason = null;
        try
        {
            if (File.Exists(crash))
            {
                reason = File.ReadAllText(crash).Trim();
            }
            else if (File.Exists(running) && File.GetLastWriteTimeUtc(running) > LastBootUtc())
            {
                // A restart or shutdown also leaves the mark, so only a mark from since boot counts.
                reason = "It closed unexpectedly without recording an error.";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
        }

        TryDelete(crash);
        if (reason is not null)
        {
            Warning($"Previous run stopped: {reason}");
        }

        return string.IsNullOrEmpty(reason) ? null : reason;
    }

    public static string Describe(Exception error)
    {
        while (error is AggregateException { InnerExceptions.Count: 1 } aggregate)
        {
            error = aggregate.InnerExceptions[0];
        }

        var message = error.Message.Trim();
        return message.Length > 0 ? message : error.GetType().Name;
    }

    // Shows a dialog without the UI framework, which may be what failed.
    public static void ShowFatal(string message)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            const uint iconError = 0x10, topmost = 0x40000, setForeground = 0x10000;
            if (MessageBoxW(0, $"{message}{Environment.NewLine}{Environment.NewLine}Details are in {FilePath}",
                    "FrameExtracting stopped", iconError | topmost | setForeground) != 0)
            {
                // The person has seen it: the next launch need not repeat it.
                ClearCrash();
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.WriteLine(error);
        }
    }

    private static DateTime LastBootUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    // Up to 0.3.0 the log of the capture library had a name that suggested it covers replay too.
    internal static void RenameOldLog(string folder, string oldName, string newName)
    {
        try
        {
            var old = Path.Combine(folder, oldName);
            var current = Path.Combine(folder, newName);
            if (File.Exists(old) && !File.Exists(current))
            {
                File.Move(old, current);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
        }
    }

    private static void RotateIfLarge()
    {
        var log = new FileInfo(FilePath);
        if (!log.Exists || log.Length < MaximumLogBytes)
        {
            return;
        }

        try
        {
            File.Move(FilePath, Path.Combine(Folder, "FrameExtracting.old.log"), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Another copy has it open: keep appending.
        }
    }

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            if (_writer is null)
            {
                return;
            }

            try
            {
                _writer.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level,-5} ");
                _writer.WriteLine(message);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                _writer = null;
            }
        }
    }

    private static void TryWrite(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(path, text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);

    // Collects Trace output into whole lines, then logs each line once.
    private sealed class LogListener : TraceListener
    {
        private readonly StringBuilder _line = new();

        public override bool IsThreadSafe => false;

        public override void Write(string? message)
        {
            lock (_line)
            {
                _line.Append(message);
            }
        }

        public override void WriteLine(string? message)
        {
            string line;
            lock (_line)
            {
                _line.Append(message);
                line = _line.ToString();
                _line.Clear();
            }

            AppLog.Write("TRACE", line);
        }
    }
}
