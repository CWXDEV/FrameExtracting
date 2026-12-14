using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FrameExtracting.App;

// Short chimes built in memory, so the app needs no sound files.
internal static class NotificationSound
{
    private const int SampleRate = 44100;
    private const uint Async = 0x0001;
    private const uint NoDefault = 0x0002;
    private const uint Memory = 0x0004;

    // PlaySound reads the buffer after it returns, so each chime stays pinned for the app's lifetime.
    private static readonly Lazy<GCHandle> SavedChime = new(() => Pin(BuildChime(880, 1318.5)));
    private static readonly Lazy<GCHandle> WarningChime = new(() => Pin(BuildChime(659.3, 440)));

    public static void Play(NotificationKind kind)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var chime = kind == NotificationKind.Warning ? WarningChime.Value : SavedChime.Value;
            PlaySound(chime.AddrOfPinnedObject(), 0, Memory | Async | NoDefault);
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
        }
    }

    private static GCHandle Pin(byte[] wave) => GCHandle.Alloc(wave, GCHandleType.Pinned);

    // Two soft sine notes with a quick fade, written as a 16-bit mono WAV.
    private static byte[] BuildChime(double first, double second)
    {
        const double noteSeconds = 0.11;
        const double tailSeconds = 0.22;
        var noteSamples = (int)(SampleRate * noteSeconds);
        var total = noteSamples + (int)(SampleRate * tailSeconds);
        var samples = new short[total];
        for (var i = 0; i < total; i++)
        {
            var t = (double)i / SampleRate;
            var value = Note(first, t, 0) * (i < noteSamples ? 1 : 0.35) + Note(second, t, noteSeconds);
            samples[i] = (short)Math.Clamp(value * 0.22 * short.MaxValue, short.MinValue, short.MaxValue);
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var dataBytes = samples.Length * sizeof(short);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
        {
            writer.Write(sample);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static double Note(double frequency, double t, double start)
    {
        var local = t - start;
        if (local < 0)
        {
            return 0;
        }

        var attack = Math.Min(1, local / 0.006);
        return Math.Sin(2 * Math.PI * frequency * local) * attack * Math.Exp(-local * 14);
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(nint sound, nint module, uint flags);
}
