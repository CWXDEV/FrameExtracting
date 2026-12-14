using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace FrameExtracting.App.Recording;

// Keeps encoded replay fragments in video memory: large Direct3D 11 buffers that fill in order and are released
// once every fragment in them has aged out, which suits the replay's oldest-first pruning.
internal static unsafe class GpuReplayCache
{
    internal sealed class Slab(nint buffer, long generation)
    {
        public nint Buffer = buffer;
        public readonly long Generation = generation;
        public int Used;
        public int Live;
    }

    internal sealed record Block(Slab Slab, int Offset, int Length)
    {
        public bool IsLost => Slab.Generation != Volatile.Read(ref _generation);
    }

    internal const string FullNotice = "VRAM full, using RAM";
    internal const string UnavailableNotice = "VRAM unavailable, using RAM";
    internal const string LostNotice = "graphics driver reset, VRAM footage lost, using RAM";
    internal const string LostMessage =
        "The graphics driver reset, and the replay footage stored in VRAM was lost. Buffering continues in RAM.";
    private const int SlabSize = 64 << 20;
    private const int StagingSize = 4 << 20;
    private const long MinimumDedicatedMemory = 1L << 30;
    private static readonly long RetryInterval = Stopwatch.Frequency * 10;
    private static readonly object Gate = new();
    private static readonly List<Slab> Slabs = [];
    private static nint _device, _context, _adapter, _staging;
    private static Slab? _current;
    private static long _generation;
    private static long _retryAt;
    private static bool _unsupported;
    private static string? _lastNotice;

    // New slabs are refused once the process would use more than this share of its local video memory budget.
    // Debug builds can force it with FRAMEEXTRACTING_DEBUG_VRAM_BUDGET (0 tests the fallback to RAM).
    internal static double BudgetFraction =
#if DEBUG
        double.TryParse(Environment.GetEnvironmentVariable("FRAMEEXTRACTING_DEBUG_VRAM_BUDGET"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var forced)
            ? forced :
#endif
        0.8;

    public static long Generation => Volatile.Read(ref _generation);

    // Returns null when the payload has to stay in RAM, with the reason in `notice`.
    public static Block? Store(ReadOnlySpan<byte> payload, out string? notice)
    {
        lock (Gate)
        {
            var block = TryStore(payload, out notice);
            if (notice != _lastNotice)
            {
                _lastNotice = notice;
                if (notice is not null)
                {
                    Trace.TraceWarning($"Replay: {notice}.");
                }
            }

            return block;
        }
    }

    private static Block? TryStore(ReadOnlySpan<byte> payload, out string? notice)
    {
        notice = UnavailableNotice;
#if DEBUG
        if (DebugDeviceLoss())
        {
            return null;
        }
#endif
        if (!EnsureDevice() || payload.Length > SlabSize)
        {
            return null;
        }

        if (_current is null || SlabSize - _current.Used < payload.Length)
        {
            _current = null;
            if (!HasBudget())
            {
                notice = FullNotice;
                return null;
            }

            var description = new BufferDescription { ByteWidth = SlabSize };
            nint buffer;
            var result = Device(3, &description, null, &buffer); // ID3D11Device::CreateBuffer
            if (result < 0)
            {
                notice = result == unchecked((int)0x8007000E) ? FullNotice : UnavailableNotice;
                CheckDevice();
                return null;
            }

            _current = new Slab(buffer, _generation);
            Slabs.Add(_current);
        }

        var slab = _current;
        var box = new Box(slab.Used, payload.Length);
        fixed (byte* data = payload)
        {
            // ID3D11DeviceContext::UpdateSubresource, then Flush so uploads do not queue up in system memory.
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, Box*, void*, uint, uint, void>)Method(_context, 48))(
                _context, slab.Buffer, 0, &box, data, 0, 0);
        }
        Flush();
        if (!CheckDevice())
        {
            return null;
        }

        var block = new Block(slab, slab.Used, payload.Length);
        slab.Used += payload.Length;
        slab.Live++;
        notice = null;
        return block;
    }

    public static void Read(Block block, Span<byte> destination)
    {
        for (var done = 0; done < block.Length;)
        {
            var length = Math.Min(StagingSize, block.Length - done);
            lock (Gate)
            {
                if (block.IsLost)
                {
                    throw new LostException();
                }

                if (_staging == 0)
                {
                    var description = new BufferDescription { ByteWidth = StagingSize, Usage = 3, CpuAccessFlags = 0x20000 };
                    nint staging;
                    Check(Device(3, &description, null, &staging));
                    _staging = staging;
                }

                var box = new Box(block.Offset + done, length);
                // ID3D11DeviceContext::CopySubresourceRegion
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, Box*, void>)Method(_context, 46))(
                    _context, _staging, 0, 0, 0, 0, block.Slab.Buffer, 0, &box);
                MappedSubresource mapped;
                // ID3D11DeviceContext::Map for reading, which waits for the copy.
                Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int, uint, MappedSubresource*, int>)Method(_context, 14))(
                    _context, _staging, 0, 1, 0, &mapped));
                new ReadOnlySpan<byte>(mapped.Data, length).CopyTo(destination.Slice(done, length));
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Method(_context, 15))(_context, _staging, 0);
            }

            done += length;
        }
    }

    public static void Free(Block block)
    {
        lock (Gate)
        {
            var slab = block.Slab;
            if (!block.IsLost && --slab.Live == 0)
            {
                if (slab == _current)
                {
                    _current = null;
                }

                ReleaseSlab(slab);
            }
        }
    }

    private static bool EnsureDevice()
    {
        if (_device != 0)
        {
            return CheckDevice();
        }

        if (_unsupported || Stopwatch.GetTimestamp() < _retryAt)
        {
            return false;
        }

        _retryAt = Stopwatch.GetTimestamp() + RetryInterval;
        nint device = 0, context = 0, dxgiDevice = 0, adapter = 0, adapter3 = 0;
        try
        {
            // Default hardware adapter, which drives the primary display.
            if (D3D11CreateDevice(0, 1, 0, 0, null, 0, 7, &device, null, &context) < 0)
            {
                return false;
            }

            var dxgiDeviceId = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            var adapter3Id = new Guid("645967a4-1392-4310-a798-8053ce3e93fd");
            AdapterDescription description;
            if (QueryInterface(device, &dxgiDeviceId, &dxgiDevice) < 0 ||
                ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(dxgiDevice, 7))(dxgiDevice, &adapter) < 0 ||
                ((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Method(adapter, 8))(adapter, &description) < 0 ||
                QueryInterface(adapter, &adapter3Id, &adapter3) < 0)
            {
                return false;
            }

            if ((long)description.DedicatedVideoMemory < MinimumDedicatedMemory)
            {
                // Integrated graphics share system memory, so VRAM would save nothing.
                _unsupported = true;
                return false;
            }

            (_device, _context, _adapter) = (device, context, adapter3);
            device = context = adapter3 = 0;
            return true;
        }
        finally
        {
            Release(device);
            Release(context);
            Release(dxgiDevice);
            Release(adapter);
            Release(adapter3);
        }
    }

    private static bool HasBudget()
    {
        MemoryInfo info;
        // IDXGIAdapter3::QueryVideoMemoryInfo for the local (dedicated) segment group.
        return ((delegate* unmanaged[Stdcall]<nint, uint, int, MemoryInfo*, int>)Method(_adapter, 14))(_adapter, 0, 0, &info) >= 0 &&
            info.CurrentUsage + SlabSize <= info.Budget * BudgetFraction;
    }

    // A removed or reset device loses every buffer: drop them all and try a new device later.
    private static bool CheckDevice()
    {
        var reason = ((delegate* unmanaged[Stdcall]<nint, int>)Method(_device, 39))(_device); // GetDeviceRemovedReason
        return reason >= 0 || DropDevice(reason);
    }

    private static bool DropDevice(int reason)
    {
        Trace.TraceWarning($"Replay: the graphics device was removed ({RemovedReasonName(reason)}, 0x{reason:X8}); " +
            "fragments in VRAM are lost.");
        foreach (var slab in Slabs)
        {
            Release(slab.Buffer);
        }

        Slabs.Clear();
        _current = null;
        Release(_staging);
        Release(_context);
        Release(_adapter);
        Release(_device);
        _staging = _context = _adapter = _device = 0;
        Interlocked.Increment(ref _generation);
        _retryAt = Stopwatch.GetTimestamp() + RetryInterval;
        return false;
    }

    private static string RemovedReasonName(int reason) => unchecked((uint)reason) switch
    {
        0x887A0005 => "DEVICE_REMOVED",
        0x887A0006 => "DEVICE_HUNG",
        0x887A0007 => "DEVICE_RESET",
        0x887A0020 => "DRIVER_INTERNAL_ERROR",
        0x887A0001 => "INVALID_CALL",
        0x8007000E => "OUT_OF_MEMORY",
        _ => "unknown reason"
    };

#if DEBUG
    // Debug builds only: FRAMEEXTRACTING_DEBUG_VRAM_LOSS=<seconds> acts as if the graphics driver reset that many
    // seconds after the first fragment goes to VRAM, to check how the app reports it.
    private static readonly long DebugLossDelay =
        long.TryParse(Environment.GetEnvironmentVariable("FRAMEEXTRACTING_DEBUG_VRAM_LOSS"), out var seconds)
            ? seconds * Stopwatch.Frequency : 0;
    private static long _debugLossAt;

    private static bool DebugDeviceLoss()
    {
        if (DebugLossDelay <= 0 || _device == 0)
        {
            return false;
        }

        var now = Stopwatch.GetTimestamp();
        if (_debugLossAt == 0)
        {
            _debugLossAt = now + DebugLossDelay;
        }

        if (now < _debugLossAt)
        {
            return false;
        }

        _debugLossAt = long.MaxValue;
        return !DropDevice(unchecked((int)0x887A0007));
    }
#endif

    private static void ReleaseSlab(Slab slab)
    {
        Slabs.Remove(slab);
        Release(slab.Buffer);
        slab.Buffer = 0;
        Flush(); // Direct3D frees a released buffer's memory only once the context is flushed.
    }

    private static void Flush() => ((delegate* unmanaged[Stdcall]<nint, void>)Method(_context, 111))(_context);

    private static void Check(int result)
    {
        if (result < 0)
        {
            if (!CheckDevice())
            {
                throw new LostException();
            }

            Marshal.ThrowExceptionForHR(result);
        }
    }

    private static int Device(int slot, BufferDescription* description, void* initial, nint* buffer) =>
        ((delegate* unmanaged[Stdcall]<nint, BufferDescription*, void*, nint*, int>)Method(_device, slot))(
            _device, description, initial, buffer);

    private static int QueryInterface(nint unknown, Guid* id, nint* result) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(unknown, 0))(unknown, id, result);

    private static void Release(nint unknown)
    {
        if (unknown != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Method(unknown, 2))(unknown);
        }
    }

    private static void* Method(nint unknown, int slot) => (*(void***)unknown)[slot];

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags,
        int* featureLevels, uint featureLevelCount, uint sdkVersion, nint* device, int* featureLevel, nint* context);

    internal sealed class LostException() : InvalidOperationException(LostMessage);

    private struct BufferDescription
    {
        public int ByteWidth;
        public int Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    private readonly struct Box(int offset, int length)
    {
        public readonly int Left = offset, Top = 0, Front = 0, Right = offset + length, Bottom = 1, Back = 1;
    }

    private struct MappedSubresource
    {
        public void* Data;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private struct AdapterDescription
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid;
    }

    private struct MemoryInfo
    {
        public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation;
    }
}
