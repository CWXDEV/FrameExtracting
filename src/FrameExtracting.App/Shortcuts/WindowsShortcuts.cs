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
    private const uint PowerBroadcastMessage = 0x0218;
    private const int ResumeAutomatic = 0x12;
    private const ushort Pause = 0x13;
    private const ushort PrintScreen = 0x2c;
    private readonly Window _window;
    private readonly Action<ShortcutAction> _activate;
    private readonly bool _rawKeyboard;
    private readonly WindowsKeyboardListener? _keyboardHook;
    private readonly ShortcutGesture?[] _bindings = new ShortcutGesture?[2];
    private readonly Dictionary<(nint Device, uint Scan), ushort> _held = [];
    private readonly HashSet<ushort> _keys = [];
    private ShortcutAction? _pending;
    private Action<ShortcutGesture>? _capture;
    private ShortcutGesture? _recorded;
    private bool _captureReady;
    private bool _disposed;

    public WindowsShortcuts(Window window, nint handle, Action<ShortcutAction> activate)
    {
        _window = window;
        _activate = activate;
        _rawKeyboard = WindowsRawKeyboard.TryRegister(handle);
        if (!_rawKeyboard)
        {
            _keyboardHook = new WindowsKeyboardListener((key, scan, extended, down) =>
                Dispatcher.UIThread.Post(() => ReadKeyboard(0, key,
                    scan | (extended ? WindowsRawKeyboard.ExtendedScan : 0), down), DispatcherPriority.Input));
        }
        if (IsAvailable)
        {
            Win32Properties.AddWndProcHookCallback(window, OnMessage);
        }
    }

    public bool IsAvailable => _rawKeyboard || _keyboardHook?.IsAvailable == true;
    public bool CaptureIsComplete => _captureReady;
    private bool HasBindings => _bindings[0] is not null || _bindings[1] is not null;
    private bool WantsKeyboardInput => !_disposed && (_capture is null ? HasBindings : _window.IsActive);

    public bool TrySet(ShortcutAction action, ShortcutGesture? gesture)
    {
        var slot = (int)action;
        if (gesture is not null && (!IsAvailable || _bindings[1 - slot]?.HasSameKeys(gesture) == true))
        {
            return false;
        }

        _bindings[slot] = gesture;
        _pending = null;
        UpdateHook();
        if (!HasBindings)
        {
            ResetKeys();
        }

        return true;
    }

    public void BeginCapture(Action<ShortcutGesture> capture)
    {
        CancelCapture();
        _capture = capture;
        UpdateHook();
    }

    public void CancelCapture()
    {
        _capture = null;
        UpdateHook();
        ResetKeys();
    }

    private void UpdateHook()
    {
        if (_keyboardHook is { } hook)
        {
            hook.Enabled = !_disposed && (_capture is not null || HasBindings);
        }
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
        if (_rawKeyboard && message == WindowsRawKeyboard.InputMessage)
        {
            if (WantsKeyboardInput && WindowsRawKeyboard.TryRead(lParam, out var key))
            {
                ReadKeyboard(key.Device, key.Key, key.Scan, key.Down);
            }
            // Let Avalonia pass WM_INPUT to DefWindowProc for foreground input cleanup.
        }
        else if ((_rawKeyboard && message == WindowsRawKeyboard.DeviceChangeMessage &&
                  wParam == WindowsRawKeyboard.DeviceRemoval) ||
                 (message == PowerBroadcastMessage && wParam == ResumeAutomatic))
        {
            if (!_captureReady)
            {
                ResetKeys();
            }
        }
        else if (_capture is not null && message is (>= 0x0100 and <= 0x0107) or AppCommandMessage)
        {
            handled = true;
            return message == AppCommandMessage ? 1 : 0;
        }

        return 0;
    }

    private void ReadKeyboard(nint device, ushort key, uint scan, bool down)
    {
        if (!WantsKeyboardInput || key is 0 or >= 0xff || (scan & 0xff) == 0xff)
        {
            return;
        }

        const uint NoScan = 0x10000;
        var physical = (device, (scan & 0xff) == 0 ? NoScan | scan | key : scan);
        var logical = LogicalKey(key, (scan & WindowsRawKeyboard.ExtendedScan) != 0);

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

    private void HandleKey((nint Device, uint Scan) physical, ushort key, bool down)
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
            ArmShortcut(key);
        }
        else if (!down && _keys.Count != count && _pending is { } action &&
                 _bindings[(int)action] is { } binding && binding.Contains(key))
        {
            _pending = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _capture is null && ReferenceEquals(binding, _bindings[(int)action]))
                {
                    _activate(action);
                }
            });
        }
    }

    private void ArmShortcut(ushort key)
    {
        _pending = null;
        var matchSize = 0;
        for (var slot = 0; slot < _bindings.Length; slot++)
        {
            if (_bindings[slot] is { } binding && binding.KeyCount >= matchSize &&
                binding.Contains(key) && binding.Matches(_keys))
            {
                // An additional key can complete a larger chord. A tie is ambiguous.
                _pending = binding.KeyCount == matchSize ? null : (ShortcutAction)slot;
                matchSize = binding.KeyCount;
            }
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
        if (_rawKeyboard)
        {
            WindowsRawKeyboard.Unregister();
        }
        _keyboardHook?.Dispose();
    }

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint key, uint mode);

    [DllImport("user32.dll", EntryPoint = "GetKeyNameTextW", CharSet = CharSet.Unicode)]
    private static extern int GetKeyNameText(int details, StringBuilder name, int capacity);
}
