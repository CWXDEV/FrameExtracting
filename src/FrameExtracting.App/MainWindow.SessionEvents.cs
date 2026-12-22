using System;
using Avalonia.Threading;
#if WINDOWS_CAPTURE
using FrameExtracting.App.Recording;
#endif

namespace FrameExtracting.App;

// A replay holds only footage from the current sitting at the user's own desktop. It is cleared when
// Windows sleeps, locks, signs out, restarts or switches user, and it waits for the desktop before it starts,
// so the Welcome, sign-out and lock screens never end up in a saved replay.
public partial class MainWindow
{
    private bool _replayLeftoversDeleted;
#if WINDOWS_CAPTURE
    private static readonly TimeSpan SessionEndingHold = TimeSpan.FromSeconds(30);
    private const long DesktopSettleMilliseconds = 3000;
    private bool _sessionAway;
    private long _sessionEndingHoldUntil;
    private long? _desktopReadySince;
#endif

    private void InitializeSessionEvents()
    {
#if WINDOWS_CAPTURE
        if (_backend is null)
        {
            return;
        }

        var events = new WindowsSessionEvents();
        events.Changed += change => Dispatcher.UIThread.Post(() => OnSessionChanged(change));
        Closed += (_, _) => events.Dispose();
#endif
    }

#if WINDOWS_CAPTURE
    private void OnSessionChanged(SessionChange change)
    {
        switch (change)
        {
            case SessionChange.Ending:
                // If the sign-out or restart is cancelled, start again once Windows is back on the desktop.
                _sessionEndingHoldUntil = Environment.TickCount64 + (long)SessionEndingHold.TotalMilliseconds;
                ClearReplayForSessionChange();
                break;
            case SessionChange.Away:
                _sessionAway = true;
                ClearReplayForSessionChange();
                break;
            case SessionChange.Back:
                _sessionAway = false;
                break;
        }
    }

    // Drops the buffered footage and waits to start a fresh replay, as the app does at sign-in.
    private void ClearReplayForSessionChange()
    {
        _desktopReadySince = null;
        if (_closing || _replay is null || !_replayEnabledPreference)
        {
            return;
        }

        AppLog.Info("Replay is cleared because Windows is locking, sleeping or signing out");
        StopReplay();
        _restoreReplayTimer.Start();
        UpdateControls();
    }
#endif

    private bool ReplayMayStart()
    {
#if WINDOWS_CAPTURE
        var now = Environment.TickCount64;
        if (_sessionAway || now < _sessionEndingHoldUntil || !WindowsSessionEvents.IsDesktopReady())
        {
            _desktopReadySince = null;
            return false;
        }

        // Give the desktop a moment after sign-in, while Windows may still be drawing its Welcome animation.
        _desktopReadySince ??= now;
        return now - _desktopReadySince.Value >= DesktopSettleMilliseconds;
#else
        return true;
#endif
    }
}
