using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FrameExtracting.App.Recording;

internal sealed partial class FragmentedMp4
{
    // Regular MP4 tables keep AV1 keyframes explicit for Windows playback.
    // HEVC uses the same tables with length-prefixed NAL units.
    internal sealed class FlatClip
    {
        private readonly FragmentedMp4 _source;
        private readonly Stream _output;
        private readonly byte[] _initialization;
        private readonly Dictionary<uint, SampleTable> _tables;
        private readonly bool _hevc;

        private readonly record struct Sample(uint Duration, uint Size, uint CompositionOffset);
        private readonly record struct Chunk(ulong Offset, uint Count);

        private sealed class SampleTable
        {
            public readonly List<Sample> Samples = [];
            public readonly List<Chunk> Chunks = [];
            public readonly List<uint> Keyframes = [];
            public ulong Duration { get; set; }
        }

        public FlatClip(FragmentedMp4 source, Stream output, byte[] initialization, VideoCodec codec)
        {
            _source = source;
            _output = output;
            _initialization = initialization;
            _hevc = codec == VideoCodec.Hevc;
            _tables = source._tracks.Keys.ToDictionary(id => id, _ => new SampleTable());
            CopyBox(Boxes(initialization, 0, initialization.Length).Single(box => box.Type == "ftyp"));
        }

        public void WritePayload(Fragment fragment, long payloadPosition, ReadOnlySpan<byte> payload, bool first)
        {
            var box = _output.Position;
            _output.Write("\0\0\0\0mdat"u8);
            var header = fragment.Header;
            foreach (var run in fragment.Runs)
            {
                if (run.Count == 0)
                {
                    continue;
                }

                var skip = first ? _source.FindClipStart(fragment, run) : 0;
                if (skip == run.Count)
                {
                    continue;
                }

                var trackId = Read32(header, run.Header + 4);
                var table = _tables[trackId];
                var baseOffset = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(run.Header + 8));
                var dataOffset = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(run.Box + 16));
                var offset = checked((int)((long)baseOffset + dataOffset - payloadPosition));
                for (var i = 0; i < skip; i++)
                {
                    offset += checked((int)Read32(header, run.SampleOffset + i * 16 + 4));
                }

                if (offset < 8 || offset > payload.Length)
                {
                    throw new InvalidDataException("The replay contains an invalid media offset.");
                }

                var firstByte = offset;
                var video = trackId == _source._videoTrack;
                var convert = video && _hevc;
                table.Chunks.Add(new Chunk((ulong)_output.Position, (uint)(run.Count - skip)));
                for (var i = skip; i < run.Count; i++)
                {
                    var pos = run.SampleOffset + i * 16;
                    var length = checked((int)Read32(header, pos + 4));
                    if (length > payload.Length - offset)
                    {
                        throw new InvalidDataException("The replay contains an incomplete media sample.");
                    }

                    var size = convert ? WriteHevcSample(payload.Slice(offset, length)) : (uint)length;
                    offset += length;
                    var sample = new Sample(Read32(header, pos), size, Read32(header, pos + 12));
                    table.Samples.Add(sample);
                    table.Duration += sample.Duration;
                    if (video && (Read32(header, pos + 8) & NonSyncSample) == 0)
                    {
                        table.Keyframes.Add((uint)table.Samples.Count);
                    }
                }

                if (!convert)
                {
                    _output.Write(payload[firstByte..offset]);
                }
            }

            PatchNumber(box, checked((uint)(_output.Position - box)));
        }

        private uint WriteHevcSample(ReadOnlySpan<byte> sample)
        {
            var marker = "\0\0\x01"u8;
            var first = sample.IndexOf(marker);
            if (first < 0 || sample[..first].ContainsAnyExcept((byte)0))
            {
                throw new InvalidDataException("The HEVC encoder did not emit Annex B video.");
            }

            var start = _output.Position;
            sample = sample[(first + marker.Length)..];
            while (true)
            {
                var next = sample.IndexOf(marker);
                var unit = (next < 0 ? sample : sample[..next]).TrimEnd((byte)0);
                if (unit.Length < 2)
                {
                    throw new InvalidDataException("The replay contains an incomplete HEVC NAL unit.");
                }

                // hvc1 keeps the VPS, SPS, and PPS in the sample description.
                if (((unit[0] >> 1) & 0x3f) is not (32 or 33 or 34))
                {
                    WriteNumber((uint)unit.Length);
                    _output.Write(unit);
                }

                if (next < 0)
                {
                    break;
                }

                sample = sample[(next + marker.Length)..];
            }

            return checked((uint)(_output.Position - start));
        }

        // Joined pieces each end their audio and video at slightly different times. Holding the last video frame or
        // leaving a gap after the last audio frame keeps the next piece's audio in step with its video.
        public void AlignTracks()
        {
            var ends = _tables.Where(pair => pair.Value.Samples.Count > 0).ToDictionary(pair => pair.Key,
                pair => (long)((decimal)pair.Value.Duration * TimeSpan.TicksPerSecond / _source._tracks[pair.Key].Scale));
            if (ends.Count < 2)
            {
                return;
            }

            var end = ends.Values.Max();
            foreach (var (trackId, ticks) in ends)
            {
                var table = _tables[trackId];
                var units = (ulong)((decimal)(end - ticks) * _source._tracks[trackId].Scale / TimeSpan.TicksPerSecond);
                if (units > 0)
                {
                    var last = table.Samples[^1];
                    table.Samples[^1] = last with { Duration = checked(last.Duration + (uint)units) };
                    table.Duration += units;
                }
            }
        }

        public void Finish()
        {
            var movie = Boxes(_initialization, 0, _initialization.Length).Single(box => box.Type == "moov");
            var duration = _tables.Keys.Max(GetMovieDuration);
            WriteBox("moov", () =>
            {
                foreach (var box in Boxes(_initialization, movie.Data, movie.End))
                {
                    switch (box.Type)
                    {
                        case "trak":
                            WriteTrack(box);
                            break;
                        case "mvhd":
                            WriteDuration(box, 16, 24, duration);
                            break;
                        case "mvex":
                            break;
                        default:
                            CopyBox(box);
                            break;
                    }
                }
            });
        }

        private ulong GetMovieDuration(uint trackId) =>
            (ulong)((decimal)_tables[trackId].Duration * _source._movieScale / _source._tracks[trackId].Scale);

        private void WriteTrack(Box track)
        {
            var boxes = Boxes(_initialization, track.Data, track.End).ToArray();
            var header = boxes.Single(box => box.Type == "tkhd");
            var id = Read32(_initialization, header.Data + (_initialization[header.Data] == 1 ? 20 : 12));
            WriteTrackBoxes(track, id);
        }

        private void WriteTrackBoxes(Box parent, uint trackId) =>
            WriteBox(parent.Type, () =>
            {
                foreach (var box in Boxes(_initialization, parent.Data, parent.End))
                {
                    switch (box.Type)
                    {
                        case "tkhd":
                            WriteDuration(box, 20, 28, GetMovieDuration(trackId));
                            break;
                        case "mdhd":
                            WriteDuration(box, 16, 24, _tables[trackId].Duration);
                            break;
                        case "mdia":
                        case "minf":
                            WriteTrackBoxes(box, trackId);
                            break;
                        case "stbl":
                            WriteSampleTable(box, _tables[trackId], trackId == _source._videoTrack);
                            break;
                        default:
                            CopyBox(box);
                            break;
                    }
                }
            });

        private void WriteSampleTable(Box original, SampleTable table, bool video) => WriteBox("stbl", () =>
        {
            CopyBox(Boxes(_initialization, original.Data, original.End).Single(box => box.Type == "stsd"));
            WriteSampleRuns("stts", 0, table.Samples, sample => sample.Duration);
            if (table.Samples.Any(sample => sample.CompositionOffset != 0))
            {
                WriteSampleRuns("ctts", 0x01000000, table.Samples, sample => sample.CompositionOffset);
            }

            WriteBox("stsc", () =>
            {
                WriteNumber(0u);
                var countOffset = _output.Position;
                WriteNumber(0u);
                uint entries = 0;
                uint previous = 0;
                for (var i = 0; i < table.Chunks.Count; i++)
                {
                    var count = table.Chunks[i].Count;
                    if (count != previous)
                    {
                        WriteNumber((uint)i + 1);
                        WriteNumber(count);
                        WriteNumber(1u);
                        previous = count;
                        entries++;
                    }
                }

                PatchNumber(countOffset, entries);
            });
            WriteBox("stsz", () =>
            {
                WriteNumber(0u);
                WriteNumber(0u);
                WriteNumber((uint)table.Samples.Count);
                foreach (var sample in table.Samples)
                {
                    WriteNumber(sample.Size);
                }
            });
            WriteBox("co64", () =>
            {
                WriteNumber(0u);
                WriteNumber((uint)table.Chunks.Count);
                foreach (var chunk in table.Chunks)
                {
                    WriteNumber(chunk.Offset);
                }
            });
            if (video)
            {
                WriteBox("stss", () =>
                {
                    WriteNumber(0u);
                    WriteNumber((uint)table.Keyframes.Count);
                    foreach (var frame in table.Keyframes)
                    {
                        WriteNumber(frame);
                    }
                });
            }
        });

        private void WriteSampleRuns(string type, uint flags, List<Sample> samples, Func<Sample, uint> value) =>
            WriteBox(type, () =>
            {
                WriteNumber(flags);
                var countOffset = _output.Position;
                WriteNumber(0u);
                uint runs = 0;
                for (var first = 0; first < samples.Count;)
                {
                    var number = value(samples[first]);
                    var end = first + 1;
                    while (end < samples.Count && value(samples[end]) == number)
                    {
                        end++;
                    }

                    WriteNumber((uint)(end - first));
                    WriteNumber(number);
                    first = end;
                    runs++;
                }

                PatchNumber(countOffset, runs);
            });

        private void WriteDuration(Box box, int narrowOffset, int wideOffset, ulong duration)
        {
            var wide = _initialization[box.Data] == 1;
            var field = box.Data + (wide ? wideOffset : narrowOffset);
            _output.Write(_initialization.AsSpan(box.Offset, field - box.Offset));
            if (wide)
            {
                WriteNumber(duration);
            }
            else
            {
                WriteNumber(checked((uint)duration));
            }

            var next = field + (wide ? 8 : 4);
            _output.Write(_initialization.AsSpan(next, box.End - next));
        }

        private void CopyBox(Box box) => _output.Write(_initialization.AsSpan(box.Offset, box.End - box.Offset));

        private void WriteBox(string type, Action contents)
        {
            var start = _output.Position;
            WriteNumber(0u);
            Span<byte> name = stackalloc byte[4];
            System.Text.Encoding.ASCII.GetBytes(type, name);
            _output.Write(name);
            contents();
            PatchNumber(start, checked((uint)(_output.Position - start)));
        }

        private void PatchNumber(long offset, uint value)
        {
            var end = _output.Position;
            _output.Position = offset;
            WriteNumber(value);
            _output.Position = end;
        }

        private void WriteNumber(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            _output.Write(bytes);
        }

        private void WriteNumber(ulong value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
            _output.Write(bytes);
        }
    }
}
