using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FrameExtracting.App.Shortcuts;

internal sealed class WindowsKeyboardListener : IDisposable
{
    private const int LowLevelKeyboard = 13;
    private const uint Quit = 0x0012;
    private const uint KeyUp = 0x80;
    private const uint Extended = 1;
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly KeyCallback _callback;
    private readonly Action<ushort, uint, bool, bool> _onKey;
    private uint _threadId;

    public WindowsKeyboardListener(Action<ushort, uint, bool, bool> onKey)
    {
        _onKey = onKey;
        _callback = ReceiveKey;
        // The hook must keep processing messages while the recording UI or encoder is busy.
        new Thread(Listen) { IsBackground = true, Name = "Keyboard shortcuts" }.Start();
        IsAvailable = _started.Task.GetAwaiter().GetResult();
    }

    public bool IsAvailable { get; }
    public volatile bool Enabled;

    private void Listen()
    {
        PeekMessage(out _, 0, 0, 0, 0);
        _threadId = GetCurrentThreadId();
        var hook = SetWindowsHookEx(LowLevelKeyboard, _callback, GetModuleHandle(null), 0);
        _started.SetResult(hook != 0);
        if (hook == 0)
        {
            return;
        }

        try
        {
            while (GetMessage(out _, 0, 0, 0) > 0)
            {
                // Windows delivers low-level hook calls while this thread retrieves messages.
            }
        }
        finally
        {
            UnhookWindowsHookEx(hook);
        }
    }

    private nint ReceiveKey(int code, nint message, nint data)
    {
        if (code == 0 && Enabled)
        {
            try
            {
                var key = Marshal.PtrToStructure<KeyboardEvent>(data);
                _onKey((ushort)key.VirtualKey, key.ScanCode, (key.Flags & Extended) != 0, (key.Flags & KeyUp) == 0);
            }
            catch (Exception error)
            {
                Debug.WriteLine(error);
            }
        }

        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        Enabled = false;
        if (IsAvailable)
        {
            PostThreadMessage(_threadId, Quit, 0, 0);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint KeyCallback(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardEvent
    {
        public uint VirtualKey, ScanCode, Flags, Time;
        public nuint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint Parameter;
        public nint Data;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int type, KeyCallback callback, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out Message message, nint window, uint first, uint last);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, nuint parameter, nint data);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
