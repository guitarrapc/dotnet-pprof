using System.Diagnostics;

namespace DotNetPprof;

/// <summary>
/// The time a recording covers: from when every sampler runs (the start is about to return to the app) to when the
/// stop is asked for. The samplers run a little longer on both sides (starting the others, the runtime's rundown), and
/// that is the profiler's work, not the app's: what they record outside the window is left out of the values, so the
/// duration and the values are about the same time.
/// </summary>
/// <param name="StartTime">The wall-clock time of the start, only for the profile's time stamp.</param>
/// <param name="Start">The start, in ticks of <see cref="Stopwatch"/> (the clock of EventPipe and of our perf events too).</param>
/// <param name="Stop">The end, in the same ticks.</param>
internal readonly record struct RecordingWindow(DateTimeOffset StartTime, long Start, long Stop)
{
    /// <summary>Everything: a trace whose recording is not known (tests), or whose clock is not ours.</summary>
    public static readonly RecordingWindow All = new(default, long.MinValue, long.MaxValue);

    public TimeSpan Duration => Stopwatch.GetElapsedTime(Start, Stop);

    public bool Contains(long timestamp) => timestamp >= Start && timestamp <= Stop;

    /// <summary>The nanoseconds of an interval that are inside the window; null when none of it is.</summary>
    public long? Clip(long from, long to)
    {
        from = Math.Max(from, Start);
        to = Math.Min(to, Stop);
        return to < from ? null : (long)((to - from) * (1_000_000_000.0 / Stopwatch.Frequency));
    }
}
