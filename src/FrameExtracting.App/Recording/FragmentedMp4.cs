using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FrameExtracting.App.Recording;

internal sealed partial class FragmentedMp4
{
    private const uint NonSyncSample = 0x10000;
    private readonly Dictionary<uint, Track> _tracks = new();
    private readonly uint _videoTrack;
    private readonly int _durationOffset;
    private readonly int _durationSize;
    private readonly uint _movieScale;

    private sealed record Track(uint Scale, bool IsVideo, ReadOnlyMemory<byte> SampleDescription)
    {
        public long End { get; set; }
    }

    internal sealed record Run(int Header, int Box, int SampleOffset, int Count, long Start, uint Scale);
    internal sealed record Fragment(byte[] Header, long Position, Run[] Runs, long End, long? Keyframe, int KeyframeIndex);

    public FragmentedMp4(byte[] initialization)
    {
        var movie = Boxes(initialization, 0, initialization.Length).Single(box => box.Type == "moov");
        var children = Boxes(initialization, movie.Data, movie.End).ToArray();
        var header = children.Single(box => box.Type == "mvhd");
        var wide = initialization[header.Data] == 1;
        var scaleOffset = header.Data + (wide ? 20 : 12);
        _movieScale = Read32(initialization, scaleOffset);
        _durationOffset = scaleOffset + 4;
        _durationSize = wide ? 8 : 4;
        foreach (var track in children.Where(box => box.Type == "trak"))
        {
            var parts = Boxes(initialization, track.Data, track.End).ToArray();
            var trackHeader = parts.Single(box => box.Type == "tkhd");
            var trackId = Read32(initialization, trackHeader.Data + (initialization[trackHeader.Data] == 1 ? 20 : 12));
            var media = parts.Single(box => box.Type == "mdia");
            var mediaParts = Boxes(initialization, media.Data, media.End).ToArray();
            var handler = mediaParts.Single(box => box.Type == "hdlr");
            var mediaHeader = mediaParts.Single(box => box.Type == "mdhd");
            var mediaInformation = mediaParts.Single(box => box.Type == "minf");
            var samples = Boxes(initialization, mediaInformation.Data, mediaInformation.End).Single(box => box.Type == "stbl");
            var description = Boxes(initialization, samples.Data, samples.End).Single(box => box.Type == "stsd");
            var scale = Read32(initialization, mediaHeader.Data + (initialization[mediaHeader.Data] == 1 ? 20 : 12));
            var isVideo = initialization.AsSpan(handler.Data + 8, 4).SequenceEqual("vide"u8);
            if (scale == 0)
            {
                throw new InvalidDataException("The replay track has no timescale.");
            }

            _tracks.Add(trackId, new Track(scale, isVideo,
                initialization.AsMemory(description.Data, description.End - description.Data)));
        }

        _videoTrack = _tracks.Single(pair => pair.Value.IsVideo).Key;
    }

    public bool CanJoin(FragmentedMp4 other) => _tracks.Count == other._tracks.Count &&
        _tracks.All(pair => other._tracks.TryGetValue(pair.Key, out var track) &&
            pair.Value.Scale == track.Scale && pair.Value.IsVideo == track.IsVideo &&
            pair.Value.SampleDescription.Span.SequenceEqual(track.SampleDescription.Span));

    public Fragment ReadFragment(byte[] header, long position)
    {
        var runs = new List<Run>(_tracks.Count);
        long? keyframe = null;
        var keyframeIndex = 0;
        foreach (var trackBox in Boxes(header, 8, header.Length).Where(box => box.Type == "traf"))
        {
            var children = Boxes(header, trackBox.Data, trackBox.End).ToArray();
            var trackHeader = children.Single(box => box.Type == "tfhd");
            var trackId = Read32(header, trackHeader.Data + 4);
            var track = _tracks[trackId];
            if ((Read32(header, trackHeader.Data) & 0x00FFFFFF) != 1 || children.Any(box => box.Type == "tfdt"))
            {
                throw new InvalidDataException("The encoder emitted an unsupported replay fragment layout.");
            }

            var run = children.SingleOrDefault(box => box.Type == "trun");
            if (run == default)
            {
                // The final fragment can contain an empty track whose base offset still needs rebasing.
                runs.Add(new Run(trackHeader.Data, 0, 0, 0, track.End, track.Scale));
                continue;
            }

            var count = checked((int)Read32(header, run.Data + 4));
            var samples = run.Data + 12;
            // Media Foundation writes explicit sample durations, sizes, flags and composition offsets.
            if ((Read32(header, run.Data) & 0x00FFFFFF) != 0xF01 || (run.End - samples) / 16 != count)
            {
                throw new InvalidDataException("The encoder emitted an unsupported replay fragment layout.");
            }

            runs.Add(new Run(trackHeader.Data, run.Offset, samples, count, track.End, track.Scale));
            for (var i = 0; i < count; i++)
            {
                var sample = samples + i * 16;
                if (trackId == _videoTrack && keyframe is null && (Read32(header, sample + 8) & NonSyncSample) == 0)
                {
                    keyframe = ToTicks(track.End, track.Scale);
                    keyframeIndex = i;
                }

                track.End += Read32(header, sample);
            }
        }

        var video = _tracks[_videoTrack];
        return new Fragment(header, position, runs.ToArray(), ToTicks(video.End, video.Scale), keyframe, keyframeIndex);
    }

    public byte[] GetInitialization(byte[] initialization, long duration)
    {
        var result = (byte[])initialization.Clone();
        var units = (ulong)((decimal)duration * _movieScale / TimeSpan.TicksPerSecond);
        if (_durationSize == 8)
        {
            BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(_durationOffset), units);
        }
        else
        {
            Write32(result, _durationOffset, checked((uint)units));
        }

        return result;
    }

    public byte[] GetHeader(Fragment fragment, long outputPosition, uint sequence, bool first)
    {
        var header = (byte[])fragment.Header.Clone();
        var sequenceBox = Boxes(header, 8, header.Length).Single(box => box.Type == "mfhd");
        Write32(header, sequenceBox.Data + 4, sequence);
        foreach (var run in fragment.Runs)
        {
            var oldBase = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(run.Header + 8));
            var newBase = checked((ulong)(outputPosition + (long)oldBase - fragment.Position));
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(run.Header + 8), newBase);

            if (first && run.Count > 0)
            {
                TrimRun(header, run, FindClipStart(fragment, run));
            }
        }

        return header;
    }

    public uint GetScale(uint trackId) => _tracks[trackId].Scale;

    // For each run of a header written by GetHeader: its track, its length in track units, and where its last
    // sample's duration is, so the track can be stretched to meet the next piece of a joined clip.
    public IEnumerable<(uint TrackId, long Units, int LastDuration)> GetRunTimes(byte[] header, Fragment fragment)
    {
        foreach (var run in fragment.Runs)
        {
            var count = run.Count == 0 ? 0 : (int)Read32(header, run.Box + 12);
            if (count == 0)
            {
                continue;
            }

            long units = 0;
            for (var i = 0; i < count; i++)
            {
                units += Read32(header, run.SampleOffset + i * 16);
            }

            yield return (Read32(header, run.Header + 4), units, run.SampleOffset + (count - 1) * 16);
        }
    }

    private int FindClipStart(Fragment fragment, Run run) =>
        Read32(fragment.Header, run.Header + 4) == _videoTrack
            ? fragment.KeyframeIndex
            : FindAudioStart(fragment.Header, run, fragment.Keyframe!.Value);

    private static int FindAudioStart(byte[] header, Run run, long start)
    {
        var time = run.Start;
        var skip = 0;
        while (skip < run.Count)
        {
            time += Read32(header, run.SampleOffset + skip * 16);
            if (ToTicks(time, run.Scale) > start)
            {
                break;
            }
            skip++;
        }
        return skip;
    }

    private static void TrimRun(byte[] header, Run run, int skip)
    {
        if (skip == 0)
        {
            return;
        }

        var skippedBytes = 0u;
        for (var i = 0; i < skip; i++)
        {
            skippedBytes += Read32(header, run.SampleOffset + i * 16 + 4);
        }

        var remaining = run.Count - skip;
        var trimSize = skip * 16;
        var newEnd = run.SampleOffset + remaining * 16;
        header.AsSpan(run.SampleOffset + trimSize, remaining * 16).CopyTo(header.AsSpan(run.SampleOffset));

        // Keep the original fragment size so the offsets into mdat remain valid.
        header.AsSpan(newEnd, trimSize).Clear();
        Write32(header, newEnd, (uint)trimSize);
        "free"u8.CopyTo(header.AsSpan(newEnd + 4));
        Write32(header, run.Box, (uint)(newEnd - run.Box));
        Write32(header, run.Box + 12, (uint)remaining);
        Write32(header, run.Box + 16, Read32(header, run.Box + 16) + skippedBytes);
    }

    private static long ToTicks(long units, uint scale) => (long)((decimal)units * TimeSpan.TicksPerSecond / scale);

    private static uint Read32(byte[] data, int start) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(start));
    private static void Write32(byte[] data, int start, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(start), value);

    private readonly record struct Box(int Offset, int End, string Type)
    {
        public int Data => Offset + 8;
    }

    private static IEnumerable<Box> Boxes(byte[] data, int start, int end)
    {
        for (var offset = start; offset < end;)
        {
            if (end - offset < 8)
            {
                throw new InvalidDataException("The replay box is incomplete.");
            }

            var size = Read32(data, offset);
            if (size < 8 || size > end - offset)
            {
                throw new InvalidDataException("The replay box size is invalid.");
            }

            var next = offset + (int)size;
            yield return new Box(offset, next, System.Text.Encoding.ASCII.GetString(data, offset + 4, 4));
            offset = next;
        }
    }
}
