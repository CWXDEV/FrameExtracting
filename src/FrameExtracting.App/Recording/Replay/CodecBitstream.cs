using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FrameExtracting.App.Recording.Replay;

// Turns what hardware encoders emit into what MP4 stores: length-prefixed units without the parameter sets, which go
// into the codec configuration instead.
internal sealed class CodecBitstream(VideoCodec codec)
{
    private readonly ArrayBufferWriter<byte> _output = new(256 * 1024);
    private readonly SortedDictionary<int, byte[]> _parameterSets = [];
    private byte[]? _config;

    // The content of avcC, hvcC or av1C, once the encoder has sent its parameter sets.
    public byte[]? Config => _config;

    // Whether the last converted frame can be decoded on its own.
    public bool IsKeyframe { get; private set; }

    // The result is valid until the next call.
    public ReadOnlySpan<byte> Convert(ReadOnlySpan<byte> frame)
    {
        _output.ResetWrittenCount();
        IsKeyframe = false;
        if (codec == VideoCodec.Av1)
        {
            ConvertAv1(frame);
        }
        else
        {
            ConvertUnits(frame);
        }

        return _output.WrittenSpan;
    }

    private void ConvertUnits(ReadOnlySpan<byte> frame)
    {
        var marker = "\0\0\x01"u8;
        var start = frame.IndexOf(marker);
        if (start < 0 || frame[..start].ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException("The video encoder emitted an unsupported stream layout.");
        }

        var changed = false;
        frame = frame[(start + marker.Length)..];
        while (true)
        {
            var next = frame.IndexOf(marker);
            var unit = (next < 0 ? frame : frame[..next]).TrimEnd((byte)0);
            if (unit.Length > 0)
            {
                var type = codec == VideoCodec.H264 ? unit[0] & 0x1F : unit[0] >> 1 & 0x3F;
                if (codec == VideoCodec.H264 ? type is 7 or 8 : type is 32 or 33 or 34)
                {
                    if (!_parameterSets.TryGetValue(type, out var known) || !unit.SequenceEqual(known))
                    {
                        _parameterSets[type] = unit.ToArray();
                        changed = true;
                    }
                }
                else if (codec == VideoCodec.H264 ? type is not (9 or 12) : type is not (35 or 38))
                {
                    IsKeyframe |= codec == VideoCodec.H264 ? type == 5 : type is >= 16 and <= 21;
                    BinaryPrimitives.WriteInt32BigEndian(_output.GetSpan(4), unit.Length);
                    _output.Advance(4);
                    _output.Write(unit);
                }
            }

            if (next < 0)
            {
                break;
            }

            frame = frame[(next + marker.Length)..];
        }

        if (changed && _parameterSets.Count == (codec == VideoCodec.H264 ? 2 : 3))
        {
            _config = codec == VideoCodec.H264 ? CreateAvcConfig() : CreateHevcConfig();
        }
    }

    private byte[] CreateAvcConfig()
    {
        var sequence = _parameterSets[7];
        var picture = _parameterSets[8];
        var config = new List<byte> { 1, sequence[1], sequence[2], sequence[3], 0xFF, 0xE1 };
        AddUnit(config, sequence);
        config.Add(1);
        AddUnit(config, picture);
        if (sequence[1] is not (66 or 77 or 88))
        {
            config.AddRange([0xFD, 0xF8, 0xF8, 0]); // 4:2:0, 8 bits
        }

        return config.ToArray();
    }

    private byte[] CreateHevcConfig()
    {
        // Profile, tier and level follow the two-byte unit header and one byte of the sequence parameter set.
        var sequence = RemoveEmulation(_parameterSets[33]);
        var config = new List<byte> { 1 };
        config.AddRange(sequence.AsSpan(3, 12));
        var layers = (sequence[2] >> 1 & 7) + 1;
        var nested = sequence[2] & 1;
        // No spatial segmentation, unknown parallelism, 4:2:0, 8 bits, unknown frame rate, 4-byte lengths.
        config.AddRange([0xF0, 0, 0xFC, 0xFD, 0xF8, 0xF8, 0, 0, (byte)(layers << 3 | nested << 2 | 3), 3]);
        foreach (var (type, unit) in _parameterSets)
        {
            config.AddRange([(byte)(0x80 | type), 0, 1]);
            AddUnit(config, unit);
        }

        return config.ToArray();
    }

    private static void AddUnit(List<byte> config, byte[] unit)
    {
        config.AddRange([(byte)(unit.Length >> 8), (byte)unit.Length]);
        config.AddRange(unit);
    }

    private static byte[] RemoveEmulation(byte[] unit) =>
        unit.Where((value, i) => !(value == 3 && i >= 2 && unit[i - 1] == 0 && unit[i - 2] == 0)).ToArray();

    private void ConvertAv1(ReadOnlySpan<byte> frame)
    {
        while (!frame.IsEmpty)
        {
            var type = frame[0] >> 3 & 0xF;
            var header = (frame[0] & 4) != 0 ? 2 : 1;
            var length = frame.Length;
            var payload = header;
            if ((frame[0] & 2) != 0)
            {
                var size = 0;
                for (var shift = 0; ; shift += 7)
                {
                    var next = frame[payload++];
                    size |= (next & 0x7F) << shift;
                    if (next < 0x80)
                    {
                        break;
                    }
                }

                length = payload + size;
            }

            var unit = frame[..length];
            if (type == 1 && (_parameterSets.GetValueOrDefault(1) is not { } known || !unit.SequenceEqual(known)))
            {
                _parameterSets[1] = unit.ToArray();
                _config = CreateAv1Config(unit, unit[payload..]);
            }

            IsKeyframe |= type == 1; // a sequence header starts every keyframe
            if (type is not (2 or 15)) // temporal delimiters and padding do not belong in MP4
            {
                _output.Write(unit);
            }

            frame = frame[length..];
        }
    }

    private static byte[] CreateAv1Config(ReadOnlySpan<byte> unit, ReadOnlySpan<byte> sequence)
    {
        var bits = new BitReader(sequence.ToArray());
        var profile = bits.Read(3);
        bits.Read(1);
        int level, tier = 0;
        if (bits.Read(1) == 1)
        {
            level = bits.Read(5);
        }
        else
        {
            int decoderModel;
            if (bits.Read(1) == 1)
            {
                bits.Read(32);
                bits.Read(32);
                if (bits.Read(1) == 1)
                {
                    bits.SkipVariable();
                }

                decoderModel = bits.Read(1);
                if (decoderModel == 1)
                {
                    bits.Read(5);
                    bits.Read(32);
                    bits.Read(10);
                }
            }

            bits.Read(1); // initial display delay
            bits.Read(5); // operating points: the first one is the whole stream
            bits.Read(12);
            level = bits.Read(5);
            tier = level > 7 ? bits.Read(1) : 0;
        }

        // 8 bits, 4:2:0, unknown chroma position, no initial presentation delay.
        return [0x81, (byte)(profile << 5 | level), (byte)(tier << 7 | 0x0C), 0, .. unit];
    }

    private sealed class BitReader(byte[] data)
    {
        private int _position;

        public int Read(int count)
        {
            var value = 0;
            while (count-- > 0)
            {
                value = value << 1 | data[_position >> 3] >> (7 - (_position & 7)) & 1;
                _position++;
            }

            return value;
        }

        public void SkipVariable()
        {
            var zeros = 0;
            while (Read(1) == 0)
            {
                zeros++;
            }

            Read(zeros);
        }
    }
}
