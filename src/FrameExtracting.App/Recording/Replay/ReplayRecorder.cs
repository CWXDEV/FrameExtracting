using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording.Replay;

// A save was asked for while the previous one is still being written.
internal sealed class ReplayBusyException() :
    InvalidOperationException("The previous replay is still being saved.");

// Saves from the replay buffer, one at a time. A save covers the replay length up to the moment it was asked for, and
// once its files are complete the buffer continues from that same moment.
internal sealed class ReplayRecorder(ReplayRing ring, bool separate, bool hasAudio, Func<long> clock)
{
    // How long a save waits for the encoders to deliver what was captured before the request.
    private static readonly TimeSpan DeliveryLimit = TimeSpan.FromSeconds(1.5);
    private readonly object _gate = new();
    private Task? _saving;
    private long _lastAudio = long.MinValue;

    // Asks the encoder to start the next clip with a keyframe.
    public Action? KeyframeWanted { get; set; }

    public bool IsSaving
    {
        get
        {
            lock (_gate)
            {
                return _saving is { IsCompleted: false };
            }
        }
    }

    // Completes when no save is running.
    public Task Idle
    {
        get
        {
            lock (_gate)
            {
                return _saving?.ContinueWith(static _ => { }, TaskScheduler.Default) ?? Task.CompletedTask;
            }
        }
    }

    public void AddAudio(AudioPacket packet)
    {
        ring.AddAudio(packet);
        Volatile.Write(ref _lastAudio, packet.Time + ReplayAudio.FrameTicks);
    }

    public Task<ReplaySaveResult> SaveAsync(string folder)
    {
        lock (_gate)
        {
            if (_saving is { IsCompleted: false })
            {
                throw new ReplayBusyException();
            }

            var end = clock();
            var timestamp = DateTime.Now;
            var save = Task.Run(() => SaveAsync(folder, end, timestamp));
            _saving = save;
            return save;
        }
    }

    private async Task<ReplaySaveResult> SaveAsync(string folder, long end, DateTime timestamp)
    {
        KeyframeWanted?.Invoke();
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < DeliveryLimit &&
            (ring.Newest is not { } newest || newest < end || hasAudio && Volatile.Read(ref _lastAudio) < end))
        {
            await Task.Delay(15).ConfigureAwait(false);
        }

        using var footage = ring.Take(end, separate);
        if (footage.Clips.Count == 0)
        {
            throw new InvalidOperationException("Replay is still filling.");
        }

        var paths = new List<string>();
        var replayFolder = separate ? CaptureFile.CreateReplayFolder(folder, timestamp)
            : Path.Combine(folder, footage.Clips[0].Program);
        try
        {
            foreach (var clip in footage.Clips)
            {
                paths.Add(Write(clip, replayFolder, partial => separate
                    ? CaptureFile.CompleteNumberedClip(partial, replayFolder, clip.Program, paths.Count + 1)
                    : CaptureFile.Complete(partial, replayFolder, clip.Program, timestamp)));
            }
        }
        catch (Exception error) when (paths.Count > 0)
        {
            // Keep the buffer: the clips that failed can still be saved with another try.
            return new ReplaySaveResult(paths, footage.Clips.Count - paths.Count, error.Message);
        }
        catch when (separate)
        {
            CaptureFile.RemoveEmptyFolder(replayFolder);
            throw;
        }

        ring.Clear(end);
        return new ReplaySaveResult(paths);
    }

    private string Write(ReplayClip clip, string folder, Func<string, string> complete)
    {
        Directory.CreateDirectory(folder);
        var partial = CaptureFile.TemporaryPath(folder);
        try
        {
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            {
                ReplayClipWriter.Write(file, clip, ring.Gate);
            }

            return complete(partial);
        }
        catch
        {
            try { File.Delete(partial); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
