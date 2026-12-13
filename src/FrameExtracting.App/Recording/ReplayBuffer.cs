using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording;

internal sealed class ReplayBuffer : IAsyncDisposable
{
    internal sealed record Entry(FragmentedMp4.Fragment Fragment, long PayloadPosition, byte[]? Data, string? Path);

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
    private readonly LinkedList<Entry> _entries = new();
    private readonly Channel<(byte[] Box, long Position)> _input = Channel.CreateBounded<(byte[], long)>(8);
    private readonly TaskCompletionSource<Exception> _error = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _consumer;
    private const int MaximumQueuedBytes = 16 * 1024 * 1024;
    private static readonly long HardLimitMargin = TimeSpan.FromSeconds(30).Ticks;
    private long _queuedBytes;
    private long _diskSequence;
    private readonly List<string> _deferredDeletes = new();
    private HashSet<Entry>? _exportEntries;
    private TaskCompletionSource? _exportFinished;
    private bool _disposing;
    private byte[]? _initialization;
    private FragmentedMp4? _muxer;

    public FragmentCaptureStream Input { get; }
    public Task<Exception> Error => _error.Task;

    public ReplayBuffer(ReplayOptions options, VideoCodec codec)
    {
        _timeLimit = options.Duration.Ticks;
        _codec = codec;
        if (options.DiskFolder is { } diskFolder)
        {
            _cachePath = Directory.CreateDirectory(Path.Combine(diskFolder, $"FrameExtracting-{Guid.NewGuid():N}")).FullName;
        }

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

    public async Task<string> SaveAsync(string folder, string program)
    {
        var timestamp = DateTime.Now;
        using var snapshot = CaptureExport()
            ?? throw new InvalidOperationException("Replay is still filling or a save is already in progress.");
        var path = await WriteClipAsync(folder, [snapshot], partial => CaptureFile.Complete(partial, folder, program, timestamp))
            .ConfigureAwait(false);
        snapshot.ConsumeOnDispose = true;
        return path;
    }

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
                if (first.Value.Path is { } path)
                {
                    _deferredDeletes.Add(path);
                }

                _entries.RemoveFirst();
            }
        }

        // Capture can continue while the consumed disk fragments are removed.
        foreach (var path in _deferredDeletes)
        {
            Delete(path);
        }

        lock (_gate)
        {
            _deferredDeletes.Clear();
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
                foreach (var snapshot in snapshots)
                {
                    for (var index = 0; index < snapshot.Entries.Length; index++)
                    {
                        var entry = snapshot.Entries[index];
                        if (flat is not null)
                        {
                            WriteFlatPayload(flat, entry, index == 0);
                            continue;
                        }

                        file.Write(snapshot.Muxer.GetHeader(entry.Fragment, file.Position, ++sequence, index == 0));
                        if (entry.Data is { } data)
                        {
                            file.Write(data);
                        }
                        else
                        {
                            using var input = File.OpenRead(entry.Path!);
                            input.CopyTo(file);
                        }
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

    private static void WriteFlatPayload(FragmentedMp4.FlatClip clip, Entry entry, bool first)
    {
        if (entry.Data is { } data)
        {
            clip.WritePayload(entry.Fragment, entry.PayloadPosition, data, first);
            return;
        }

        using var input = File.OpenRead(entry.Path!);
        var length = checked((int)input.Length);
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var payload = rented.AsSpan(0, length);
            input.ReadExactly(payload);
            clip.WritePayload(entry.Fragment, entry.PayloadPosition, payload, first);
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

        lock (_gate)
        {
            _entries.AddLast(new Entry(fragment, payloadPosition, diskPath is null ? payload : null, diskPath));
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

    private void RemoveOldest()
    {
        var first = _entries.First!.Value;
        _entries.RemoveFirst();
        if (first.Path is { } path)
        {
            if (_exportEntries?.Contains(first) == true)
            {
                _deferredDeletes.Add(path);
            }
            else
            {
                Delete(path);
            }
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
                Delete(entry.Path);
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
