using System;
using System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FrameExtracting.App.Recording.Replay;

// Beats at the frame rate on the capture clock. After a delay it skips beats instead of rushing to catch up.
internal sealed unsafe class FramePacer : IDisposable
{
    private const uint HighResolution = 2, AllAccess = 0x1F0003;
    private readonly HANDLE _timer;
    private readonly int _framesPerSecond;
    private readonly long _start = ReplayClock.Now;
    private long _frame;

    public FramePacer(int framesPerSecond)
    {
        _framesPerSecond = framesPerSecond;
        _timer = PInvoke.CreateWaitableTimerEx(null, default(PCWSTR), HighResolution, AllAccess);
    }

    // Waits for the next beat and returns its time.
    public long Wait()
    {
        var now = ReplayClock.Now;
        _frame = Math.Max(_frame + 1, (now - _start) * _framesPerSecond / TimeSpan.TicksPerSecond);
        var time = _start + _frame * TimeSpan.TicksPerSecond / _framesPerSecond;
        var wait = time - now;
        if (wait > 0)
        {
            var due = -wait;
            if (_timer.IsNull || !PInvoke.SetWaitableTimerEx(_timer, &due, 0, null, null, null, 0))
            {
                Thread.Sleep(TimeSpan.FromTicks(wait));
            }
            else
            {
                PInvoke.WaitForSingleObject(_timer, 1000);
            }
        }

        return time;
    }

    public void Dispose() => PInvoke.CloseHandle(_timer);
}
