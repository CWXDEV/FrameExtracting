using System;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FrameExtracting.App.Recording.Replay;

// The window an "Active window" replay shows: always the one in front. Focusing the desktop is not a switch, because
// there is no other window to show.
internal sealed class WindowsActiveWindow : IDisposable
{
    // Smaller ones are tooltips, splash screens and the like, and below what some encoders accept.
    private const int MinimumWidth = 320, MinimumHeight = 240;
    private readonly WindowsForegroundWindow _foreground;
    private readonly object _gate = new();
    private WindowsForegroundWindow.Target? _candidate;

    public WindowsActiveWindow(WindowsForegroundWindow foreground)
    {
        _foreground = foreground;
        _candidate = WindowsForegroundWindow.GetMainWindow(foreground.GetTarget());
        foreground.Changed += Follow;
    }

    public WindowsForegroundWindow.Target? Current { get; private set; }

    public bool IsOpen => Current is { } window && WindowsForegroundWindow.GetProcessId(window.Handle) == window.ProcessId;
    public bool IsMinimized => Current is { } window && PInvoke.IsIconic((HWND)window.Handle);

    private void Follow(WindowsForegroundWindow.Target? target)
    {
        target = WindowsForegroundWindow.GetMainWindow(target);
        lock (_gate)
        {
            _candidate = target;
        }
    }

    // Returns whether the replay has to move on to another window now.
    public bool Update()
    {
        lock (_gate)
        {
            if (_candidate is not { } next || next == Current ||
                !PInvoke.GetClientRect((HWND)next.Handle, out var client) ||
                client.Width < MinimumWidth || client.Height < MinimumHeight)
            {
                return false;
            }

            Current = next;
            return true;
        }
    }

    public void Dispose() => _foreground.Changed -= Follow;
}
