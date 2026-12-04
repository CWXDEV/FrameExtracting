using System;
using System.Buffers.Binary;
using System.IO;

namespace FrameExtracting.App.Recording;

// The native muxer writes whole boxes in chunks and seeks back to patch the movie header at shutdown.
internal sealed class FragmentCaptureStream(Action<byte[], long> publish, Action<Exception> fail) : Stream
{
    private const int MaximumBoxSize = 16 * 1024 * 1024;
    private readonly byte[] _header = new byte[8];
    private byte[]? _box;
    private int _used;
    private long _position;
    private long _length;
    private bool _failed;
    private volatile bool _discardWrites;

    public bool IsDiscarding => _discardWrites;
    public void DiscardWrites() => _discardWrites = true;
    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position { get => _position; set => _position = value; }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var start = _position;
        _position += count;
        if (_failed || start < _length)
        {
            return;
        }

        _length = _position;
        if (_discardWrites)
        {
            return;
        }

        try
        {
            var input = buffer.AsSpan(offset, count);
            while (!input.IsEmpty)
            {
                var target = _box ?? _header;
                var take = Math.Min(target.Length - _used, input.Length);
                input[..take].CopyTo(target.AsSpan(_used));
                _used += take;
                input = input[take..];
                if (_used != target.Length)
                {
                    continue;
                }

                if (_box is null)
                {
                    var size = BinaryPrimitives.ReadUInt32BigEndian(_header);
                    if (size < 8 || size > MaximumBoxSize)
                    {
                        throw new InvalidDataException("The encoder emitted an invalid or oversized replay box.");
                    }

                    _box = GC.AllocateUninitializedArray<byte>((int)size);
                    _header.CopyTo(_box, 0);
                }

                if (_used == _box.Length)
                {
                    publish(_box, _position - input.Length - _box.Length);
                    _used = 0;
                    _box = null;
                }
            }
        }
        catch (Exception error)
        {
            _failed = true;
            fail(error);
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _position = offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => _position,
            SeekOrigin.End => _length,
            _ => 0
        });
        return _position;
    }

    public override void SetLength(long value) => _length = value;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
