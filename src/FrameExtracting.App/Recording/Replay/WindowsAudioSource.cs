using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;
using Windows.Win32.UI.Shell.PropertiesSystem;

namespace FrameExtracting.App.Recording.Replay;

// Sound from the default speakers or microphone, placed on the capture clock. Follows changes of the default device
// and reopens one that was lost. Used by one thread.
internal sealed unsafe class WindowsAudioSource(bool microphone, long origin) : IDisposable
{
    private const int Capacity = 2 * ReplayAudio.SampleRate;
    // Beyond this the device skipped or repeated sound. Below, its clock merely runs a little fast or slow.
    private const int MaximumDrift = ReplayAudio.SampleRate / 20;
    private const int Tolerance = ReplayAudio.SampleRate / 500;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private readonly float[] _samples = new float[Capacity * ReplayAudio.Channels];
    private IAudioClient* _client;
    private IAudioCaptureClient* _capture;
    private string? _deviceId;
    private long _checkedAt;
    private long _written = -1;
    private long _read;
    private double _drift;
    private string? _reported;

    // Moves everything the device has recorded into the buffer.
    public void Update()
    {
        if (_checkedAt == 0 || Stopwatch.GetElapsedTime(_checkedAt) >= CheckInterval)
        {
            _checkedAt = Stopwatch.GetTimestamp();
            FollowDefaultDevice();
        }

        while (_capture is not null)
        {
            byte* data;
            uint frames, flags;
            ulong position, time;
            var result = _capture->GetBuffer(&data, &frames, &flags, &position, &time);
            if (result.Failed)
            {
                Report($"Replay lost the {Kind} (0x{(uint)result.Value:X8}) and will reopen it.");
                Close();
                _checkedAt = Stopwatch.GetTimestamp();
                return;
            }

            if (frames == 0)
            {
                return;
            }

            var silent = (flags & 2) != 0;
            var badTime = (flags & 4) != 0;
            Add(silent ? null : (float*)data, (int)frames, badTime && _written >= 0 ? null
                : ReplayAudio.ToSamples((badTime ? ReplayClock.Now : (long)time) - origin));
            _capture->ReleaseBuffer(frames);
        }
    }

    // Adds `frames` samples from `start` on to `mix` and forgets them. Missing sound is silence.
    public void Mix(long start, Span<float> mix, float volume)
    {
        var frames = mix.Length / ReplayAudio.Channels;
        for (var i = 0; i < frames; i++)
        {
            var slot = (int)((start + i) % Capacity) * ReplayAudio.Channels;
            mix[2 * i] += _samples[slot] * volume;
            mix[2 * i + 1] += _samples[slot + 1] * volume;
            _samples[slot] = _samples[slot + 1] = 0;
        }

        _read = start + frames;
    }

    private void Add(float* data, int frames, long? expected)
    {
        if (expected is { } position)
        {
            var off = position - _written;
            if (_written < 0 || Math.Abs(off) > MaximumDrift)
            {
                _written = position;
                _drift = 0;
            }
            else
            {
                _drift += (off - _drift) * 0.05;
            }
        }

        // Correct a drifting clock by one inaudible sample at a time.
        var skip = _drift < -Tolerance ? 1 : 0;
        var repeat = _drift > Tolerance ? 1 : 0;
        _drift += skip - repeat;
        for (var i = skip; i < frames + repeat; i++)
        {
            var target = _written++;
            if (data is not null && target >= _read && target < _read + Capacity)
            {
                var source = Math.Min(i, frames - 1) * ReplayAudio.Channels;
                var slot = (int)(target % Capacity) * ReplayAudio.Channels;
                _samples[slot] = data[source];
                _samples[slot + 1] = data[source + 1];
            }
        }
    }

    private string Kind => microphone ? "microphone" : "speakers";

    private void FollowDefaultDevice()
    {
        IMMDeviceEnumerator* devices = null;
        IMMDevice* device = null;
        try
        {
            PInvoke.CoCreateInstance(typeof(MMDeviceEnumerator).GUID, null, CLSCTX.CLSCTX_INPROC_SERVER, out devices)
                .ThrowOnFailure();
            devices->GetDefaultAudioEndpoint(microphone ? EDataFlow.eCapture : EDataFlow.eRender, ERole.eConsole, &device);
            PWSTR name;
            device->GetId(&name);
            var id = name.ToString();
            PInvoke.CoTaskMemFree(name.Value);
            if (id != _deviceId || _client is null)
            {
                Close();
                Open(device);
                _deviceId = id;
                _reported = null;
                Trace.TraceInformation("Replay records the {0}: {1}", Kind, GetName(device));
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // For example no microphone is connected. Keep looking.
            Close();
            Report($"Replay cannot record the {Kind}: {error.Message}");
        }
        finally
        {
            Com.Release(ref device);
            Com.Release(ref devices);
        }
    }

    // Only for the log, so a device without a readable name is no problem.
    private static string GetName(IMMDevice* device)
    {
        IPropertyStore* properties = null;
        try
        {
            device->OpenPropertyStore(STGM.STGM_READ, &properties);
            var key = PInvoke.PKEY_Device_FriendlyName;
            PROPVARIANT value = default;
            properties->GetValue(&key, &value);
            var name = value.Anonymous.Anonymous.vt == VARENUM.VT_LPWSTR
                ? value.Anonymous.Anonymous.Anonymous.pwszVal.ToString() : null;
            PInvoke.PropVariantClear(&value);
            return name ?? "unnamed device";
        }
        catch (COMException error)
        {
            return $"unnamed device ({error.Message})";
        }
        finally
        {
            Com.Release(ref properties);
        }
    }

    private void Open(IMMDevice* device)
    {
        var id = typeof(IAudioClient).GUID;
        void* client;
        device->Activate(&id, CLSCTX.CLSCTX_INPROC_SERVER, null, &client);
        _client = (IAudioClient*)client;
        var format = new WAVEFORMATEX
        {
            wFormatTag = 3, // 32-bit float
            nChannels = ReplayAudio.Channels,
            nSamplesPerSec = ReplayAudio.SampleRate,
            wBitsPerSample = 32,
            nBlockAlign = ReplayAudio.Channels * sizeof(float),
            nAvgBytesPerSec = ReplayAudio.SampleRate * ReplayAudio.Channels * sizeof(float)
        };
        var flags = PInvoke.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | PInvoke.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY |
            (microphone ? 0 : PInvoke.AUDCLNT_STREAMFLAGS_LOOPBACK);
        _client->Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, TimeSpan.TicksPerSecond / 2, 0, &format, null);
        _client->GetService(out IAudioCaptureClient* capture);
        _capture = capture;
        _client->Start();
    }

    private void Report(string message)
    {
        if (message != _reported)
        {
            _reported = message;
            Trace.TraceWarning(message);
        }
    }

    private void Close()
    {
        Com.Release(ref _capture);
        Com.Release(ref _client);
        _written = -1;
    }

    public void Dispose() => Close();
}
