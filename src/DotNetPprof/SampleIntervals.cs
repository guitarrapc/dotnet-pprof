namespace DotNetPprof;

/// <summary>
/// The time each SampleProfiler sample stands for. The profiler aims at 1 ms, but a round over all threads
/// (suspend, walk every stack, resume) takes longer, so the real interval is longer too: 1.2 to 1.4 ms in our
/// measurements, more with many threads. Counting 1 ms per sample under-reports every value by that much.
/// Instead each sample of a thread gets the time until the next sample of the same thread.
/// </summary>
internal static class SampleIntervals
{
    /// <summary>
    /// Nanoseconds per sample, for the timestamps (nanoseconds, ascending) of the samples of one thread.
    /// The last sample gets the median gap; a gap longer than 10 x the median (the thread was not sampled for a
    /// while, for example during a GC) is cut to the median, rather than given to one stack.
    /// <paramref name="missing"/> gets the time that this leaves out.
    /// </summary>
    public static long[] Weights(IReadOnlyList<long> timestamps, long nominalNanos, ref long missing)
    {
        var n = timestamps.Count;
        var weights = new long[n];
        if (n == 0) return weights;
        var gaps = new long[Math.Max(0, n - 1)];
        for (var i = 0; i + 1 < n; i++) gaps[i] = Math.Max(0, timestamps[i + 1] - timestamps[i]);
        var median = gaps.Length == 0 ? nominalNanos : Median(gaps);
        if (median <= 0) median = nominalNanos;
        for (var i = 0; i < n; i++)
        {
            var gap = i < gaps.Length ? gaps[i] : median;
            weights[i] = gap > 10 * median ? median : gap;
            missing += gap - weights[i];
        }
        return weights;
    }

    private static long Median(long[] values)
    {
        var sorted = (long[])values.Clone();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }
}
