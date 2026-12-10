using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrameExtracting.App.Shortcuts;

internal static class WindowsRawKeyboard
{
    public const uint InputMessage = 0x00ff;
    public const uint DeviceChangeMessage = 0x00fe;
    public const int DeviceRemoval = 2;
    public const uint ExtendedScan = 0x100;
    private const uint E1Scan = 0x200;
    private const ushort GenericDesktopPage = 1;
    private const ushort KeyboardUsage = 6;
    private const uint InputSink = 0x100;
    private const uint DeviceNotify = 0x2000;
    private const uint Remove = 1;
    private const uint ReadInput = 0x10000003;
    private const uint KeyboardType = 1;
    private const ushort Break = 1;
    private const ushort E0 = 2;
    private const ushort E1 = 4;
    private static readonly uint DeviceSize = (uint)Marshal.SizeOf<RawInputDevice>();
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<RawInputHeader>();
    private static readonly uint KeyboardSize = HeaderSize + (uint)Marshal.SizeOf<RawKeyboard>();
    private static readonly uint InputSize = (uint)Marshal.SizeOf<RawInput>();

    public static bool TryRegister(nint window)
    {
        var device = new RawInputDevice(GenericDesktopPage, KeyboardUsage, InputSink | DeviceNotify, window);
        if (RegisterRawInputDevices(in device, 1, DeviceSize))
        {
            return true;
        }

        Debug.WriteLine($"Raw keyboard registration failed ({Marshal.GetLastWin32Error()}).");
        return false;
    }

    public static void Unregister()
    {
        var device = new RawInputDevice(GenericDesktopPage, KeyboardUsage, Remove, 0);
        RegisterRawInputDevices(in device, 1, DeviceSize);
    }

    public static bool TryRead(nint handle, out (nint Device, ushort Key, uint Scan, bool Down) key)
    {
        key = default;
        var size = InputSize;
        var bytes = GetRawInputData(handle, ReadInput, out var input, ref size, HeaderSize);
        if (bytes == uint.MaxValue || bytes < KeyboardSize || input.Header.Type != KeyboardType)
        {
            return false;
        }

        var keyboard = input.Data.Keyboard;
        // Some extended keys include a synthetic Shift scan in their hardware sequence.
        if ((keyboard.Flags & E0) != 0 && keyboard.MakeCode is 0x2a or 0x36)
        {
            return false;
        }

        var prefix = (keyboard.Flags & E0) != 0 ? ExtendedScan : (keyboard.Flags & E1) != 0 ? E1Scan : 0;
        key = (input.Header.Device, keyboard.VirtualKey, keyboard.MakeCode | prefix, (keyboard.Flags & Break) == 0);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct RawInputDevice(ushort usagePage, ushort usage, uint flags, nint window)
    {
        public readonly ushort UsagePage = usagePage;
        public readonly ushort Usage = usage;
        public readonly uint Flags = flags;
        public readonly nint Window = window;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type, Size;
        public nint Device, Parameter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboard
    {
        public ushort MakeCode, Flags, Reserved, VirtualKey;
        public uint Message, ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInput
    {
        public RawInputHeader Header;
        public RawInputData Data;
    }

    // The native union also contains RAWMOUSE, which is 24 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct RawInputData
    {
        [FieldOffset(0)] public RawKeyboard Keyboard;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(in RawInputDevice device, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint input, uint command, out RawInput data,
        ref uint size, uint headerSize);
}
