using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FrameExtracting.App.Recording;

internal enum SessionChange
{
    // Sign-out, restart or shut down has begun.
    Ending,
    // Sleep or hibernate, the lock screen, or the user switched away from this session.
    Away,
    // Back from sleep, or the user is back at this session.
    Back
}

// Tells the replay when Windows leaves or returns to the user's desktop, so footage from before a sleep,
// a lock, a restart or a user switch never ends up in a later replay. Raised on a background thread.
internal sealed class WindowsSessionEvents : IDisposable
{
    private const uint ReadObjects = 0x0001;
    private const int NameInformation = 2;

    public event Action<SessionChange>? Changed;

    public WindowsSessionEvents()
    {
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public void Dispose()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
    }

    // True once the user's own desktop is on screen with the taskbar running. While Windows shows the
    // Welcome, sign-out or lock screen, the input desktop is Winlogon, which this process cannot open.
    public static bool IsDesktopReady()
    {
        if (GetShellWindow() == 0)
        {
            return false;
        }

        var desktop = OpenInputDesktop(0, false, ReadObjects);
        if (desktop == 0)
        {
            return false;
        }

        try
        {
            var name = new char[64];
            return GetUserObjectInformation(desktop, NameInformation, name, name.Length * sizeof(char), out _) &&
                new string(name).TrimEnd('\0').Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs args) => Changed?.Invoke(SessionChange.Ending);

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Suspend)
        {
            Changed?.Invoke(SessionChange.Away);
        }
        else if (args.Mode == PowerModes.Resume)
        {
            Changed?.Invoke(SessionChange.Back);
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs args)
    {
        switch (args.Reason)
        {
            case SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect or
                SessionSwitchReason.SessionLogoff:
                Changed?.Invoke(SessionChange.Away);
                break;
            case SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect or
                SessionSwitchReason.SessionLogon or SessionSwitchReason.SessionUnlock:
                Changed?.Invoke(SessionChange.Back);
                break;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(nint handle, int index, [Out] char[] info, int length,
        out int needed);
}
