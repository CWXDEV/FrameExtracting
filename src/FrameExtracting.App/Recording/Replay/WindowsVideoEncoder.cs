using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Variant;

namespace FrameExtracting.App.Recording.Replay;

internal sealed record VideoSettings(VideoCodec Codec, int Width, int Height, int FramesPerSecond, int BitsPerSecond);

// One hardware encoder session. Frames go in on the capture thread; encoded frames come out on the encoder's own
// thread. When the encoder falls behind, frames are refused instead of piling up until it runs out of buffers.
internal sealed unsafe class WindowsVideoEncoder : IDisposable
{
    public delegate void FrameHandler(VideoFormat format, long time, bool keyframe, ReadOnlySpan<byte> data);

    private const int Surfaces = 12;
    private const int MaximumPending = Surfaces - 3;
    private const uint NeedInput = 601, HaveOutput = 602;
    private static readonly Guid RateControlMode = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    private static readonly Guid MeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");
    private static readonly Guid GroupSize = new("95F31B26-95A4-41AA-9303-246A7FC6EEF1");
    private static readonly Guid QualityVersusSpeed = new("98332DF8-03CD-476B-89FA-3F9E442DEC9F");
    private static readonly Guid ReorderedFrames = new("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
    private static readonly Guid ForceKeyframe = new("398C1B98-8353-475A-9EF2-8F265D260345");
    private static readonly Guid LowLatency = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private readonly VideoSettings _settings;
    private readonly FrameHandler _deliver;
    private readonly CodecBitstream _bitstream;
    private readonly nint[] _surfaces = new nint[Surfaces];
    private readonly Queue<(int Surface, long Time)> _pending = new();
    private readonly object _pendingGate = new();
    private readonly Queue<(int Surface, long Time, bool Keyframe)> _waiting = new();
    private readonly object _inputGate = new();
    private readonly long _frameTicks;
    private IMFTransform* _transform;
    private IMFMediaEventGenerator* _events;
    private ICodecAPI* _codec;
    private IMFDXGIDeviceManager* _manager;
    private Thread? _thread;
    private bool _async;
    private int _credits;
    private bool _canForceKeyframes;
    private int _next;
    private int _last = -1;
    private long _base = long.MinValue;
    private long _lastOutput = Stopwatch.GetTimestamp();
    private bool _delivered;
    private volatile Exception? _error;
    private volatile bool _stopping;

    public WindowsVideoEncoder(WindowsGraphicsDevice device, VideoSettings settings, FrameHandler deliver)
    {
        _settings = settings;
        _deliver = deliver;
        _bitstream = new CodecBitstream(settings.Codec);
        _frameTicks = TimeSpan.TicksPerSecond / settings.FramesPerSecond;
        try
        {
            CreateSurfaces(device);
            Open(device);
            if (_async)
            {
                _thread = new Thread(ReadEvents) { IsBackground = true, Name = "Replay encoder" };
                _thread.Start();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name { get; private set; } = "";
    public Exception? Error => _error;

    // How long the encoder has owed a frame.
    public TimeSpan Stalled
    {
        get
        {
            lock (_pendingGate)
            {
                return _pending.Count == 0 && _delivered ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_lastOutput);
            }
        }
    }

    public bool HasPicture => _last >= 0;

    // A canvas to draw the next frame on, or null while the encoder still uses all of them.
    public ID3D11Texture2D* GetCanvas()
    {
        lock (_pendingGate)
        {
            if (_pending.Count >= MaximumPending)
            {
                return null;
            }

            do
            {
                _next = (_next + 1) % Surfaces;
            }
            while (_next == _last || _pending.Any(frame => frame.Surface == _next));
            return (ID3D11Texture2D*)_surfaces[_next];
        }
    }

    // The canvas from GetCanvas holds a finished picture.
    public void UseCanvas() => _last = _next;

    // Encodes the last finished picture for `time`. Returns false when the encoder is too far behind to take it.
    public bool Encode(long time, bool keyframe)
    {
        lock (_pendingGate)
        {
            if (_pending.Count >= MaximumPending)
            {
                return false;
            }

            if (_pending.Count == 0)
            {
                _lastOutput = Stopwatch.GetTimestamp();
            }

            _pending.Enqueue((_last, time));
        }

        if (_base == long.MinValue)
        {
            _base = time;
        }

        if (!_async)
        {
            Submit(_last, time, keyframe);
            while (ReadOutput()) { }
            return true;
        }

        lock (_inputGate)
        {
            _waiting.Enqueue((_last, time, keyframe));
            SubmitWaiting();
        }

        return true;
    }

    // Hands over as many frames as the encoder has asked for. The rest wait, so a slow frame does not cost the next.
    private void SubmitWaiting()
    {
        while (_credits > 0 && _waiting.TryDequeue(out var frame))
        {
            _credits--;
            Submit(frame.Surface, frame.Time, frame.Keyframe);
        }
    }

    private void Submit(int surface, long time, bool keyframe)
    {
        if (keyframe && _canForceKeyframes)
        {
            Set(ForceKeyframe, 1);
        }

        var sample = CreateInput((ID3D11Texture2D*)_surfaces[surface]);
        try
        {
            sample->SetSampleTime(time - _base);
            sample->SetSampleDuration(_frameTicks);
            _transform->ProcessInput(0, sample, 0).ThrowOnFailure();
        }
        finally
        {
            Com.Release(ref sample);
        }
    }

    private IMFSample* CreateInput(ID3D11Texture2D* surface)
    {
        IMFSample* sample = null;
        IMFMediaBuffer* buffer = null;
        PInvoke.MFCreateSample(&sample).ThrowOnFailure();
        try
        {
            var id = typeof(ID3D11Texture2D).GUID;
            PInvoke.MFCreateDXGISurfaceBuffer(&id, (IUnknown*)surface, 0, false, &buffer).ThrowOnFailure();
            var image = Com.Query<IMF2DBuffer>(buffer);
            try
            {
                uint length;
                image->GetContiguousLength(&length);
                if (!_async)
                {
                    // Software encoders read system memory.
                    IMFMediaBuffer* memory = null;
                    PInvoke.MFCreateMemoryBuffer(length, &memory).ThrowOnFailure();
                    byte* data;
                    memory->Lock(&data, null, null);
                    image->ContiguousCopyTo(data, length);
                    memory->Unlock();
                    Com.Release(ref buffer);
                    buffer = memory;
                }

                buffer->SetCurrentLength(length);
            }
            finally
            {
                Com.Release(ref image);
            }

            sample->AddBuffer(buffer);
            return sample;
        }
        catch
        {
            Com.Release(ref sample);
            throw;
        }
        finally
        {
            Com.Release(ref buffer);
        }
    }

    private void CreateSurfaces(WindowsGraphicsDevice device)
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_settings.Width,
            Height = (uint)_settings.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_VIDEO_ENCODER
        };
        for (var i = 0; i < Surfaces; i++)
        {
            ID3D11Texture2D* surface;
            device.Device->CreateTexture2D(&description, null, &surface);
            _surfaces[i] = (nint)surface;
        }
    }

    private void Open(WindowsGraphicsDevice device)
    {
        uint token;
        fixed (IMFDXGIDeviceManager** manager = &_manager)
        {
            PInvoke.MFCreateDXGIDeviceManager(&token, manager).ThrowOnFailure();
        }

        _manager->ResetDevice((IUnknown*)device.Device, token);
        Exception? failure = null;
        foreach (var hardware in _settings.Codec == VideoCodec.Av1 ? [true] : (bool[])[true, false])
        {
            foreach (var candidate in FindEncoders(device, hardware))
            {
                var activate = (IMFActivate*)candidate;
                try
                {
                    if (_transform is null)
                    {
                        Configure(activate);
                    }
                }
                catch (Exception error)
                {
                    failure ??= error;
                    Trace.TraceWarning("Replay could not use the video encoder {0}: {1}", GetName(activate), error.Message);
                    CloseTransform();
                }
                finally
                {
                    Com.Release(ref activate);
                }
            }
        }

        if (_transform is null)
        {
            throw new InvalidOperationException(failure is null ? "No video encoder is available for this codec."
                : $"The video encoder does not accept these settings. {failure.Message}", failure);
        }
    }

    private Guid Subtype => _settings.Codec switch
    {
        VideoCodec.H264 => PInvoke.MFVideoFormat_H264,
        VideoCodec.Hevc => PInvoke.MFVideoFormat_HEVC,
        _ => PInvoke.MFVideoFormat_AV1
    };

    private nint[] FindEncoders(WindowsGraphicsDevice device, bool hardware)
    {
        var output = new MFT_REGISTER_TYPE_INFO { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = Subtype };
        IMFAttributes* attributes = null;
        IMFActivate** found = null;
        uint count = 0;
        try
        {
            if (hardware)
            {
                PInvoke.MFCreateAttributes(&attributes, 1).ThrowOnFailure();
                var adapter = device.AdapterId;
                var key = PInvoke.MFT_ENUM_ADAPTER_LUID;
                attributes->SetBlob(&key, (byte*)&adapter, (uint)sizeof(LUID));
            }

            var flags = MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER | (hardware ? MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE
                : MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT);
            PInvoke.MFTEnum2(PInvoke.MFT_CATEGORY_VIDEO_ENCODER, flags, null, &output, attributes, &found, &count)
                .ThrowOnFailure();
            var result = new nint[count];
            for (var i = 0; i < count; i++)
            {
                result[i] = (nint)found[i];
            }

            return result;
        }
        finally
        {
            PInvoke.CoTaskMemFree(found);
            Com.Release(ref attributes);
        }
    }

    private void Configure(IMFActivate* activate)
    {
        var id = typeof(IMFTransform).GUID;
        _transform = (IMFTransform*)activate->ActivateObject(&id);
        Name = GetName(activate);
        IMFAttributes* attributes = null;
        _transform->GetAttributes(&attributes);
        try
        {
            uint value = 0;
            try { attributes->GetUINT32(PInvoke.MF_TRANSFORM_ASYNC, out value); }
            catch (Exception) { } // absent on synchronous encoders
            _async = value != 0;
            if (_async)
            {
                attributes->SetUINT32(PInvoke.MF_TRANSFORM_ASYNC_UNLOCK, 1);
                _events = Com.Query<IMFMediaEventGenerator>(_transform);
                _transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_manager);
            }
        }
        finally
        {
            Com.Release(ref attributes);
        }

        _codec = Com.Query<ICodecAPI>(_transform);
        Set(RateControlMode, 0); // constant bitrate
        Set(MeanBitRate, (uint)_settings.BitsPerSecond);
        Set(ReorderedFrames, 0);
        // The drivers' default favors quality so much that a large display at 60 fps loses frames.
        Set(QualityVersusSpeed, 50);
        SetFlag(LowLatency);
        // Keyframes are asked for by capture time. Left to count frames, encoders drift whenever frames are skipped.
        _canForceKeyframes = _codec->IsSupported(ForceKeyframe).Succeeded;
        Set(GroupSize, (uint)(_canForceKeyframes ? _settings.FramesPerSecond * 10 : _settings.FramesPerSecond / 2));

        var output = CreateType(Subtype);
        try
        {
            output->SetUINT32(PInvoke.MF_MT_AVG_BITRATE, (uint)_settings.BitsPerSecond);
            output->SetUINT32(PInvoke.MF_MT_MPEG2_PROFILE, _settings.Codec == VideoCodec.H264 ? 100u : 1u);
            _transform->SetOutputType(0, output, 0).ThrowOnFailure();
        }
        finally
        {
            Com.Release(ref output);
        }

        var input = CreateType(PInvoke.MFVideoFormat_NV12);
        try
        {
            _transform->SetInputType(0, input, 0);
        }
        finally
        {
            Com.Release(ref input);
        }

        _transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        _transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }

    private IMFMediaType* CreateType(Guid subtype)
    {
        IMFMediaType* type = null;
        PInvoke.MFCreateMediaType(&type).ThrowOnFailure();
        type->SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        type->SetGUID(PInvoke.MF_MT_SUBTYPE, subtype);
        type->SetUINT64(PInvoke.MF_MT_FRAME_SIZE, (ulong)_settings.Width << 32 | (uint)_settings.Height);
        type->SetUINT64(PInvoke.MF_MT_FRAME_RATE, (ulong)_settings.FramesPerSecond << 32 | 1);
        type->SetUINT64(PInvoke.MF_MT_PIXEL_ASPECT_RATIO, 1ul << 32 | 1);
        type->SetUINT32(PInvoke.MF_MT_INTERLACE_MODE, 2); // progressive
        type->SetUINT32(PInvoke.MF_MT_VIDEO_PRIMARIES, 2); // BT.709
        type->SetUINT32(PInvoke.MF_MT_TRANSFER_FUNCTION, 5);
        type->SetUINT32(PInvoke.MF_MT_YUV_MATRIX, 1);
        type->SetUINT32(PInvoke.MF_MT_VIDEO_NOMINAL_RANGE, 2); // 16 to 235
        return type;
    }

    // Not every encoder knows every setting. The ones that matter are checked by what comes out.
    private void Set(in Guid property, uint value)
    {
        var variant = new VARIANT();
        variant.vt = VARENUM.VT_UI4;
        variant.ulVal = value;
        fixed (Guid* id = &property)
        {
            _codec->SetValue(id, &variant);
        }
    }

    private void SetFlag(in Guid property)
    {
        var variant = new VARIANT();
        variant.vt = VARENUM.VT_BOOL;
        variant.boolVal = true;
        fixed (Guid* id = &property)
        {
            _codec->SetValue(id, &variant);
        }
    }

    private static string GetName(IMFActivate* activate)
    {
        try
        {
            activate->GetAllocatedString(PInvoke.MFT_FRIENDLY_NAME_Attribute, out var name, out _);
            var result = name.ToString();
            PInvoke.CoTaskMemFree(name.Value);
            return result;
        }
        catch (Exception)
        {
            return "unnamed encoder";
        }
    }

    private void ReadEvents()
    {
        try
        {
            while (!_stopping)
            {
                IMFMediaEvent* item = null;
                if (_events->GetEvent(0, &item).Failed)
                {
                    if (!_stopping)
                    {
                        throw new InvalidOperationException("The video encoder stopped.");
                    }

                    return;
                }

                uint type;
                HRESULT status;
                item->GetType(&type);
                item->GetStatus(&status);
                Com.Release(ref item);
                status.ThrowOnFailure();
                if (type == NeedInput)
                {
                    lock (_inputGate)
                    {
                        _credits++;
                        SubmitWaiting();
                    }
                }
                else if (type == HaveOutput)
                {
                    ReadOutput();
                }
            }
        }
        catch (Exception error)
        {
            if (!_stopping)
            {
                _error = error;
            }
        }
    }

    private bool ReadOutput()
    {
        _transform->GetOutputStreamInfo(0, out var info);
        const uint ownSamples = 0x100 | 0x200; // the encoder provides, or can provide, the sample
        var output = new MFT_OUTPUT_DATA_BUFFER();
        IMFMediaBuffer* buffer = null;
        try
        {
            if ((info.dwFlags & ownSamples) == 0)
            {
                PInvoke.MFCreateSample(&output.pSample).ThrowOnFailure();
                PInvoke.MFCreateMemoryBuffer(Math.Max(info.cbSize, 1u << 20), &buffer).ThrowOnFailure();
                output.pSample->AddBuffer(buffer);
                Com.Release(ref buffer);
            }

            uint status;
            var result = _transform->ProcessOutput(0, 1, &output, &status);
            if (result == HRESULT.MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                return false;
            }

            if (result == HRESULT.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                IMFMediaType* type = null;
                _transform->GetOutputAvailableType(0, 0, &type);
                try
                {
                    _transform->SetOutputType(0, type, 0).ThrowOnFailure();
                }
                finally
                {
                    Com.Release(ref type);
                }

                return true;
            }

            result.ThrowOnFailure();
            long time;
            output.pSample->GetSampleTime(&time);
            time += _base;
            lock (_pendingGate)
            {
                // An encoder may leave out a frame, which must not count as pending forever.
                while (_pending.TryPeek(out var frame) && frame.Time <= time)
                {
                    _pending.Dequeue();
                }

                _lastOutput = Stopwatch.GetTimestamp();
                _delivered = true;
            }

            output.pSample->ConvertToContiguousBuffer(&buffer);
            byte* data;
            uint length;
            buffer->Lock(&data, null, &length);
            try
            {
                Deliver(time, new ReadOnlySpan<byte>(data, (int)length));
            }
            finally
            {
                buffer->Unlock();
            }

            return true;
        }
        finally
        {
            Com.Release(ref buffer);
            Com.Release(ref output.pSample);
            Com.Release(ref output.pEvents);
        }
    }

    private void Deliver(long time, ReadOnlySpan<byte> data)
    {
        if (_stopping)
        {
            return;
        }

        var frame = _bitstream.Convert(data);
        if (_bitstream.Config is null)
        {
            // Some encoders announce the parameter sets only in the output type.
            IMFMediaType* type = null;
            byte* header = null;
            _transform->GetOutputCurrentType(0, &type);
            try
            {
                var key = PInvoke.MF_MT_MPEG_SEQUENCE_HEADER;
                uint length;
                type->GetAllocatedBlob(&key, &header, &length);
                _bitstream.Convert(new ReadOnlySpan<byte>(header, (int)length));
            }
            finally
            {
                PInvoke.CoTaskMemFree(header);
                Com.Release(ref type);
            }

            frame = _bitstream.Convert(data);
        }

        if (_bitstream.Config is not { } config)
        {
            throw new InvalidOperationException("The video encoder did not describe its stream.");
        }

        _deliver(new VideoFormat(_settings.Codec, _settings.Width, _settings.Height, config), time,
            _bitstream.IsKeyframe, frame);
    }

    private void CloseTransform()
    {
        if (_transform is not null && ((IUnknown*)_transform)->QueryInterface(out IMFShutdown* shutdown).Succeeded)
        {
            // Also ends the wait for the next event.
            try { shutdown->Shutdown(); }
            catch (Exception) { }
            Com.Release(ref shutdown);
        }

        _thread?.Join();
        _thread = null;
        Com.Release(ref _codec);
        Com.Release(ref _events);
        Com.Release(ref _transform);
    }

    // A driver that stopped responding can also hang while closing, so a replay that has to go on does not wait for it.
    public Task CloseAsync()
    {
        _stopping = true;
        return Task.Run(Dispose);
    }

    public void Dispose()
    {
        _stopping = true;
        CloseTransform();
        Com.Release(ref _manager);
        for (var i = 0; i < Surfaces; i++)
        {
            var surface = (IUnknown*)_surfaces[i];
            _surfaces[i] = 0;
            Com.Release(ref surface);
        }
    }
}
