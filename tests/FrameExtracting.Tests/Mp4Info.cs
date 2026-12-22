using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FrameExtracting.Tests;

// Reads back the sample tables of a clip, independently of the code that wrote them.
internal sealed class Mp4Info
{
    internal sealed record Track(long[] Durations, int[] Sizes, long[] Offsets);

    private readonly byte[] _data;
    public List<Track> Tracks { get; } = [];

    private Mp4Info(byte[] data)
    {
        _data = data;
        var movie = Boxes(0, data.Length).Single(box => box.Type == "moov");
        foreach (var track in Boxes(movie.Start, movie.End).Where(box => box.Type == "trak"))
        {
            var table = Find(track, "mdia", "minf", "stbl");
            var tables = Boxes(table.Start, table.End).ToDictionary(box => box.Type, box => box.Start);
            var durations = Enumerable.Range(0, U32(tables["stts"] + 4)).SelectMany(i =>
                Enumerable.Repeat((long)U32(tables["stts"] + 12 + i * 8), U32(tables["stts"] + 8 + i * 8))).ToArray();
            var sizes = Enumerable.Range(0, U32(tables["stsz"] + 8)).Select(i => U32(tables["stsz"] + 12 + i * 4)).ToArray();
            var chunks = Enumerable.Range(0, U32(tables["co64"] + 4))
                .Select(i => BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(tables["co64"] + 8 + i * 8))).ToArray();
            var runs = Enumerable.Range(0, U32(tables["stsc"] + 4))
                .Select(i => (First: U32(tables["stsc"] + 8 + i * 12), Count: U32(tables["stsc"] + 12 + i * 12))).ToArray();
            var offsets = new List<long>();
            for (var chunk = 0; chunk < chunks.Length; chunk++)
            {
                var offset = chunks[chunk];
                for (var i = runs.Last(run => run.First <= chunk + 1).Count; i > 0; i--)
                {
                    offsets.Add(offset);
                    offset += sizes[offsets.Count - 1];
                }
            }

            if (durations.Length != sizes.Length || offsets.Count != sizes.Length)
            {
                throw new InvalidDataException("The sample tables disagree.");
            }

            Tracks.Add(new Track(durations, sizes, offsets.ToArray()));
        }
    }

    public static Mp4Info Read(string path) => new(File.ReadAllBytes(path));

    public IEnumerable<long> FrameValues(int track) =>
        Tracks[track].Offsets.Select(offset => BitConverter.ToInt64(_data, (int)offset));

    private int U32(int offset) => BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(offset));

    private (string Type, int Start, int End) Find((string Type, int Start, int End) box, params string[] path) =>
        path.Aggregate(box, (parent, type) => Boxes(parent.Start, parent.End).Single(child => child.Type == type));

    private IEnumerable<(string Type, int Start, int End)> Boxes(int start, int end)
    {
        while (start < end)
        {
            var size = (long)(uint)U32(start);
            var header = 8;
            if (size == 1)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(_data.AsSpan(start + 8));
                header = 16;
            }

            yield return (Encoding.ASCII.GetString(_data, start + 4, 4), start + header, checked((int)(start + size)));
            start = checked((int)(start + size));
        }
    }
}
