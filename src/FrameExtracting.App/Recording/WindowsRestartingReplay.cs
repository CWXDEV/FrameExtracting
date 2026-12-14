using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FrameExtracting.App.Recording;

internal sealed partial class WindowsRecordingBackend
{
    // Replay of one source. When the capture or its hardware encoder fails after replay has started, for example
    // with MF_E_NOTACCEPTING after a driver hiccup, a new capture takes over and the footage buffered so far is kept.
    private sealed class RestartingReplaySession : IReplaySession
    {
        private sealed class Piece(NativeSession native, ReplayBuffer buffer, string program)
        {
            public NativeSession Native { get; } = native;
            public ReplayBuffer Buffer { get; } = buffer;
            public string Program { get; } = program;
            public long StartedAt { get; } = Stopwatch.GetTimestamp();
            public long? EndedAt { get; set; }
            public Task Ending { get; } = Task.WhenAny(native.Completion, buffer.Error);
        }

        // More failures than this within the window mean the encoder cannot recover, so replay stops.
        private const int MaximumRestarts = 3;
        private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1);

        private readonly WindowsRecordingBackend _backend;
        private readonly RecordingOptions _options;
        private readonly ReplayOptions _replay;
        private readonly object _gate = new();
        private readonly List<Piece> _pieces = [];
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Piece _current;
        private TaskCompletionSource? _saving;
        private volatile bool _stopping;

        public RestartingReplaySession(WindowsRecordingBackend backend, RecordingOptions options, ReplayOptions replay)
        {
            _backend = backend;
            _options = options;
            _replay = replay;
            _current = StartPiece();
            _pieces.Add(_current);
            Completion = RunAsync();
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
                    foreach (var piece in NewestFirst())
                    {
                        remaining -= piece.Buffer.AvailableWithin(remaining);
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
                    return _current.Buffer.StorageNotice;
                }
            }
        }

        public void Stop()
        {
            Piece current;
            lock (_gate)
            {
                if (_stopping)
                {
                    return;
                }

                _stopping = true;
                current = _current;
            }

            current.Buffer.StopBuffering();
            current.Native.Stop();
            _stopRequested.TrySetResult();
        }

        private Piece StartPiece()
        {
            // Resolve again on every start, so a restart follows the window that is active now.
            var (native, buffer, program) = _backend.StartBufferedCapture(
                _options with { Source = _backend.ResolveSource(_options.Source) }, _replay);
            var piece = new Piece(native, buffer, program);
            _ = TrackStartAsync(native.Started);
            return piece;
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

        private async Task RunAsync()
        {
            Exception? failure = null;
            var restarts = new Queue<long>();
            try
            {
                while (failure is null && !_stopping)
                {
                    var piece = _current;
                    await piece.Ending.ConfigureAwait(false);
                    var error = await FinishPieceAsync(piece).ConfigureAwait(false);
                    if (_stopping)
                    {
                        failure = error;
                        break;
                    }

                    error ??= new InvalidOperationException("Replay capture ended unexpectedly.");
                    if (!_started.Task.IsCompletedSuccessfully)
                    {
                        // Replay never ran, so the settings or the source are at fault, not a passing encoder error.
                        failure = error;
                        break;
                    }

                    failure = await RestartAsync(error, restarts).ConfigureAwait(false);
                    await PruneAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                Stop();
                await FinishPieceAsync(_current).ConfigureAwait(false);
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

            if (failure is not null)
            {
                throw failure;
            }
        }

        // Starts a new capture after `error`. Returns the error that ends replay, or null when capture runs again
        // or replay is stopping.
        private async Task<Exception?> RestartAsync(Exception error, Queue<long> restarts)
        {
            while (true)
            {
                var now = Stopwatch.GetTimestamp();
                while (restarts.Count > 0 && Stopwatch.GetElapsedTime(restarts.Peek(), now) > RestartWindow)
                {
                    restarts.Dequeue();
                }

                if (restarts.Count >= MaximumRestarts)
                {
                    return error;
                }

                restarts.Enqueue(now);
                Trace.TraceWarning("Replay capture failed and is restarting: {0}", error.Message);
                await Task.WhenAny(Task.Delay(RestartDelay), _stopRequested.Task).ConfigureAwait(false);
                if (_stopping)
                {
                    return null;
                }

                Piece next;
                try
                {
                    next = StartPiece();
                }
                catch (Exception startError)
                {
                    error = startError;
                    continue;
                }

                lock (_gate)
                {
                    if (!_stopping)
                    {
                        _pieces.Add(next);
                        _current = next;
                        return null;
                    }
                }

                next.Buffer.StopBuffering();
                await FinishPieceAsync(next).ConfigureAwait(false);
                await next.Buffer.DisposeAsync().ConfigureAwait(false);
                return null;
            }
        }

        private async Task<Exception?> FinishPieceAsync(Piece piece)
        {
            Exception? error = null;
            try
            {
                piece.Native.Stop();
                await piece.Native.Completion.ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                error = failure;
            }
            finally
            {
                // Let the muxer write the last fragment before freezing this buffer.
                await piece.Buffer.SealAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    piece.EndedAt ??= Stopwatch.GetTimestamp();
                }
            }

            return piece.Buffer.Error.IsCompletedSuccessfully ? piece.Buffer.Error.Result : error;
        }

        public async Task<ReplaySaveResult> SaveAsync(string folder)
        {
            var timestamp = DateTime.Now;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            List<Piece> candidates;
            lock (_gate)
            {
                if (_stopping || _saving is not null)
                {
                    throw new InvalidOperationException("Replay is stopping or a save is already in progress.");
                }

                candidates = NewestFirst().ToList();
                _saving = finished;
            }

            var snapshots = new List<ReplayBuffer.ExportSnapshot>();
            try
            {
                // Fill the selected length newest first, across encoder restarts, as long as the pieces join.
                string? program = null;
                var remaining = _replay.Duration;
                foreach (var piece in candidates)
                {
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    if (piece.Buffer.CaptureExport(remaining) is not { } snapshot)
                    {
                        continue;
                    }

                    if (snapshots.Count > 0 && !snapshots[^1].CanJoin(snapshot))
                    {
                        snapshot.Dispose();
                        break;
                    }

                    snapshots.Add(snapshot);
                    program ??= piece.Program;
                    remaining -= TimeSpan.FromTicks(snapshot.Duration);
                }

                if (program is null)
                {
                    throw new InvalidOperationException("Replay is still filling or a save is already in progress.");
                }

                snapshots.Reverse();
                var path = await ReplayBuffer.WriteClipAsync(Path.Combine(folder, program), program, timestamp, snapshots)
                    .ConfigureAwait(false);
                foreach (var snapshot in snapshots)
                {
                    snapshot.ConsumeOnDispose = true;
                }

                return new ReplaySaveResult([path]);
            }
            finally
            {
                foreach (var snapshot in snapshots)
                {
                    snapshot.Dispose();
                }

                lock (_gate)
                {
                    _saving = null;
                    finished.TrySetResult();
                }
            }
        }

        private async Task PruneAsync(bool disposeAll = false)
        {
            Piece[] expired;
            lock (_gate)
            {
                if (_saving is not null && !disposeAll)
                {
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                var newer = TimeSpan.Zero;
                var list = new List<Piece>();
                foreach (var piece in NewestFirst())
                {
                    var available = piece.Buffer.Available;
                    if (disposeAll || piece.EndedAt is { } end && (newer >= _replay.Duration ||
                        available == TimeSpan.Zero || Stopwatch.GetElapsedTime(end, now) >= 2 * _replay.Duration))
                    {
                        list.Add(piece);
                    }

                    newer += available;
                }

                expired = list.ToArray();
                foreach (var piece in expired)
                {
                    _pieces.Remove(piece);
                }
            }

            foreach (var piece in expired)
            {
                await piece.Buffer.DisposeAsync().ConfigureAwait(false);
            }
        }

        private IEnumerable<Piece> NewestFirst() => _pieces.OrderByDescending(piece => piece.StartedAt);
    }
}
