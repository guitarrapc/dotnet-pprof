namespace DotNetPprof.EventPipe;

/// <summary>
/// Gives the CPU time that the OS counted for one thread to the samples that the runtime took of it. Between two
/// readings of the thread's CPU time, the samples say where the thread was and the readings how long it ran:
/// first the samples in managed code get their time, as far as the CPU time goes; what is left goes to the samples
/// outside managed code (native code under a P/Invoke, or a wait: only the CPU time tells the two apart); CPU time
/// beyond all samples (the runtime takes none during a GC) stretches them; CPU time between readings without a
/// sample waits for the thread's next samples; and CPU time far from any sample is returned as such, never dropped.
/// </summary>
internal static class CpuTimeShares
{
    internal readonly record struct Sample(long Ticks, long Weight, bool Managed);

    /// <param name="Nanos">The CPU nanoseconds of each sample.</param>
    /// <param name="Unsampled">CPU time of the thread in stretches where the runtime took no sample of it.</param>
    /// <param name="Uncorrected">
    /// The part of <paramref name="Nanos"/> that is the sampler's own count, because the OS had no CPU time for the
    /// thread there (it began and ended between two readings, or ended after its last one).
    /// </param>
    internal readonly record struct Shares(double[] Nanos, double Unsampled, double Uncorrected);

    /// <param name="readings">The timestamp of each reading, in the unit of the samples' timestamps.</param>
    /// <param name="cpu">The readings of the thread, or null when it was in none.</param>
    /// <param name="samples">The samples of the thread, oldest first.</param>
    /// <param name="reach">
    /// How far, in the same unit, CPU time may be from the samples that get it. With many busy threads the runtime
    /// samples each one far less often than the CPU time is read: the time between two samples belongs to them.
    /// </param>
    public static Shares Of(IReadOnlyList<long> readings, ThreadCpu? cpu, ReadOnlySpan<Sample> samples, long reach)
    {
        var nanos = new double[samples.Length];
        double unsampled = 0, uncorrected = 0;
        var values = cpu?.Values;
        var v = 0;                  // the next entry of values
        long? now = null, before;   // the thread's CPU time at this reading and at the one before, where known
        var first = 0;              // the samples from here on wait for a reading that has the thread
        var next = 0;
        double waiting = 0;         // CPU time of readings without a sample, for the next samples
        long waitingSince = 0;
        var (givenFirst, givenEnd, givenAt) = (0, 0, long.MinValue); // the samples that got CPU time last, and when
        // No sample came for the time that waits: it goes back to the thread's last samples when it began near them,
        // and is nobody's otherwise.
        void Flush(double[] to)
        {
            if (waiting <= 0) return;
            double given = 0;
            for (var i = givenFirst; i < givenEnd; i++) given += to[i];
            if (given > 0 && waitingSince - givenAt < reach)
                for (var i = givenFirst; i < givenEnd; i++) to[i] *= 1 + waiting / given;
            else unsampled += waiting;
            waiting = 0;
        }
        for (var r = 0; r < readings.Count; r++)
        {
            before = now;
            if (values is not null && v < values.Count && values[v].Reading == r)
                now = values[v++].Nanos is var n && n != ThreadCpuLog.Gone ? n : null;
            var last = r + 1 == readings.Count;
            while (next < samples.Length && (last || samples[next].Ticks <= readings[r])) next++;
            if (now is { } c1)
            {
                // Seen for the first time after the first reading: the thread began since, and all its time is new.
                double? used = before is { } c0 ? c1 - c0 : r > 0 ? c1 : null;
                if (used is null) Keep(samples, nanos, first, next, ref uncorrected); // before the recording had its first reading
                else if (used > 0 || waiting > 0)
                {
                    if (waiting <= 0) waitingSince = r > 0 ? readings[r - 1] : readings[r];
                    waiting += used.Value;
                    if (Give(samples, nanos, first, next, waiting))
                    {
                        (givenFirst, givenEnd, givenAt) = (first, next, readings[r]);
                        waiting = 0;
                    }
                    else if (readings[r] - waitingSince > reach) Flush(nanos);
                }
                first = next;
            }
            else if (before is not null)
            {
                // Gone since the reading before: what it used at its end was read by nobody.
                Keep(samples, nanos, first, next, ref uncorrected);
                first = next;
            }
        }
        Keep(samples, nanos, first, samples.Length, ref uncorrected);
        Flush(nanos);
        return new Shares(nanos, unsampled, uncorrected);
    }

    // False when no sample between the readings can take the time.
    private static bool Give(ReadOnlySpan<Sample> samples, double[] nanos, int first, int end, double cpu)
    {
        double managed = 0, other = 0;
        for (var i = first; i < end; i++) { if (samples[i].Managed) managed += samples[i].Weight; else other += samples[i].Weight; }
        var forManaged = managed <= 0 ? 0 : Math.Min(1, cpu / managed);
        var rest = cpu - managed * forManaged;
        var forOther = other <= 0 ? 0 : Math.Min(1, rest / other);
        rest -= other * forOther;
        var given = cpu - rest;
        if (given <= 0) return false;
        var stretch = cpu / given;
        for (var i = first; i < end; i++) nanos[i] = samples[i].Weight * (samples[i].Managed ? forManaged : forOther) * stretch;
        return true;
    }

    // As the runtime's sampler alone has it: a sample in managed code counts as running.
    private static void Keep(ReadOnlySpan<Sample> samples, double[] nanos, int first, int end, ref double uncorrected)
    {
        for (var i = first; i < end; i++)
        {
            if (!samples[i].Managed) continue;
            nanos[i] = samples[i].Weight;
            uncorrected += samples[i].Weight;
        }
    }
}
