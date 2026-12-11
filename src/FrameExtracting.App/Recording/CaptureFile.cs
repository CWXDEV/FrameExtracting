using System;
using System.Buffers.Binary;
using System.IO;

namespace FrameExtracting.App.Recording;

internal static class CaptureFile
{
    public static string TemporaryPath(string folder) => Path.Combine(folder, $"{Guid.NewGuid():N}.partial");

    public static string CreateReplayFolder(string folder, DateTime timestamp)
    {
        Directory.CreateDirectory(folder);
        var reservation = Directory.CreateDirectory(TemporaryPath(folder)).FullName;
        var name = FormattableString.Invariant($"replays - {timestamp:yyyy-MM-dd HH-mm-ss.fff}");
        try
        {
            for (var copy = 1; ; copy++)
            {
                var destination = Path.Combine(folder, WithCopySuffix(name, copy));
                try
                {
                    Directory.Move(reservation, destination);
                    return destination;
                }
                catch (IOException) when (Path.Exists(destination))
                {
                    // Another replay save already uses this timestamp.
                }
            }
        }
        catch
        {
            RemoveEmptyFolder(reservation);
            throw;
        }
    }

    public static void RemoveEmptyFolder(string folder)
    {
        try { Directory.Delete(folder); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static string Complete(string partial, string folder, string program, DateTime timestamp)
    {
        var length = FormatLength(partial);
        var name = FormattableString.Invariant($"{program} - {timestamp:yyyy-MM-dd} - {timestamp:HH-mm-ss.fff} - {length}");
        for (var copy = 1; ; copy++)
        {
            var destination = Path.Combine(folder, WithCopySuffix(name, copy) + ".mp4");
            try
            {
                File.Move(partial, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another clip already has this name.
            }
        }
    }

    public static string CompleteNumberedClip(string partial, string folder, string program, int order)
    {
        var length = FormatLength(partial);
        var destination = Path.Combine(folder, FormattableString.Invariant($"{order}-{program}-{length}.mp4"));
        File.Move(partial, destination);
        return destination;
    }

    private static string WithCopySuffix(string name, int copy) =>
        copy == 1 ? name : FormattableString.Invariant($"{name} ({copy})");

    private static string FormatLength(string path)
    {
        var seconds = (long)Math.Round(ReadDuration(path), MidpointRounding.AwayFromZero);
        return FormattableString.Invariant($"{seconds / 3600:00}h{seconds / 60 % 60:00}m{seconds % 60:00}s");
    }

    private static double ReadDuration(string path)
    {
        using var file = File.OpenRead(path);
        var movieEnd = FindBox(file, file.Length, "moov"u8);
        var headerEnd = FindBox(file, movieEnd, "mvhd"u8);
        var version = file.ReadByte();
        if (version is not (0 or 1) || headerEnd - file.Position < (version == 1 ? 31 : 19))
        {
            throw new InvalidDataException("The video has an invalid MP4 movie header.");
        }

        file.Position += version == 1 ? 19 : 11;
        Span<byte> fields = stackalloc byte[12];
        file.ReadExactly(fields[..(version == 1 ? 12 : 8)]);
        var timescale = BinaryPrimitives.ReadUInt32BigEndian(fields);
        if (timescale == 0)
        {
            throw new InvalidDataException("The video has no MP4 timescale.");
        }

        var duration = version == 1 ? BinaryPrimitives.ReadUInt64BigEndian(fields[4..])
            : BinaryPrimitives.ReadUInt32BigEndian(fields[4..]);
        return (double)duration / timescale;
    }

    private static long FindBox(Stream file, long end, ReadOnlySpan<byte> type)
    {
        Span<byte> header = stackalloc byte[8];
        Span<byte> extendedSize = stackalloc byte[8];
        while (end - file.Position >= header.Length)
        {
            var start = file.Position;
            file.ReadExactly(header);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 1 && end - file.Position >= extendedSize.Length)
            {
                file.ReadExactly(extendedSize);
                size = BinaryPrimitives.ReadUInt64BigEndian(extendedSize);
            }
            else if (size == 0)
            {
                size = (ulong)(end - start);
            }

            if (size < (ulong)(file.Position - start) || size > (ulong)(end - start))
            {
                break;
            }

            var boxEnd = start + (long)size;
            if (header[4..].SequenceEqual(type))
            {
                return boxEnd;
            }

            file.Position = boxEnd;
        }

        throw new InvalidDataException("The video is missing MP4 duration metadata.");
    }
}
