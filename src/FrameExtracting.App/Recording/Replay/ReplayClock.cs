using System;
using System.Diagnostics;

namespace FrameExtracting.App.Recording.Replay;

// The system performance counter in 100-nanosecond ticks: the clock Windows stamps captured sound with.
internal static class ReplayClock
{
    public static long Now => (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
}
