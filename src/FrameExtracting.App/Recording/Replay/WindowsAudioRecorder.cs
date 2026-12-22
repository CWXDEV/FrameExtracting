using System;
using System.Diagnostics;
using System.Threading;

namespace FrameExtracting.App.Recording.Replay;

// Records speakers and microphone as one unbroken track (or two), so sound always lines up with the picture by its
// capture time. What a device did not deliver is silence.
internal sealed class WindowsAudioRecorder : IDisposable
{
    // Devices hand over sound a little after it played.
    private const int Delay = ReplayAudio.SampleRate / 8;
    private readonly long _origin;
    private readonly RecordingOptions _options;
    private readonly Action<AudioPacket> _deliver;
    private readonly Thread _thread;
    private volatile bool _stopping;

    public WindowsAudioRecorder(RecordingOptions options, long origin, Action<AudioPacket> deliver)
    {
        _options = options;
        _origin = origin;
        _deliver = deliver;
        _thread = new Thread(Run) { IsBackground = true, Name = "Replay audio", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    // Set when sound can no longer be recorded.
    public Exception? Error { get; private set; }

    private void Run()
    {
        try
        {
            Record();
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Replay audio stopped: {0}", error);
            Error = error;
        }
    }

    private void Record()
    {
        using var speakers = _options.DesktopAudio ? new WindowsAudioSource(false, _origin) : null;
        using var microphone = _options.Microphone ? new WindowsAudioSource(true, _origin) : null;
        var separate = speakers is not null && microphone is not null && _options.SeparateMicrophoneTrack;
        using var main = CreateEncoder(AudioTrack.Main);
        using var second = separate ? CreateEncoder(AudioTrack.Microphone) : null;
        var volume = _options.MicrophoneVolumePercent / 100f;
        var mix = new float[ReplayAudio.FrameSamples * ReplayAudio.Channels];
        var samples = new short[mix.Length];
        long position = 0;
        while (!_stopping)
        {
            speakers?.Update();
            microphone?.Update();
            var ready = ReplayAudio.ToSamples(ReplayClock.Now - _origin) - Delay;
            while (position + ReplayAudio.FrameSamples <= ready && !_stopping)
            {
                Array.Clear(mix);
                speakers?.Mix(position, mix, 1);
                if (second is not null)
                {
                    Encode(main);
                    Array.Clear(mix);
                }

                microphone?.Mix(position, mix, volume);
                Encode(second ?? main);
                position += ReplayAudio.FrameSamples;
            }

            Thread.Sleep(10);
        }

        void Encode(WindowsAacEncoder encoder)
        {
            for (var i = 0; i < mix.Length; i++)
            {
                samples[i] = (short)(Math.Clamp(mix[i], -1f, 1f) * short.MaxValue);
            }

            encoder.Encode(samples);
        }
    }

    private WindowsAacEncoder CreateEncoder(AudioTrack track) =>
        new((sample, data) => _deliver(new AudioPacket(track, _origin + ReplayAudio.ToTicks(sample), data)));

    public void Dispose()
    {
        _stopping = true;
        _thread.Join();
    }
}
