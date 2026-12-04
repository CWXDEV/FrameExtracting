using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;

namespace FrameExtracting.App.Shortcuts;

internal enum ShortcutAction { Record, SaveReplay }

internal sealed class WindowsShortcuts : IDisposable
{
    private const uint AppCommandMessage = 0x0319;
    private const ushort Pause = 0x13;
    private const ushort PrintScreen = 0x2c;
    private readonly Window _window;
    private readonly Action<ShortcutAction> _activate;
    private readonly WindowsKeyboardListener _keyboard;
    private readonly ShortcutGesture?[] _bindings = new ShortcutGesture?[2];
    private readonly Dictionary<uint, ushort> _held = [];
    private readonly HashSet<ushort> _keys = [];
    private ShortcutAction? _pending;
    private Action<ShortcutGesture>? _capture;
    private ShortcutGesture? _recorded;
    private bool _captureReady;
    private bool _disposed;

    public WindowsShortcuts(Window window, Action<ShortcutAction> activate)
    {
        _window = window;
        _activate = activate;
        _keyboard = new WindowsKeyboardListener((key, scan, extended, down) =>
            Dispatcher.UIThread.Post(() => ReadKeyboard(key, scan, extended, down), DispatcherPriority.Input));
        if (IsAvailable)
        {
            Win32Properties.AddWndProcHookCallback(window, OnMessage);
        }
    }

    public bool IsAvailable => _keyboard.IsAvailable;
    public bool CaptureIsComplete => _captureReady;

    public bool TrySet(ShortcutAction action, ShortcutGesture? gesture)
    {
        var slot = (int)action;
        if (gesture is not null && (!IsAvailable || _bindings[1 - slot]?.HasSameKeys(gesture) == true))
        {
            return false;
        }

        _bindings[slot] = gesture;
        _pending = null;
        _keyboard.Enabled = _capture is not null || _bindings[0] is not null || _bindings[1] is not null;
        if (_bindings[0] is null && _bindings[1] is null)
        {
            ResetKeys();
        }

        return true;
    }

    public void BeginCapture(Action<ShortcutGesture> capture)
    {
        CancelCapture();
        _capture = capture;
        _keyboard.Enabled = true;
    }

    public void CancelCapture()
    {
        _capture = null;
        _keyboard.Enabled = !_disposed && (_bindings[0] is not null || _bindings[1] is not null);
        ResetKeys();
    }

    private void ResetKeys()
    {
        _held.Clear();
        _keys.Clear();
        _pending = null;
        _recorded = null;
        _captureReady = false;
    }

    private nint OnMessage(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (_capture is not null && message is (>= 0x0100 and <= 0x0107) or AppCommandMessage)
        {
            handled = true;
            return message == AppCommandMessage ? 1 : 0;
        }

        return 0;
    }

    private void ReadKeyboard(ushort key, uint scan, bool extended, bool down)
    {
        if (_disposed || key is 0 or >= 0xff || scan == 0xff
            || (_capture is null ? _bindings[0] is null && _bindings[1] is null : !_window.IsActive))
        {
            return;
        }

        var physical = scan == 0 ? 0x10000u | key : scan | (extended ? 0x100u : 0u);
        var logical = LogicalKey(key, extended);

        // Pause can arrive without a release and Print Screen can arrive as a release only.
        if (!down && key == PrintScreen && !_held.ContainsKey(physical))
        {
            HandleKey(physical, logical, down: true);
        }

        HandleKey(physical, logical, down);
        if (down && key == Pause)
        {
            HandleKey(physical, logical, down: false);
        }
    }

    private void HandleKey(uint physical, ushort key, bool down)
    {
        var changed = down ? _held.TryAdd(physical, key) : _held.Remove(physical, out key);
        if (!changed)
        {
            return;
        }

        var count = _keys.Count;
        if (!down && _capture is not null && _recorded is null && !_held.ContainsValue(key))
        {
            _recorded = new ShortcutGesture(_keys);
        }

        _keys.Clear();
        _keys.UnionWith(_held.Values);
        if (_capture is { } capture)
        {
            if (_keys.Count == 0 && _recorded is { } recorded && !_captureReady)
            {
                _captureReady = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_capture, capture) && ReferenceEquals(_recorded, recorded))
                    {
                        CancelCapture();
                        capture(recorded);
                    }
                }, DispatcherPriority.Background);
            }
        }
        else if (down && _keys.Count != count)
        {
            // Match again on every press so a larger chord can supersede an overlapping shortcut.
            _pending = _bindings[0]?.Matches(_keys) == true ? ShortcutAction.Record
                : _bindings[1]?.Matches(_keys) == true ? ShortcutAction.SaveReplay : null;
        }
        else if (!down && _keys.Count != count && _pending is { } action)
        {
            _pending = null;
            var binding = _bindings[(int)action];
            Dispatcher.UIThread.Post(() =>
            {
                if (_capture is null && ReferenceEquals(binding, _bindings[(int)action]))
                {
                    _activate(action);
                }
            });
        }
    }

    private static ushort LogicalKey(ushort key, bool extended) => key switch
    {
        0xa0 or 0xa1 => ShortcutGesture.Shift,
        0xa2 or 0xa3 => ShortcutGesture.Ctrl,
        0xa4 or 0xa5 => ShortcutGesture.Alt,
        0x5c => ShortcutGesture.Win,
        0x0d when extended => ShortcutGesture.NumpadEnter,
        0x2d when !extended => 0x60,
        0x23 when !extended => 0x61,
        0x28 when !extended => 0x62,
        0x22 when !extended => 0x63,
        0x25 when !extended => 0x64,
        0x0c when !extended => 0x65,
        0x27 when !extended => 0x66,
        0x24 when !extended => 0x67,
        0x26 when !extended => 0x68,
        0x21 when !extended => 0x69,
        0x2e when !extended => 0x6e,
        _ => key
    };

    public static string KeyName(ushort key) => key switch
    {
        ShortcutGesture.Ctrl => "Ctrl",
        ShortcutGesture.Alt => "Alt",
        ShortcutGesture.Shift => "Shift",
        ShortcutGesture.Win => "Win",
        ShortcutGesture.NumpadEnter => "Numpad Enter",
        >= 0x60 and <= 0x69 => $"Numpad {key - 0x60}",
        0x6a => "Numpad *",
        0x6b => "Numpad +",
        0x6d => "Numpad -",
        0x6e => "Numpad Decimal",
        0x6f => "Numpad /",
        >= 0x70 and <= 0x87 => $"F{key - 0x70 + 1}",
        _ => GetKeyName(key)
    };

    private static string GetKeyName(ushort key)
    {
        var scan = MapVirtualKey(key, 4);
        var name = new StringBuilder(64);
        var details = (int)((scan & 0xff) << 16 | (scan > 0xff ? 1u << 24 : 0));
        return scan != 0 && GetKeyNameText(details, name, name.Capacity) > 0 ? name.ToString() : $"Key 0x{key:X2}";
    }

    public void Dispose()
    {
        _disposed = true;
        CancelCapture();
        Array.Clear(_bindings);
        if (IsAvailable)
        {
            Win32Properties.RemoveWndProcHookCallback(_window, OnMessage);
        }
        _keyboard.Dispose();
    }

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint key, uint mode);

    [DllImport("user32.dll", EntryPoint = "GetKeyNameTextW", CharSet = CharSet.Unicode)]
    private static extern int GetKeyNameText(int details, StringBuilder name, int capacity);
}
