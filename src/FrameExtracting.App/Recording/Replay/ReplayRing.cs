using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording.Replay;

// The replay buffer: encoded packets of one continuous timeline. What is kept and what a save may use is decided
// only by the packets' capture times, never by how much footage there is, so old footage cannot fill a save.
internal sealed class ReplayRing : IAsyncDisposable
{
    // The screen is encoded at a steady rate, so a longer hole means capture was not running (for example, asleep
    // without telling the app). Footage from before such a hole belongs to an earlier sitting.
    public static readonly long MaximumHole = TimeSpan.FromSeconds(10).Ticks;
    // How long a frame may stand in for footage missing after it at the start of a clip.
    private static readonly long MaximumHold = TimeSpan.FromSeconds(1).Ticks;
    // Kept beyond the replay length, because a save waits a moment for the encoders while recording goes on.
    private static readonly long SaveMargin = TimeSpan.FromSeconds(3).Ticks;

    private readonly object _gate = new();
    private readonly long _length;
    private readonly ReplayStorageKind _storage;
    private readonly string? _cachePath;
    private readonly LinkedList<ReplayGroup> _groups = new();
    private readonly Queue<AudioPacket> _audio = new();
    private readonly List<(long Time, string Program)> _marks = [];
    private readonly Channel<ReplayGroup> _sealed = Channel.CreateUnbounded<ReplayGroup>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _storing;
    private long _floor = long.MinValue;
    private long _fileNumber;
    private bool _gpuLost;
    private string? _notice;
    private bool _disposed;

    public ReplayRing(ReplayOptions options)
    {
        _length = options.Duration.Ticks;
        _storage = options.Storage;
        if (_storage == ReplayStorageKind.Disk)
        {
            _cachePath = Directory.CreateDirectory(
                Path.Combine(options.DiskFolder, $"FrameExtracting-{Guid.NewGuid():N}")).FullName;
        }

        _storing = Task.Run(StoreAsync);
    }

    public object Gate => _gate;

    // Why the footage is in RAM although other storage was chosen, if it is.
    public string? Notice
    {
        get
        {
            lock (_gate)
            {
                return _gpuLost ? GpuReplayCache.LostNotice : _notice;
            }
        }
    }

    // The capture time of the newest video frame.
    public long? Newest
    {
        get
        {
            lock (_gate)
            {
                return _groups.Last?.Value.LastTime;
            }
        }
    }

    public TimeSpan Available
    {
        get
        {
            lock (_gate)
            {
                if (_groups.Count == 0)
                {
                    return TimeSpan.Zero;
                }

                var end = _groups.Last!.Value.LastTime;
                return TimeSpan.FromTicks(Math.Clamp(end - FirstUsable(end - _length), 0, _length));
            }
        }
    }

    public void AddVideo(VideoFormat format, long time, bool keyframe, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var last = _groups.Last?.Value;
            if (last is not null && (time - last.LastTime > MaximumHole || !last.Format.Matches(format)))
            {
                DropAll();
                last = null;
            }

            if (last is not null && time <= last.LastTime || !keyframe && (last is null || last.IsSealed))
            {
                return;
            }

            if (keyframe)
            {
                Seal(last);
                last = new ReplayGroup(format);
                _groups.AddLast(last);
            }

            last!.Add(time, data);
            Expire(time - _length - SaveMargin);
        }
    }

    public void AddAudio(AudioPacket packet)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _audio.Enqueue(packet);
                // Normally the video side expires audio; this bounds it when no video arrives.
                ExpireAudio(packet.Time - _length - MaximumHole);
            }
        }
    }

    // The encoder was restarted: the next frame must be a keyframe, as frames cannot build on the old session.
    public void EndGroup()
    {
        lock (_gate)
        {
            Seal(_groups.Last?.Value);
        }
    }

    // From `time` on, the footage shows `program`.
    public void Mark(long time, string program)
    {
        lock (_gate)
        {
            _marks.RemoveAll(mark => mark.Time >= time);
            _marks.Add((time, program));
        }
    }

    // Forgets everything recorded before `time`.
    public void Clear(long time)
    {
        lock (_gate)
        {
            _floor = Math.Max(_floor, time);
            Expire(long.MinValue);
        }
    }

    // Takes the footage of the last replay length before `end`, split where the program changed when `separate`.
    // The caller must release the result.
    public Snapshot Take(long end, bool separate)
    {
        lock (_gate)
        {
            var clips = new List<ReplayClip>();
            var groups = _groups.Where(group => group.Start < end).ToArray();
            if (groups.Length > 0)
            {
                end = Math.Min(end, groups[^1].LastTime + MaximumHold);
                var start = FirstUsable(end - _length);
                var cuts = new List<(long Time, string Program)>
                {
                    (start, separate ? ProgramAt(start) : MainProgram(start, end))
                };
                if (separate)
                {
                    cuts.AddRange(_marks.Where(mark => mark.Time > start && mark.Time < end));
                }

                for (var i = 0; i < cuts.Count; i++)
                {
                    var stop = i + 1 < cuts.Count ? cuts[i + 1].Time : end;
                    if (CreateClip(groups, cuts[i].Program, cuts[i].Time, stop) is { } clip)
                    {
                        clips.Add(clip);
                    }
                }
            }

            return new Snapshot(this, clips);
        }
    }

    internal sealed class Snapshot : IDisposable
    {
        private readonly ReplayRing _ring;
        private bool _disposed;

        public Snapshot(ReplayRing ring, IReadOnlyList<ReplayClip> clips)
        {
            _ring = ring;
            Clips = clips;
            foreach (var group in clips.SelectMany(clip => clip.Groups))
            {
                group.Hold();
            }
        }

        public IReadOnlyList<ReplayClip> Clips { get; }

        public void Dispose()
        {
            lock (_ring._gate)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    foreach (var group in Clips.SelectMany(clip => clip.Groups))
                    {
                        group.Release();
                    }
                }
            }
        }
    }

    private string ProgramAt(long time) =>
        _marks.LastOrDefault(mark => mark.Time <= time).Program ?? _marks.FirstOrDefault().Program ?? "unknown";

    // The program shown for the longest part of a clip.
    private string MainProgram(long start, long end)
    {
        var times = _marks.Select(mark => mark.Time).Where(time => time > start && time < end).Prepend(start).Append(end).ToArray();
        return times.Zip(times.Skip(1), (from, to) => (Program: ProgramAt(from), Length: to - from))
            .GroupBy(part => part.Program).MaxBy(group => group.Sum(part => part.Length))!.Key;
    }

    private long FirstUsable(long oldest)
    {
        var start = Math.Max(Math.Max(oldest, _floor), _groups.First!.Value.Start);
        // Sound starts a moment after or before the picture: begin where both exist.
        if (_audio.TryPeek(out var first) && first.Time > start && first.Time - start < MaximumHold)
        {
            start = first.Time;
        }

        return start;
    }

    private ReplayClip? CreateClip(ReplayGroup[] groups, string program, long start, long end)
    {
        var first = Array.FindLastIndex(groups, group => group.Start <= start);
        if (first < 0)
        {
            first = 0;
            start = groups[0].Start;
        }

        var used = groups[first..].TakeWhile(group => group.Start < end).ToArray();
        var frames = new List<ClipFrame>();
        var preroll = 0;
        for (var i = 0; i < used.Length; i++)
        {
            foreach (var sample in used[i].Samples)
            {
                if (sample.Time >= end)
                {
                    break;
                }

                if (sample.Time <= start)
                {
                    preroll = frames.Count;
                }

                frames.Add(new ClipFrame(i, sample));
            }
        }

        if (end <= start || frames.Count == 0)
        {
            return null;
        }

        // An audio frame belongs to the clip it mostly plays in.
        var half = ReplayAudio.FrameTicks / 2;
        var audio = Enum.GetValues<AudioTrack>()
            .Select(track => _audio.Where(packet => packet.Track == track && packet.Time >= start - half &&
                packet.Time < end - half).ToArray())
            .Where(packets => packets.Length > 0)
            .ToArray<IReadOnlyList<AudioPacket>>();
        return new ReplayClip(program, used[0].Format, start, end, used, frames, preroll, audio);
    }

    private void Seal(ReplayGroup? group)
    {
        if (group is { IsSealed: false })
        {
            group.Seal();
            _sealed.Writer.TryWrite(group);
        }
    }

    private void Expire(long oldest)
    {
        oldest = Math.Max(oldest, _floor);
        if (_groups.LastOrDefault(group => group.IsLost) is { } lost)
        {
            // A graphics driver reset took this group and with it the unbroken timeline up to here.
            _gpuLost = true;
            while (!ReferenceEquals(DropFirst(), lost)) { }
        }

        while (_groups.First is { } first && (first.Next?.Value.Start <= oldest ||
            first.Value.LastTime + MaximumHold <= oldest))
        {
            DropFirst();
        }

        ExpireAudio(oldest);
        while (_marks.Count > 1 && _marks[1].Time <= oldest)
        {
            _marks.RemoveAt(0);
        }
    }

    private void ExpireAudio(long oldest)
    {
        while (_audio.TryPeek(out var packet) && packet.Time < oldest - ReplayAudio.FrameTicks)
        {
            _audio.Dequeue();
        }
    }

    private ReplayGroup DropFirst()
    {
        var group = _groups.First!.Value;
        _groups.RemoveFirst();
        group.Release();
        return group;
    }

    private void DropAll()
    {
        while (_groups.Count > 0)
        {
            DropFirst();
        }

        _audio.Clear();
        if (_marks.Count > 1)
        {
            _marks.RemoveRange(0, _marks.Count - 1);
        }
    }

    // Moves finished groups to the chosen storage away from the capture threads, so a slow disk cannot stall them.
    private async Task StoreAsync()
    {
        await foreach (var group in _sealed.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            ReadOnlyMemory<byte> payload;
            lock (_gate)
            {
                if (group.IsDropped)
                {
                    continue;
                }

                group.Hold();
                payload = group.Pending;
            }

            var blob = Store(payload.Span, out var notice);
            lock (_gate)
            {
                group.SetBlob(blob);
                group.Release();
                // Report a loss until video memory works again.
                _gpuLost &= notice is not null;
                _notice = notice;
            }
        }
    }

    private IReplayBlob Store(ReadOnlySpan<byte> payload, out string? notice)
    {
        notice = null;
        if (_storage == ReplayStorageKind.Gpu && GpuReplayCache.Store(payload, out notice) is { } block)
        {
            return new GpuBlob(block);
        }

        if (_cachePath is not null)
        {
            try
            {
                return new FileBlob(Path.Combine(_cachePath, $"{_fileNumber++}.bin"), payload);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                notice = "cache folder unavailable, using RAM";
                Trace.TraceWarning("Replay could not write to its cache folder: {0}", error.Message);
            }
        }

        return new MemoryBlob(payload);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            DropAll();
        }

        _sealed.Writer.TryComplete();
        await _storing.ConfigureAwait(false);
        if (_cachePath is not null)
        {
            try { Directory.Delete(_cachePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Removes disk caches a previous run left behind when Windows ended it before it could clean up.
    // Call it only before any replay of this run has started.
    public static void DeleteLeftovers(string folder)
    {
        try
        {
            foreach (var cache in Directory.EnumerateDirectories(folder, "FrameExtracting-*"))
            {
                var name = Path.GetFileName(cache.AsSpan())["FrameExtracting-".Length..];
                if (name.Length == 32 && Guid.TryParseExact(name, "N", out _))
                {
                    try { Directory.Delete(cache, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
