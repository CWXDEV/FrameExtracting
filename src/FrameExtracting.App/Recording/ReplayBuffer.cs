using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording;

internal sealed class ReplayBuffer : IAsyncDisposable
{
    internal sealed record Entry(FragmentedMp4.Fragment Fragment, long PayloadPosition, byte[]? Data, string? Path,
        GpuReplayCache.Block? Gpu = null);

    internal sealed class ExportSnapshot(ReplayBuffer owner, Entry[] entries, byte[] initialization, FragmentedMp4 muxer)
        : IDisposable
    {
        private bool _disposed;
        internal Entry[] Entries { get; } = entries;
        internal byte[] Initialization { get; } = initialization;
        internal FragmentedMp4 Muxer { get; } = muxer;
        internal VideoCodec Codec => owner._codec;
        internal long Duration => Entries[^1].Fragment.End - Entries[0].Fragment.Keyframe!.Value;
        internal bool ConsumeOnDispose { get; set; }

        public bool CanJoin(ExportSnapshot other) => Codec == other.Codec && Muxer.CanJoin(other.Muxer);

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner.ReleaseExport(ConsumeOnDispose ? Entries[^1].Fragment.Position : null);
            }
        }
    }
    private readonly object _gate = new();
    private readonly long _timeLimit;
    private readonly VideoCodec _codec;
    private readonly string? _cachePath;
    private readonly bool _useGpu;
    private long _gpuGeneration;
    private bool _gpuLost;
    private volatile string? _storageNotice;
    private readonly LinkedList<Entry> _entries = new();
    private readonly Channel<(byte[] Box, long Position)> _input = Channel.CreateBounded<(byte[], long)>(8);
    private readonly TaskCompletionSource<Exception> _error = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _consumer;
    private const int MaximumQueuedBytes = 16 * 1024 * 1024;
    private static readonly long HardLimitMargin = TimeSpan.FromSeconds(30).Ticks;
    private long _queuedBytes;
    private long _diskSequence;
    private readonly List<Entry> _deferredReleases = new();
    private HashSet<Entry>? _exportEntries;
    private TaskCompletionSource? _exportFinished;
    private bool _disposing;
    private byte[]? _initialization;
    private FragmentedMp4? _muxer;

    public FragmentCaptureStream Input { get; }
    public Task<Exception> Error => _error.Task;

    // Why VRAM replay is buffering in RAM instead, if it is.
    public string? StorageNotice => _storageNotice;

    public ReplayBuffer(ReplayOptions options, VideoCodec codec)
    {
        _timeLimit = options.Duration.Ticks;
        _codec = codec;
        if (options.Storage == ReplayStorageKind.Disk)
        {
            _cachePath = Directory.CreateDirectory(Path.Combine(options.DiskFolder, $"FrameExtracting-{Guid.NewGuid():N}")).FullName;
        }

        _useGpu = options.Storage == ReplayStorageKind.Gpu;
        _gpuGeneration = GpuReplayCache.Generation;

        Input = new FragmentCaptureStream(Publish, Fail);
        _consumer = Task.Run(ConsumeAsync);
    }

    public void StopBuffering()
    {
        Input.DiscardWrites();
        _input.Writer.TryComplete();
    }

    public Task SealAsync()
    {
        _input.Writer.TryComplete();
        return _consumer;
    }

    public TimeSpan Available => AvailableWithin(TimeSpan.MaxValue);

    // How much of the newest `length` of media can be saved.
    public TimeSpan AvailableWithin(TimeSpan length)
    {
        lock (_gate)
        {
            var first = _entries.FirstOrDefault(entry => entry.Fragment.Keyframe.HasValue);
            return first is null ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Clamp(
                _entries.Last!.Value.Fragment.End - first.Fragment.Keyframe!.Value, 0, Math.Min(length.Ticks, _timeLimit)));
        }
    }

    // Writes the snapshots, oldest first, as one clip named by program and time.
    public static Task<string> WriteClipAsync(string folder, string program, DateTime timestamp,
        IReadOnlyList<ExportSnapshot> snapshots) =>
        WriteClipAsync(folder, snapshots, partial => CaptureFile.Complete(partial, folder, program, timestamp));

    // Hold the newest `length` of media (rounded back to a keyframe, so never shorter) while capture continues
    // and any disk files age out of the rolling buffer.
    public ExportSnapshot? CaptureExport(TimeSpan? length = null)
    {
        lock (_gate)
        {
            var end = _entries.Last?.Value.Fragment.End ?? 0;
            var target = end - Math.Min(length?.Ticks ?? _timeLimit, _timeLimit);
            var first = _entries.First;
            LinkedListNode<Entry>? selected = null;
            for (var node = first; node is not null; node = node.Next)
            {
                if (node.Value.Fragment.Keyframe is not { } keyframe)
                {
                    continue;
                }

                if (selected is not null && keyframe > target)
                {
                    break;
                }

                selected = node;
            }

            if (_disposing || Input.IsDiscarding || _exportFinished is not null || selected is null ||
                end <= target || end <= selected.Value.Fragment.Keyframe!.Value || _initialization is null || _muxer is null)
            {
                return null;
            }

            var list = new List<Entry>();
            for (var node = selected; node is not null; node = node.Next)
            {
                list.Add(node.Value);
            }

            _exportEntries = new HashSet<Entry>(list);
            _exportFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new ExportSnapshot(this, list.ToArray(), _initialization, _muxer);
        }
    }

    private void ReleaseExport(long? consumedThrough)
    {
        lock (_gate)
        {
            _exportEntries = null;
            while (consumedThrough is { } position && _entries.First is { } first &&
                first.Value.Fragment.Position <= position)
            {
                _deferredReleases.Add(first.Value);
                _entries.RemoveFirst();
            }
        }

        // Capture can continue while the consumed disk fragments are removed.
        foreach (var entry in _deferredReleases)
        {
            Release(entry);
        }

        lock (_gate)
        {
            _deferredReleases.Clear();
            _exportFinished!.SetResult();
            _exportFinished = null;
        }
    }

    public static Task<string> WriteNumberedClipAsync(string folder, string program, int order,
        IReadOnlyList<ExportSnapshot> snapshots) =>
        WriteClipAsync(folder, snapshots, partial => CaptureFile.CompleteNumberedClip(partial, folder, program, order));

    private static Task<string> WriteClipAsync(string folder, IReadOnlyList<ExportSnapshot> snapshots,
        Func<string, string> complete) => Task.Run(() => WriteClip(folder, snapshots, complete));

    private static string WriteClip(string folder, IReadOnlyList<ExportSnapshot> snapshots, Func<string, string> complete)
    {
        Directory.CreateDirectory(folder);
        var partial = CaptureFile.TemporaryPath(folder);
        var first = snapshots[0];
        try
        {
            using (var file = File.Create(partial))
            {
                var flat = first.Codec == VideoCodec.H264 ? null
                    : new FragmentedMp4.FlatClip(first.Muxer, file, first.Initialization, first.Codec);
                if (flat is null)
                {
                    file.Write(first.Muxer.GetInitialization(first.Initialization, snapshots.Sum(snapshot => snapshot.Duration)));
                }

                uint sequence = 0;
                var ends = new Dictionary<uint, TrackEnd>();
                foreach (var snapshot in snapshots)
                {
                    if (!ReferenceEquals(snapshot, first))
                    {
                        if (flat is not null)
                        {
                            flat.AlignTracks();
                        }
                        else
                        {
                            AlignTracks(file, first.Muxer, ends);
                        }
                    }

                    for (var index = 0; index < snapshot.Entries.Length; index++)
                    {
                        var entry = snapshot.Entries[index];
                        if (flat is not null)
                        {
                            UsePayload(entry, (flat, entry, first: index == 0), static (payload, state) =>
                                state.flat.WritePayload(state.entry.Fragment, state.entry.PayloadPosition, payload, state.first));
                            continue;
                        }

                        var header = snapshot.Muxer.GetHeader(entry.Fragment, file.Position, ++sequence, index == 0);
                        foreach (var (trackId, units, lastDuration) in snapshot.Muxer.GetRunTimes(header, entry.Fragment))
                        {
                            var end = ends.TryGetValue(trackId, out var known) ? known : ends[trackId] = new TrackEnd();
                            end.Units += units;
                            end.LastDuration = file.Position + lastDuration;
                        }

                        file.Write(header);
                        UsePayload(entry, file, static (payload, output) => output.Write(payload));
                    }
                }

                flat?.Finish();
            }

            return complete(partial);
        }
        catch
        {
            Delete(partial);
            throw;
        }
    }

    private sealed class TrackEnd
    {
        public long Units { get; set; }
        public long LastDuration { get; set; }
    }

    // Joined pieces each end their audio and video at slightly different times, and fragments carry no start times,
    // so stretch the last sample of the shorter tracks to keep the next piece's audio in step with its video.
    private static void AlignTracks(Stream file, FragmentedMp4 muxer, Dictionary<uint, TrackEnd> ends)
    {
        if (ends.Count < 2)
        {
            return;
        }

        var end = ends.Max(pair => (long)((decimal)pair.Value.Units * TimeSpan.TicksPerSecond / muxer.GetScale(pair.Key)));
        var position = file.Position;
        Span<byte> field = stackalloc byte[4];
        foreach (var (trackId, track) in ends)
        {
            var scale = muxer.GetScale(trackId);
            var units = (long)((decimal)end * scale / TimeSpan.TicksPerSecond) - track.Units;
            if (units <= 0)
            {
                continue;
            }

            file.Position = track.LastDuration;
            file.ReadExactly(field);
            BinaryPrimitives.WriteUInt32BigEndian(field, checked(BinaryPrimitives.ReadUInt32BigEndian(field) + (uint)units));
            file.Position = track.LastDuration;
            file.Write(field);
            track.Units += units;
        }

        file.Position = position;
    }

    private static void UsePayload<TState>(Entry entry, TState state, ReadOnlySpanAction<byte, TState> use)
    {
        if (entry.Data is { } data)
        {
            use(data, state);
            return;
        }

        using var input = entry.Gpu is null ? File.OpenRead(entry.Path!) : null;
        var length = entry.Gpu?.Length ?? checked((int)input!.Length);
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var payload = rented.AsSpan(0, length);
            if (entry.Gpu is { } block)
            {
                GpuReplayCache.Read(block, payload);
            }
            else
            {
                input!.ReadExactly(payload);
            }

            use(payload, state);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void Publish(byte[] box, long position)
    {
        if (Interlocked.Add(ref _queuedBytes, box.Length) > MaximumQueuedBytes || !_input.Writer.TryWrite((box, position)))
        {
            Interlocked.Add(ref _queuedBytes, -box.Length);
            if (!Input.IsDiscarding)
            {
                Fail(new IOException("Replay storage could not keep up with capture."));
            }
        }
    }

    private void Fail(Exception error)
    {
        _error.TrySetResult(error);
        _input.Writer.TryComplete();
    }

    private async Task ConsumeAsync()
    {
        using var initialization = new MemoryStream();
        FragmentedMp4.Fragment? fragment = null;
        try
        {
            await foreach (var item in _input.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Add(ref _queuedBytes, -item.Box.Length);
                if (Input.IsDiscarding)
                {
                    continue;
                }

                var type = item.Box.AsSpan(4, 4);
                if (_muxer is null)
                {
                    initialization.Write(item.Box);
                    if (type.SequenceEqual("moov"u8))
                    {
                        var headers = initialization.ToArray();
                        var muxer = new FragmentedMp4(headers);
                        lock (_gate)
                        {
                            _initialization = headers;
                            _muxer = muxer;
                        }
                    }
                    else if (initialization.Length > 1024 * 1024)
                    {
                        throw new InvalidDataException("The encoder has not provided replay initialization.");
                    }
                    continue;
                }

                if (type.SequenceEqual("moof"u8))
                {
                    fragment = _muxer.ReadFragment(item.Box, item.Position);
                }
                else if (type.SequenceEqual("mdat"u8) && fragment is not null)
                {
                    Store(fragment, item.Box, item.Position);
                    fragment = null;
                }
            }
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private void Store(FragmentedMp4.Fragment fragment, byte[] payload, long payloadPosition)
    {
        string? diskPath = null;
        if (_cachePath is not null)
        {
            diskPath = Path.Combine(_cachePath, $"{_diskSequence++}.bin");
            try
            {
                File.WriteAllBytes(diskPath, payload);
            }
            catch
            {
                Delete(diskPath);
                throw;
            }
        }

        GpuReplayCache.Block? block = null;
        string? notice = null;
        if (_useGpu)
        {
            block = GpuReplayCache.Store(payload, out notice);
        }

        lock (_gate)
        {
            // A reset graphics device loses what it held: keep only the fragments that follow the lost ones.
            if (_gpuGeneration != GpuReplayCache.Generation)
            {
                _gpuGeneration = GpuReplayCache.Generation;
                if (_entries.LastOrDefault(entry => entry.Gpu?.IsLost == true) is { } lost)
                {
                    while (!ReferenceEquals(RemoveOldest(), lost)) { }
                    _gpuLost = true;
                }
            }

            // Report the loss until VRAM is usable again.
            _gpuLost &= notice is not null;
            _storageNotice = _gpuLost ? GpuReplayCache.LostNotice : notice;

            _entries.AddLast(new Entry(fragment, payloadPosition, diskPath is null && block is null ? payload : null,
                diskPath, block));
            var target = fragment.End - _timeLimit;
            var nextKeyframe = _entries.LastOrDefault(entry => entry.Fragment.Keyframe <= target);
            while (nextKeyframe is not null && _entries.First is { } first && !ReferenceEquals(first.Value, nextKeyframe))
            {
                RemoveOldest();
            }

            // Encoders that rarely emit keyframes must not grow the buffer without bound: past the margin, drop
            // media even though saves then start at a later keyframe.
            var hardTarget = target - HardLimitMargin;
            while (_entries.First is { } oldest && oldest.Value.Fragment.End <= hardTarget)
            {
                RemoveOldest();
            }
        }
    }

    private Entry RemoveOldest()
    {
        var first = _entries.First!.Value;
        _entries.RemoveFirst();
        if (_exportEntries?.Contains(first) == true)
        {
            _deferredReleases.Add(first);
        }
        else
        {
            Release(first);
        }

        return first;
    }

    private static void Release(Entry entry)
    {
        Delete(entry.Path);
        if (entry.Gpu is { } block)
        {
            GpuReplayCache.Free(block);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? pendingExport;
        lock (_gate)
        {
            _disposing = true;
            pendingExport = _exportFinished?.Task;
        }

        _input.Writer.TryComplete();
        await _consumer.ConfigureAwait(false);
        if (pendingExport is not null)
        {
            await pendingExport.ConfigureAwait(false);
        }

        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                Release(entry);
            }
            _entries.Clear();

            if (_cachePath is not null)
            {
                try { Directory.Delete(_cachePath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        Input.Dispose();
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

    private static void Delete(string? path)
    {
        if (path is null)
        {
            return;
        }

        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
