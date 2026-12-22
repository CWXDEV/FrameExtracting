using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace FrameExtracting.App.Recording.Replay;

// Encoded footage outside the managed heap. Reads can happen while other groups are added or dropped.
internal interface IReplayBlob : IDisposable
{
    void Read(Span<byte> destination);
}

internal sealed unsafe class MemoryBlob : IReplayBlob
{
    private readonly int _length;
    private void* _data;

    public MemoryBlob(ReadOnlySpan<byte> payload)
    {
        _length = payload.Length;
        _data = NativeMemory.Alloc((nuint)Math.Max(1, payload.Length));
        payload.CopyTo(new Span<byte>(_data, _length));
    }

    public void Read(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_data is null, this);
        new ReadOnlySpan<byte>(_data, _length).CopyTo(destination);
    }

    public void Dispose()
    {
        NativeMemory.Free(_data);
        _data = null;
        GC.SuppressFinalize(this);
    }

    ~MemoryBlob() => NativeMemory.Free(_data);
}

internal sealed class FileBlob : IReplayBlob
{
    private readonly string _path;

    public FileBlob(string path, ReadOnlySpan<byte> payload)
    {
        _path = path;
        try
        {
            File.WriteAllBytes(path, payload);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Read(Span<byte> destination)
    {
        using var file = File.OpenRead(_path);
        file.ReadExactly(destination);
    }

    public void Dispose()
    {
        try { File.Delete(_path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class GpuBlob(GpuReplayCache.Block block) : IReplayBlob
{
    public bool IsLost => block.IsLost;
    public void Read(Span<byte> destination) => GpuReplayCache.Read(block, destination);
    public void Dispose() => GpuReplayCache.Free(block);
}

// A keyframe and the frames that depend on it: the smallest piece of video that can be decoded on its own.
// ReplayRing guards every member with its lock, except reading a sealed payload.
internal sealed class ReplayGroup(VideoFormat format)
{
    private ArrayBufferWriter<byte>? _pending = new(256 * 1024);
    private IReplayBlob? _blob;
    private int _length;
    private int _users = 1;

    public VideoFormat Format { get; } = format;
    public List<VideoSample> Samples { get; } = [];
    public long Start => Samples[0].Time;
    public long LastTime => Samples[^1].Time;
    public bool IsSealed { get; private set; }
    public bool IsStored => _blob is not null;
    public bool IsDropped => _users == 0;
    public bool IsLost => _blob is GpuBlob { IsLost: true };
    public ReadOnlyMemory<byte> Pending => _pending!.WrittenMemory;

    public void Add(long time, ReadOnlySpan<byte> data)
    {
        Samples.Add(new VideoSample(time, _length, data.Length));
        _pending!.Write(data);
        _length += data.Length;
    }

    public void Seal() => IsSealed = true;

    public void SetBlob(IReplayBlob blob)
    {
        _blob = blob;
        _pending = null;
    }

    public void Hold() => _users++;

    // Frees the footage once neither the ring nor a save uses it.
    public void Release()
    {
        if (--_users == 0)
        {
            _blob?.Dispose();
            _pending = null;
        }
    }

    // The payload up to the end of `last`. Only valid while held.
    public byte[] Read(object gate, VideoSample last)
    {
        var length = last.Offset + last.Size;
        IReplayBlob? blob;
        lock (gate)
        {
            blob = _blob;
            if (blob is null)
            {
                return _pending!.WrittenSpan[..length].ToArray();
            }
        }

        var data = GC.AllocateUninitializedArray<byte>(_length);
        blob.Read(data);
        return data;
    }
}
