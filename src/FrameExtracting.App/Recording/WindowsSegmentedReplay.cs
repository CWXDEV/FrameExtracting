using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording;

internal sealed partial class WindowsRecordingBackend
{
    private sealed class SegmentedReplaySession : IReplaySession
    {
        private sealed class Segment(WindowsForegroundWindow.Target? target, long visit, long startedAt,
            NativeSession native, ReplayBuffer buffer, string program)
        {
            public WindowsForegroundWindow.Target? Target { get; } = target;
            public long Visit { get; } = visit;
            public long StartedAt { get; } = startedAt;
            public long? EndedAt { get; set; }
            public NativeSession Native { get; } = native;
            public ReplayBuffer Buffer { get; } = buffer;
            public string Program { get; } = program;
            public Task Ending { get; } = Task.WhenAny(native.Completion, buffer.Error);
            public TaskCompletionSource Sealed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed record Export(Segment Segment, ReplayBuffer.ExportSnapshot Snapshot);

        private static readonly TimeSpan WindowConfirmation = TimeSpan.FromMilliseconds(350);
        private static readonly TimeSpan DesktopConfirmation = TimeSpan.FromMilliseconds(750);
        private readonly WindowsRecordingBackend _backend;
        private readonly RecordingOptions _options;
        private readonly ReplayOptions _replay;
        private readonly object _gate = new();
        private readonly List<Segment> _segments = [];
        private readonly Channel<WindowsForegroundWindow.Target?> _changes =
            Channel.CreateBounded<WindowsForegroundWindow.Target?>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _saving;
        private volatile bool _stopping;

        public SegmentedReplaySession(WindowsRecordingBackend backend, RecordingOptions options, ReplayOptions replay)
        {
            _backend = backend;
            _options = options;
            _replay = replay;
            var initial = WindowsForegroundWindow.GetReplayWindow(backend._foreground.GetTarget());
            backend._foreground.Changed += Follow;
            Completion = Task.Run(() => RunAsync(initial));
        }

        public Task Started => _started.Task;
        public Task Completion { get; }

        public TimeSpan Available
        {
            get
            {
                lock (_gate)
                {
                    var remaining = _replay.Duration;
                    foreach (var segment in NewestFirst())
                    {
                        remaining -= segment.Buffer.AvailableWithin(remaining);
                    }

                    return _replay.Duration - remaining;
                }
            }
        }

        public string? StorageNotice
        {
            get
            {
                lock (_gate)
                {
                    return NewestFirst().FirstOrDefault()?.Buffer.StorageNotice;
                }
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _stopping = true;
                _changes.Writer.TryComplete();
            }
        }

        private void Follow(WindowsForegroundWindow.Target? target) =>
            _changes.Writer.TryWrite(WindowsForegroundWindow.GetReplayWindow(target));

        private async Task RunAsync(WindowsForegroundWindow.Target? target)
        {
            Segment? active = null;
            var candidate = target;
            var candidateSince = Stopwatch.GetTimestamp();
            long visit = 0;
            var hasConfirmedTarget = false;
            var changed = _changes.Reader.WaitToReadAsync().AsTask();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            var tick = timer.WaitForNextTickAsync().AsTask();
            var retry = false;
            try
            {
                while (!_stopping)
                {
                    if (changed.IsCompletedSuccessfully && changed.Result)
                    {
                        while (_changes.Reader.TryRead(out var latest))
                        {
                            if (latest != candidate)
                            {
                                candidate = latest;
                                candidateSince = Stopwatch.GetTimestamp();
                            }
                        }

                        changed = _changes.Reader.WaitToReadAsync().AsTask();
                    }

                    if (tick.IsCompleted)
                    {
                        retry = false;
                        tick = timer.WaitForNextTickAsync().AsTask();
                    }

                    if ((!hasConfirmedTarget || candidate != target) && Stopwatch.GetElapsedTime(candidateSince) >=
                        (candidate is null ? DesktopConfirmation : WindowConfirmation) && IsAvailable(candidate))
                    {
                        target = candidate;
                        visit++;
                        hasConfirmedTarget = true;
                        retry = false;
                    }

                    if (active is not null && (active.Visit != visit || active.Ending.IsCompleted))
                    {
                        var previous = active;
                        active = null;
                        var failure = await FinishSegmentAsync(previous).ConfigureAwait(false);
                        if (failure is not null)
                        {
                            CheckCaptureFailure(failure, previous.Target, target != previous.Target || changed.IsCompleted);
                        }

                        retry = previous.Visit == visit;
                        continue;
                    }

                    if (active is null && hasConfirmedTarget && !retry && IsAvailable(target))
                    {
                        try
                        {
                            active = StartSegment(target, visit);
                            lock (_gate)
                            {
                                _segments.Add(active);
                            }

                            _ = TrackStartAsync(active.Native.Started);
                        }
                        catch (Exception error)
                        {
                            CheckCaptureFailure(error, target, changed.IsCompleted);
                            retry = true;
                        }
                    }

                    await PruneAsync().ConfigureAwait(false);
                    await Task.WhenAny(changed, tick, active?.Ending ?? changed).ConfigureAwait(false);
                }
            }
            finally
            {
                Stop();
                _backend._foreground.Changed -= Follow;
                if (active is not null)
                {
                    await FinishSegmentAsync(active).ConfigureAwait(false);
                }

                _started.TrySetCanceled();
                Task? saving;
                lock (_gate)
                {
                    saving = _saving?.Task;
                }

                if (saving is not null)
                {
                    await saving.ConfigureAwait(false);
                }

                await PruneAsync(disposeAll: true).ConfigureAwait(false);
            }
        }

        private Segment StartSegment(WindowsForegroundWindow.Target? target, long visit)
        {
            if (!IsAvailable(target))
            {
                throw new InvalidOperationException("The active window has closed.");
            }

            var source = target is { } chosen
                ? new CaptureSource("Window", CaptureSourceKind.Window, chosen.Handle.ToString(CultureInfo.InvariantCulture))
                : new CaptureSource("Desktop", CaptureSourceKind.Display, GetMainDisplayName());
            var startedAt = Stopwatch.GetTimestamp();
            var (native, buffer, program) = _backend.StartBufferedCapture(
                _options with { Source = source, UseSourceResolution = true }, _replay);
            return new Segment(target, visit, startedAt, native, buffer, program);
        }

        private async Task TrackStartAsync(Task started)
        {
            try
            {
                await started.ConfigureAwait(false);
                _started.TrySetResult();
            }
            catch (OperationCanceledException) { }
        }

        private void CheckCaptureFailure(Exception error, WindowsForegroundWindow.Target? target, bool changingWindow)
        {
            if (!_started.Task.IsCompletedSuccessfully && !changingWindow && IsAvailable(target))
            {
                throw new InvalidOperationException(error.Message, error);
            }

            Trace.TraceWarning("Replay could not capture the current window: {0}", error.Message);
        }

        private async Task<Exception?> FinishSegmentAsync(Segment segment)
        {
            lock (_gate)
            {
                segment.EndedAt = Stopwatch.GetTimestamp();
            }

            Exception? error = null;
            try
            {
                segment.Native.Stop();
                await segment.Native.Completion.ConfigureAwait(false);
                if (segment.Native.Started.IsCompletedSuccessfully)
                {
                    _started.TrySetResult();
                }
            }
            catch (Exception failure)
            {
                error = failure;
            }
            finally
            {
                // Let the muxer write the last fragment before freezing this window's buffer.
                await segment.Buffer.SealAsync().ConfigureAwait(false);
                segment.Sealed.TrySetResult();
            }

            return segment.Buffer.Error.IsCompletedSuccessfully ? segment.Buffer.Error.Result : error;
        }

        public async Task<ReplaySaveResult> SaveAsync(string folder)
        {
            var timestamp = DateTime.Now;
            var exports = new List<Export>();
            List<Segment> candidates;
            var paths = new List<string>();
            string? replayFolder = null;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failures = 0;
            Exception? firstError = null;
            lock (_gate)
            {
                if (_stopping || _saving is not null)
                {
                    throw new InvalidOperationException("Replay is stopping or a save is already in progress.");
                }

                candidates = NewestFirst().ToList();
                _saving = finished;
            }

            try
            {
                // Fill the selected length with recorded media, newest first, so window switch gaps and
                // capture startup don't shorten the save.
                var remaining = _replay.Duration;
                foreach (var segment in candidates)
                {
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    if (segment.EndedAt.HasValue)
                    {
                        await segment.Sealed.Task.ConfigureAwait(false);
                    }

                    remaining -= AddExport(segment, remaining);
                }

                if (exports.Count == 0)
                {
                    throw new InvalidOperationException(firstError?.Message ?? "Replay is still filling.", firstError);
                }

                replayFolder = await Task.Run(() => CaptureFile.CreateReplayFolder(folder, timestamp)).ConfigureAwait(false);
                exports.Sort((left, right) => left.Segment.StartedAt.CompareTo(right.Segment.StartedAt));
                var order = 0;
                for (var index = 0; index < exports.Count;)
                {
                    var first = exports[index++];
                    var compatible = new List<ReplayBuffer.ExportSnapshot> { first.Snapshot };
                    while (index < exports.Count && exports[index].Segment.Visit == first.Segment.Visit &&
                        first.Snapshot.CanJoin(exports[index].Snapshot))
                    {
                        compatible.Add(exports[index++].Snapshot);
                    }

                    try
                    {
                        paths.Add(await ReplayBuffer.WriteNumberedClipAsync(replayFolder, first.Segment.Program,
                            ++order, compatible).ConfigureAwait(false));
                        // Like single-window replay, a saved clip leaves the buffer so the next save holds only
                        // newer footage instead of repeating it.
                        foreach (var snapshot in compatible)
                        {
                            snapshot.ConsumeOnDispose = true;
                        }
                    }
                    catch (Exception error)
                    {
                        failures++;
                        firstError ??= error;
                    }
                }

                if (paths.Count == 0)
                {
                    throw new InvalidOperationException(firstError?.Message ?? "Replay is still filling.", firstError);
                }

                return new ReplaySaveResult(paths, failures, firstError?.Message);
            }
            finally
            {
                if (replayFolder is not null && paths.Count == 0)
                {
                    CaptureFile.RemoveEmptyFolder(replayFolder);
                }

                foreach (var export in exports)
                {
                    export.Snapshot.Dispose();
                }

                lock (_gate)
                {
                    _saving = null;
                    finished.TrySetResult();
                }
            }

            TimeSpan AddExport(Segment segment, TimeSpan length)
            {
                try
                {
                    if (segment.Buffer.CaptureExport(length) is { } snapshot)
                    {
                        exports.Add(new Export(segment, snapshot));
                        return TimeSpan.FromTicks(snapshot.Duration);
                    }
                }
                catch (Exception error)
                {
                    failures++;
                    firstError ??= error;
                }

                return TimeSpan.Zero;
            }
        }

        private async Task PruneAsync(bool disposeAll = false)
        {
            Segment[] expired;
            lock (_gate)
            {
                if (_saving is not null)
                {
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                var newer = TimeSpan.Zero;
                var list = new List<Segment>();
                foreach (var segment in NewestFirst())
                {
                    var available = segment.Buffer.Available;
                    // Newer segments already fill a save, or long gaps would pull in stale footage.
                    if (disposeAll || segment.EndedAt is { } end && (newer >= _replay.Duration ||
                        available == TimeSpan.Zero || Stopwatch.GetElapsedTime(end, now) >= 2 * _replay.Duration))
                    {
                        list.Add(segment);
                    }

                    newer += available;
                }

                expired = list.ToArray();
                foreach (var segment in expired)
                {
                    _segments.Remove(segment);
                }
            }

            foreach (var segment in expired)
            {
                await segment.Buffer.DisposeAsync().ConfigureAwait(false);
            }
        }

        private IEnumerable<Segment> NewestFirst() => _segments.OrderByDescending(segment => segment.StartedAt);

        private static bool IsAvailable(WindowsForegroundWindow.Target? target) =>
            target is null || WindowsForegroundWindow.IsAvailable(target.Value);
    }
}
