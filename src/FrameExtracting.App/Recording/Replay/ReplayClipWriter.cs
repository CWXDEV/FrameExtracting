using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FrameExtracting.App.Recording.Replay;

// Writes one clip as a regular MP4 whose video lasts exactly from the clip's start to its end.
//
// A clip can only be decoded from a keyframe, which is usually a little older than the requested start. The frames in
// between are kept, but each is shown for a single tick (1/90000 s), so every player starts at the right picture.
// An edit list would be the textbook way, but several players ignore those.
internal static class ReplayClipWriter
{
    private const uint VideoScale = 90000;

    private sealed record Chunk(long Offset, int Samples);

    private sealed class Track(uint id, uint scale)
    {
        public uint Id { get; } = id;
        public uint Scale { get; } = scale;
        public VideoFormat? Video { get; init; }
        public List<int> Sizes { get; } = [];
        public List<uint> Durations { get; } = [];
        public List<int> Keyframes { get; } = [];
        public List<Chunk> Chunks { get; } = [];
        public long Duration => Durations.Sum(duration => (long)duration);
        public uint MovieDuration => checked((uint)((Int128)Duration * VideoScale / Scale));
    }

    public static void Write(Stream output, ReplayClip clip, object gate)
    {
        var video = new Track(1, VideoScale) { Video = clip.Format };
        AddVideoTimes(video, clip);
        var tracks = new List<Track> { video };
        foreach (var packets in clip.Audio)
        {
            var track = new Track((uint)tracks.Count + 1, ReplayAudio.SampleRate);
            AddAudioTimes(track, packets, clip);
            tracks.Add(track);
        }

        // Interleave: each group's video, then the sound that plays with it.
        var position = 0L;
        var nextAudio = new int[clip.Audio.Length];
        var plan = new List<(int Group, int[] AudioEnds)>();
        var frame = 0;
        for (var group = 0; group < clip.Groups.Count; group++)
        {
            var count = 0;
            var chunk = position;
            while (frame < clip.Frames.Count && clip.Frames[frame].Group == group)
            {
                position += clip.Frames[frame++].Sample.Size;
                count++;
            }

            video.Chunks.Add(new Chunk(chunk, count));
            var until = group + 1 < clip.Groups.Count ? clip.Groups[group + 1].Start : long.MaxValue;
            for (var i = 0; i < clip.Audio.Length; i++)
            {
                var packets = clip.Audio[i];
                var first = nextAudio[i];
                chunk = position;
                while (nextAudio[i] < packets.Count && packets[nextAudio[i]].Time < until)
                {
                    position += packets[nextAudio[i]++].Data.Length;
                }

                if (nextAudio[i] > first)
                {
                    tracks[i + 1].Chunks.Add(new Chunk(chunk, nextAudio[i] - first));
                }
            }

            plan.Add((group, (int[])nextAudio.Clone()));
        }

        // The index comes first, so a clip can start playing while it is still downloading. Its size does not
        // depend on the offsets inside it.
        var header = FileType();
        var mediaStart = header.Length + Movie(tracks, 0).Length + 16;
        output.Write(header);
        output.Write(Movie(tracks, mediaStart));
        Span<byte> media = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(media, 1);
        "mdat"u8.CopyTo(media[4..]);
        BinaryPrimitives.WriteInt64BigEndian(media[8..], position + 16);
        output.Write(media);

        var written = new int[clip.Audio.Length];
        foreach (var (group, audioEnds) in plan)
        {
            var last = clip.Frames.Last(item => item.Group == group).Sample;
            output.Write(clip.Groups[group].Read(gate, last), 0, last.Offset + last.Size);
            for (var i = 0; i < written.Length; i++)
            {
                for (; written[i] < audioEnds[i]; written[i]++)
                {
                    output.Write(clip.Audio[i][written[i]].Data);
                }
            }
        }
    }

    private static void AddVideoTimes(Track track, ReplayClip clip)
    {
        var total = ToUnits(clip.End - clip.Start, VideoScale);
        var previous = 0L;
        for (var i = 0; i < clip.Frames.Count; i++)
        {
            var next = i + 1 == clip.Frames.Count ? total
                : i < clip.Preroll ? i + 1
                : ToUnits(clip.Frames[i + 1].Sample.Time - clip.Start, VideoScale);
            next = Math.Max(next, previous + 1);
            track.Sizes.Add(clip.Frames[i].Sample.Size);
            track.Durations.Add(checked((uint)(next - previous)));
            previous = next;
            if (i == 0 || clip.Frames[i].Group != clip.Frames[i - 1].Group)
            {
                track.Keyframes.Add(i + 1);
            }
        }
    }

    private static void AddAudioTimes(Track track, IReadOnlyList<AudioPacket> packets, ReplayClip clip)
    {
        var end = ToUnits(clip.End - clip.Start, ReplayAudio.SampleRate);
        var position = 0L;
        for (var i = 0; i < packets.Count; i++)
        {
            var next = position + ReplayAudio.FrameSamples;
            if (i + 1 == packets.Count)
            {
                // The sound never makes the clip longer than its picture.
                next = Math.Max(position + 1, Math.Min(next, end));
            }
            else
            {
                // Stay on the capture clock across any hole, but do not follow rounding.
                var expected = ToUnits(packets[i + 1].Time - packets[0].Time, ReplayAudio.SampleRate);
                if (Math.Abs(expected - next) > 2)
                {
                    next = Math.Max(position + 1, expected);
                }
            }

            track.Sizes.Add(packets[i].Data.Length);
            track.Durations.Add(checked((uint)(next - position)));
            position = next;
        }
    }

    private static long ToUnits(long ticks, uint scale) =>
        (long)(((Int128)ticks * scale + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond);

    private static byte[] FileType()
    {
        var box = new BoxWriter();
        box.Box("ftyp", () =>
        {
            box.Text("isom");
            box.U32(0x200);
            box.Text("isomiso2mp41");
        });
        return box.ToArray();
    }

    private static byte[] Movie(List<Track> tracks, long mediaStart)
    {
        var box = new BoxWriter();
        var created = (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2082844800);
        box.Box("moov", () =>
        {
            box.Box("mvhd", () =>
            {
                box.U32(0);
                box.U32(created);
                box.U32(created);
                box.U32(VideoScale);
                box.U32(tracks.Max(track => track.MovieDuration));
                box.U32(0x00010000);
                box.U16(0x0100);
                box.Zeros(10);
                Matrix(box);
                box.Zeros(24);
                box.U32((uint)tracks.Count + 1);
            });
            foreach (var track in tracks)
            {
                WriteTrack(box, track, mediaStart, created);
            }
        });
        return box.ToArray();
    }

    private static void WriteTrack(BoxWriter box, Track track, long mediaStart, uint created) => box.Box("trak", () =>
    {
        var video = track.Video;
        box.Box("tkhd", () =>
        {
            // Every track is enabled; a second audio track is an alternative to the first.
            box.U32(track.Id <= 2 ? 7u : 6u);
            box.U32(created);
            box.U32(created);
            box.U32(track.Id);
            box.U32(0);
            box.U32(track.MovieDuration);
            box.Zeros(8);
            box.U16(0);
            box.U16(video is null ? 1 : 0);
            box.U16(video is null ? 0x0100 : 0);
            box.U16(0);
            Matrix(box);
            box.U32((uint)(video?.Width ?? 0) << 16);
            box.U32((uint)(video?.Height ?? 0) << 16);
        });
        box.Box("mdia", () =>
        {
            box.Box("mdhd", () =>
            {
                box.U32(0);
                box.U32(created);
                box.U32(created);
                box.U32(track.Scale);
                box.U32(checked((uint)track.Duration));
                box.U16(0x55C4); // undetermined language
                box.U16(0);
            });
            box.Box("hdlr", () =>
            {
                box.U32(0);
                box.U32(0);
                box.Text(video is null ? "soun" : "vide");
                box.Zeros(12);
                box.Text(video is null ? track.Id == 2 ? "Sound\0" : "Microphone\0" : "Video\0");
            });
            box.Box("minf", () =>
            {
                if (video is null)
                {
                    box.Box("smhd", () => box.Zeros(8));
                }
                else
                {
                    box.Box("vmhd", () =>
                    {
                        box.U32(1);
                        box.Zeros(8);
                    });
                }

                box.Box("dinf", () => box.Box("dref", () =>
                {
                    box.U32(0);
                    box.U32(1);
                    box.Box("url ", () => box.U32(1));
                }));
                WriteSampleTable(box, track, mediaStart);
            });
        });
    });

    private static void WriteSampleTable(BoxWriter box, Track track, long mediaStart) => box.Box("stbl", () =>
    {
        box.Box("stsd", () =>
        {
            box.U32(0);
            box.U32(1);
            if (track.Video is { } video)
            {
                WriteVideoEntry(box, video);
            }
            else
            {
                WriteAudioEntry(box);
            }
        });
        box.Box("stts", () => Runs(box, track.Durations, (count, value, _) =>
        {
            box.U32((uint)count);
            box.U32(value);
        }));
        if (track.Video is not null)
        {
            box.Box("stss", () =>
            {
                box.U32(0);
                box.U32((uint)track.Keyframes.Count);
                track.Keyframes.ForEach(keyframe => box.U32((uint)keyframe));
            });
        }

        box.Box("stsc", () => Runs(box, track.Chunks.Select(chunk => (uint)chunk.Samples).ToList(), (_, value, first) =>
        {
            box.U32((uint)first + 1);
            box.U32(value);
            box.U32(1);
        }));
        box.Box("stsz", () =>
        {
            box.U32(0);
            box.U32(0);
            box.U32((uint)track.Sizes.Count);
            track.Sizes.ForEach(size => box.U32((uint)size));
        });
        box.Box("co64", () =>
        {
            box.U32(0);
            box.U32((uint)track.Chunks.Count);
            track.Chunks.ForEach(chunk => box.U64((ulong)(mediaStart + chunk.Offset)));
        });
    });

    private static void Runs(BoxWriter box, List<uint> values, Action<int, uint, int> write)
    {
        var starts = Enumerable.Range(0, values.Count).Where(i => i == 0 || values[i] != values[i - 1]).ToArray();
        box.U32(0);
        box.U32((uint)starts.Length);
        for (var i = 0; i < starts.Length; i++)
        {
            var end = i + 1 < starts.Length ? starts[i + 1] : values.Count;
            write(end - starts[i], values[starts[i]], starts[i]);
        }
    }

    private static void WriteVideoEntry(BoxWriter box, VideoFormat video)
    {
        var (entry, config) = video.Codec switch
        {
            VideoCodec.H264 => ("avc1", "avcC"),
            VideoCodec.Hevc => ("hvc1", "hvcC"),
            _ => ("av01", "av1C")
        };
        box.Box(entry, () =>
        {
            box.Zeros(6);
            box.U16(1);
            box.Zeros(16);
            box.U16(video.Width);
            box.U16(video.Height);
            box.U32(0x00480000);
            box.U32(0x00480000);
            box.U32(0);
            box.U16(1);
            box.Zeros(32);
            box.U16(24);
            box.U16(0xFFFF);
            box.Box(config, () => box.Bytes(video.Config));
            box.Box("colr", () =>
            {
                box.Text("nclx");
                box.U16(1); // BT.709 primaries, transfer and matrix, limited range
                box.U16(1);
                box.U16(1);
                box.U8(0);
            });
        });
    }

    private static void WriteAudioEntry(BoxWriter box) => box.Box("mp4a", () =>
    {
        box.Zeros(6);
        box.U16(1);
        box.Zeros(8);
        box.U16(ReplayAudio.Channels);
        box.U16(16);
        box.U32(0);
        box.U32((uint)ReplayAudio.SampleRate << 16);
        box.Box("esds", () =>
        {
            const uint bitrate = ReplayAudio.BytesPerSecond * 8;
            box.U32(0);
            box.Bytes([0x03, 25, 0, 0, 0]);
            box.Bytes([0x04, 17, 0x40, 0x15, 0, 0, 0]);
            box.U32(bitrate);
            box.U32(bitrate);
            box.Bytes([0x05, 2, 0x11, 0x90]); // AAC LC, 48 kHz, stereo
            box.Bytes([0x06, 1, 2]);
        });
    });

    private static void Matrix(BoxWriter box)
    {
        foreach (var value in (ReadOnlySpan<uint>)[0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000])
        {
            box.U32(value);
        }
    }

    private sealed class BoxWriter
    {
        private readonly MemoryStream _output = new();

        public byte[] ToArray() => _output.ToArray();
        public void Zeros(int count) => _output.Write(new byte[count]);
        public void Bytes(ReadOnlySpan<byte> bytes) => _output.Write(bytes);
        public void Text(string text) => _output.Write(Encoding.ASCII.GetBytes(text));
        public void U8(byte value) => _output.WriteByte(value);

        public void U16(int value)
        {
            U8((byte)(value >> 8));
            U8((byte)value);
        }

        public void U32(uint value)
        {
            U16((int)(value >> 16));
            U16((int)(value & 0xFFFF));
        }

        public void U64(ulong value)
        {
            U32((uint)(value >> 32));
            U32((uint)value);
        }

        public void Box(string type, Action content)
        {
            var start = _output.Position;
            U32(0);
            Text(type);
            content();
            var end = _output.Position;
            _output.Position = start;
            U32(checked((uint)(end - start)));
            _output.Position = end;
        }
    }
}
