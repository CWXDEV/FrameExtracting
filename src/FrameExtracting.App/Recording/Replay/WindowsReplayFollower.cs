using System;
using System.Diagnostics;

namespace FrameExtracting.App.Recording.Replay;

// Decides which window the replay shows. Brief focus changes are ignored when every window gets its own clip.
internal sealed class WindowsReplayFollower : IDisposable
{
    private static readonly TimeSpan WindowConfirmation = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan DesktopConfirmation = TimeSpan.FromMilliseconds(750);
    private readonly WindowsForegroundWindow _foreground;
    private readonly bool _separate;
    private readonly object _gate = new();
    private WindowsForegroundWindow.Target? _candidate;
    private long _since;

    public WindowsReplayFollower(WindowsForegroundWindow foreground, bool separate)
    {
        _foreground = foreground;
        _separate = separate;
        _candidate = Main(foreground.GetTarget());
        Current = _candidate;
        foreground.Changed += Follow;
    }

    // Null shows the whole display.
    public WindowsForegroundWindow.Target? Current { get; private set; }

    private WindowsForegroundWindow.Target? Main(WindowsForegroundWindow.Target? target) =>
        _separate ? WindowsForegroundWindow.GetReplayWindow(target) : target;

    private void Follow(WindowsForegroundWindow.Target? target)
    {
        target = Main(target);
        lock (_gate)
        {
            if (target != _candidate)
            {
                _candidate = target;
                _since = Stopwatch.GetTimestamp();
            }
        }
    }

    // Returns whether the replay has to show something else now.
    public bool Update()
    {
        lock (_gate)
        {
            if (_candidate == Current || _separate && Stopwatch.GetElapsedTime(_since) <
                (_candidate is null ? DesktopConfirmation : WindowConfirmation))
            {
                return false;
            }

            Current = _candidate;
            return true;
        }
    }

    public void Dispose() => _foreground.Changed -= Follow;
}
