using System;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;

namespace FrameExtracting.App.Recording;

// Watches which program is in use, to name recordings after it.
internal sealed class WindowsForegroundWindow : IDisposable
{
    private const uint ForegroundChanged = 0x0003;
    private const uint SkipOwnProcess = 0x0002;
    private const uint RootOwner = 3;
    private const uint Cloaked = 14;
    private readonly WinEventCallback _callback;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private nint _hook;
    private Target? _last;

    internal readonly record struct Target(nint Handle, uint ProcessId);

    public WindowsForegroundWindow()
    {
        _callback = OnForegroundChanged;
        _hook = SetWinEventHook(ForegroundChanged, ForegroundChanged, 0, _callback, 0, 0, SkipOwnProcess);
        Remember(GetForegroundWindow());
        // A new foreground window can become visible and ready after Windows sends the focus event.
        _refresh.Tick += (_, _) => Remember(GetForegroundWindow());
        _refresh.Start();
    }

    public event Action<Target?>? Changed;

    public static uint GetProcessId(nint window) =>
        GetWindowThreadProcessId(window, out var processId) != 0 ? processId : 0;

    // The window that owns a dialog or popup, or the window itself.
    public static Target? GetMainWindow(Target? target)
    {
        if (target is { } window)
        {
            var owner = GetAncestor(window.Handle, RootOwner);
            if (owner != 0 && owner != window.Handle && TryGetTarget(owner) is { } main &&
                main.ProcessId == window.ProcessId)
            {
                return main;
            }
        }

        return target;
    }

    public Target? GetTarget()
    {
        Remember(GetForegroundWindow());
        return _last;
    }

    private void OnForegroundChanged(nint hook, uint eventType, nint window, int objectId, int childId,
        uint threadId, uint eventTime) => Remember(window);

    private void Remember(nint window)
    {
        if (GetProcessId(window) == Environment.ProcessId)
        {
            return;
        }

        var target = TryGetTarget(window);
        if (target != _last)
        {
            _last = target;
            Changed?.Invoke(target);
        }
    }

    private static Target? TryGetTarget(nint window)
    {
        if (window == 0 || window == GetShellWindow() || !IsWindowVisible(window) || IsIconic(window) ||
            GetWindowThreadProcessId(window, out var processId) == 0 || processId == Environment.ProcessId ||
            IsDesktopSurface(window) || !GetClientRect(window, out var client) || client.Right <= 0 || client.Bottom <= 0 ||
            (DwmGetWindowAttribute(window, Cloaked, out var cloaked, sizeof(uint)) == 0 && cloaked != 0))
        {
            return null;
        }

        return new Target(window, processId);
    }

    private static bool IsDesktopSurface(nint window)
    {
        var name = new StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        return name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or
            // Alt+Tab and Task View
            "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "TaskSwitcherWnd" or "ForegroundStaging" or
            // Start, search and the notification center. Store apps sit in a frame window of another class.
            "Windows.UI.Core.CoreWindow";
    }

    public void Dispose()
    {
        _refresh.Stop();
        if (_hook != 0)
        {
            UnhookWinEvent(_hook);
            _hook = 0;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinEventCallback(nint hook, uint eventType, nint window, int objectId, int childId,
        uint threadId, uint eventTime);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint first, uint last, nint module, WinEventCallback callback,
        uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int capacity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);
}
