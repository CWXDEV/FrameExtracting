using System;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

namespace FrameExtracting.App.Recording.Replay;

// Encodes 48 kHz stereo sound to AAC, one frame of 1024 samples at a time.
internal sealed unsafe class WindowsAacEncoder : IDisposable
{
    private const int InputBytes = ReplayAudio.FrameSamples * ReplayAudio.Channels * sizeof(short);
    private readonly Action<long, byte[]> _deliver;
    private IMFTransform* _transform;
    private uint _outputBytes;
    private long _frames;
    private long _delivered;

    // `deliver` receives the index of the frame's first sample and its data.
    public WindowsAacEncoder(Action<long, byte[]> deliver)
    {
        _deliver = deliver;
        IMFMediaType* output = null, input = null;
        try
        {
            PInvoke.CoCreateInstance(typeof(AACMFTEncoder).GUID, null, CLSCTX.CLSCTX_INPROC_SERVER,
                out IMFTransform* transform).ThrowOnFailure();
            _transform = transform;
            input = CreateType(PInvoke.MFAudioFormat_PCM);
            input->SetUINT32(PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, ReplayAudio.Channels * sizeof(short));
            _transform->SetInputType(0, input, 0);
            output = CreateType(PInvoke.MFAudioFormat_AAC);
            output->SetUINT32(PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, ReplayAudio.BytesPerSecond);
            output->SetUINT32(PInvoke.MF_MT_AAC_PAYLOAD_TYPE, 0);
            _transform->SetOutputType(0, output, 0).ThrowOnFailure();
            _transform->GetOutputStreamInfo(0, out var info);
            _outputBytes = Math.Max(info.cbSize, 4096);
            _transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            _transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Com.Release(ref input);
            Com.Release(ref output);
        }
    }

    private static IMFMediaType* CreateType(Guid subtype)
    {
        IMFMediaType* type = null;
        PInvoke.MFCreateMediaType(&type).ThrowOnFailure();
        type->SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Audio);
        type->SetGUID(PInvoke.MF_MT_SUBTYPE, subtype);
        type->SetUINT32(PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        type->SetUINT32(PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, ReplayAudio.SampleRate);
        type->SetUINT32(PInvoke.MF_MT_AUDIO_NUM_CHANNELS, ReplayAudio.Channels);
        return type;
    }

    public void Encode(ReadOnlySpan<short> samples)
    {
        var sample = CreateSample(InputBytes, out var buffer);
        try
        {
            byte* data;
            buffer->Lock(&data, null, null);
            samples.CopyTo(new Span<short>(data, samples.Length));
            buffer->Unlock();
            buffer->SetCurrentLength(InputBytes);
            sample->SetSampleTime(ReplayAudio.ToTicks(_frames * ReplayAudio.FrameSamples));
            sample->SetSampleDuration(ReplayAudio.FrameTicks);
            _frames++;
            _transform->ProcessInput(0, sample, 0).ThrowOnFailure();
        }
        finally
        {
            Com.Release(ref buffer);
            Com.Release(ref sample);
        }

        while (Read()) { }
    }

    private bool Read()
    {
        var output = new MFT_OUTPUT_DATA_BUFFER { pSample = CreateSample(_outputBytes, out var buffer) };
        try
        {
            uint status;
            var result = _transform->ProcessOutput(0, 1, &output, &status);
            if (result == HRESULT.MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                return false;
            }

            result.ThrowOnFailure();
            byte* data;
            uint length;
            buffer->Lock(&data, null, &length);
            var frame = new ReadOnlySpan<byte>(data, (int)length).ToArray();
            buffer->Unlock();
            // The first frame only primes the decoder: what it plays is one frame older than what went in.
            var index = _delivered++ - 1;
            if (index >= 0)
            {
                _deliver(index * ReplayAudio.FrameSamples, frame);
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

    private static IMFSample* CreateSample(uint size, out IMFMediaBuffer* buffer)
    {
        IMFSample* sample = null;
        IMFMediaBuffer* memory = null;
        PInvoke.MFCreateSample(&sample).ThrowOnFailure();
        PInvoke.MFCreateMemoryBuffer(size, &memory).ThrowOnFailure();
        sample->AddBuffer(memory);
        buffer = memory;
        return sample;
    }

    public void Dispose() => Com.Release(ref _transform);
}
