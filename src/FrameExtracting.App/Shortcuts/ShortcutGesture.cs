using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FrameExtracting.App.Shortcuts;

internal sealed class ShortcutGesture
{
    internal const ushort Shift = 0x10;
    internal const ushort Ctrl = 0x11;
    internal const ushort Alt = 0x12;
    internal const ushort Win = 0x5b;
    internal const ushort NumpadEnter = 0x10d;
    private const string StoredPrefix = "keys:";
    private readonly ushort[] _keys;

    public ShortcutGesture(IEnumerable<ushort> keys) =>
        _keys = keys.Distinct().OrderBy(ModifierOrder).ThenBy(key => key).ToArray();

    public int KeyCount => _keys.Length;
    public bool Contains(ushort key) => Array.IndexOf(_keys, key) >= 0;

    public bool Matches(HashSet<ushort> pressed) =>
        pressed.IsSupersetOf(_keys) &&
        !pressed.Any(key => key is (Ctrl or Alt or Shift or Win) && !Contains(key));

    public bool HasSameKeys(ShortcutGesture other) => _keys.SequenceEqual(other._keys);

    public string Format(Func<ushort, string> keyName) => string.Join(" + ", _keys.Select(keyName));

    public string ToPreference() =>
        StoredPrefix + string.Join(",", _keys.Select(key => key.ToString("X", CultureInfo.InvariantCulture)));

    public static bool TryParse(string text, out ShortcutGesture? gesture)
    {
        gesture = null;
        var value = text.Trim();
        if (value.Length == 0 || value.Equals("Off", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var keys = new HashSet<ushort>();
        if (value.StartsWith(StoredPrefix, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var token in value[StoredPrefix.Length..].Split(','))
            {
                if (!ushort.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key)
                    || key is not (>= 1 and < 0xff or NumpadEnter) || !keys.Add(key))
                {
                    return false;
                }
            }
        }
        else
        {
            // Earlier versions stored names such as Ctrl+Shift+F9.
            foreach (var token in value.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries))
            {
                var key = token switch
                {
                    "CTRL" => Ctrl,
                    "ALT" => Alt,
                    "SHIFT" => Shift,
                    _ => ReadLegacyKey(token)
                };
                if (key == 0 || !keys.Add(key))
                {
                    return false;
                }
            }
        }

        gesture = new ShortcutGesture(keys);
        return true;
    }

    private static ushort ReadLegacyKey(string token)
    {
        if (token.Length == 1 && token[0] is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
        {
            return token[0];
        }

        return token.StartsWith('F') && ushort.TryParse(token.AsSpan(1), out var number) && number is >= 1 and <= 24
            ? (ushort)(0x70 + number - 1) : (ushort)0;
    }

    private static int ModifierOrder(ushort key) => key switch
    {
        Ctrl => 0,
        Alt => 1,
        Shift => 2,
        Win => 3,
        _ => 4
    };
}
