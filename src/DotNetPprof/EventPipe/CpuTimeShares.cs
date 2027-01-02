namespace DotNetPprof.EventPipe;

/// <summary>
/// Gives the CPU time that the OS counted for one thread to the samples that the runtime took of it. Between two
/// readings of the thread's CPU time, the samples say where the thread was and the readings how long it ran:
/// first the samples in managed code get their time, as far as the CPU time goes; what is left goes to the samples
/// outside managed code, which are native code under a P/Invoke unless they are one of the runtime's own waits
/// (those get none); CPU time beyond all samples stretches them as far as the thread was not sampled (the runtime
/// takes no sample during a GC); CPU time between readings without a sample waits for the thread's next samples; and
/// CPU time far from any sample is returned as such, never dropped. While the threads wait for cores, the samples
/// say less about where a thread's CPU time went, and how much CPU time that concerns is returned too.
/// </summary>
internal static class CpuTimeShares
{
    /// <param name="Ticks">When it was taken.</param>
    /// <param name="Weight">The time it stands for, as the sampler has it.</param>
    /// <param name="Managed">The thread was in managed code: running, or waiting for a core.</param>
    /// <param name="Waits">Outside managed code in one of the runtime's own waits: it used no CPU there.</param>
    internal readonly record struct Sample(long Ticks, long Weight, bool Managed, bool Waits = false);

    /// <summary>
    /// How far the samples between two readings may be stretched beyond the time in which the thread was not sampled
    /// at all. Samples are a millisecond apart and a little uneven.
    /// </summary>
    private const double Slack = 0.25;

    /// <summary>A reading takes its time first and then reads thread after thread: so much later at most, in nanoseconds (usually).</summary>
    private const double Late = 20e6;

    /// <param name="Nanos">The CPU nanoseconds of each sample.</param>
    /// <param name="Unsampled">CPU time of the thread in stretches where the runtime took no sample of it.</param>
    /// <param name="Uncorrected">
    /// The part of <paramref name="Nanos"/> that is the sampler's own count, because the OS had no CPU time for the
    /// thread there (it began and ended between two readings, or ended after its last one).
    /// </param>
    /// <param name="Contested">
    /// The CPU time of threads while they waited for cores for a good part of their time (they got clearly less CPU
    /// time than their samples stand for): the samples are then not spread over the thread's code as its CPU time is.
    /// </param>
    internal readonly record struct Shares(double[] Nanos, double Unsampled, double Uncorrected, double Contested = 0);

    /// <param name="readings">The timestamp of each reading, in the unit of the samples' timestamps.</param>
    /// <param name="cpu">The readings of the thread, or null when it was in none.</param>
    /// <param name="samples">The samples of the thread, oldest first.</param>
    /// <param name="nanosPerTick">The unit of the timestamps in that of the weights and of the CPU time.</param>
    /// <param name="shortOfCores"><see cref="ShortOfCores"/>, or null when the cores were enough.</param>
    /// <param name="reach">
    /// How far, in the same unit, CPU time may be from the samples that get it. With many busy threads the runtime
    /// samples each one far less often than the CPU time is read: the time between two samples belongs to them.
    /// </param>
    public static Shares Of(IReadOnlyList<long> readings, ThreadCpu? cpu, ReadOnlySpan<Sample> samples, long reach, double nanosPerTick, bool[]? shortOfCores = null)
    {
        var nanos = new double[samples.Length];
        double unsampled = 0, uncorrected = 0, contested = 0;
        var values = cpu?.Values;
        var v = 0;                  // the next entry of values
        long? now = null, before;   // the thread's CPU time at this reading and at the one before, where known
        var first = 0;              // the samples from here on wait for a reading that has the thread
        var next = 0;
        double waiting = 0;         // CPU time of readings without a sample, for the next samples
        long waitingSince = 0;
        // The last reading that told something of the thread (its time, or that it was not there), and the last one before a thread
        // of this id began.
        int told = 0, absent = 0;
        var unknown = false;        // it was there at the first reading, with a time that could not be read
        var (givenFirst, givenEnd, givenAt) = (0, 0, long.MinValue); // the samples that got CPU time last, and when
        // No sample came for the time that waits: it goes back to the thread's last samples when it began near them,
        // and is nobody's otherwise.
        void Flush(double[] to)
        {
            if (waiting <= 0) return;
            double given = 0;
            for (var i = givenFirst; i < givenEnd; i++) given += to[i];
            if (given > 0 && waitingSince - givenAt < reach)
            {
                var more = Math.Min(waiting, given * Slack);
                for (var i = givenFirst; i < givenEnd; i++) to[i] *= 1 + more / given;
                waiting -= more;
            }
            unsampled += waiting;
            waiting = 0;
        }
        // The thread has ended, and the next one with this id began after the reading that told something last. What waits for
        // samples is not the next one's, which has nothing to do with this one.
        void End()
        {
            Flush(nanos);
            (givenFirst, givenEnd, givenAt) = (0, 0, long.MinValue);
            absent = told;
            unknown = false;
        }
        for (var r = 0; r < readings.Count; r++)
        {
            before = now;
            bool gone = false, unread = false;
            if (values is not null && v < values.Count && values[v].Reading == r)
            {
                var n = values[v++].Nanos;
                (gone, unread) = (n == ThreadCpuLog.Gone, n == ThreadCpuLog.Unread);
                if (!unread) now = gone ? null : n;
            }
            var last = r + 1 == readings.Count;
            while (next < samples.Length && (last || samples[next].Ticks <= readings[r])) next++;
            if (unread)
            {
                // The samples wait, and share what the next reading tells: the CPU time of the whole gap.
                unknown |= r == 0;
                continue;
            }
            if (now is { } c1)
            {
                if (before is { } old && c1 < old)
                {
                    // CPU time only grows: the thread ended and another one got its id, and no reading saw it gone. (A next one that
                    // has used more than the first cannot be told from it.)
                    End();
                    before = null;
                }
                // Seen for the first time after the first reading: the thread began since, and all its time is new. Unless it has
                // used more than one core gives since then: it was there before, and no list had it until now.
                double? used = before is { } c0 ? c1 - c0
                    : r > 0 && !unknown && c1 <= (readings[r] - readings[absent]) * nanosPerTick * 1.05 + Late ? c1 : null;
                unknown = false;
                if (used is null) Keep(samples, nanos, first, next, ref uncorrected); // some of it is from before the recording
                else if (used > 0 || waiting > 0)
                {
                    if (waiting <= 0) waitingSince = readings[told];
                    waiting += used.Value;
                    var left = Give(samples, nanos, first, next, waiting, (readings[r] - waitingSince) * nanosPerTick, shortOfCores?[r] ?? false, ref contested);
                    if (left < waiting)
                    {
                        // Some samples took time: what they could not take is not kept for later ones.
                        (givenFirst, givenEnd, givenAt) = (first, next, readings[r]);
                        unsampled += left;
                        waiting = 0;
                    }
                    else if (readings[r] - waitingSince > reach) Flush(nanos);
                }
                first = next;
            }
            else if (gone)
            {
                // Gone since the reading before: what it used at its end was read by nobody.
                Keep(samples, nanos, first, next, ref uncorrected);
                first = next;
                End();
            }
            told = r;
        }
        Keep(samples, nanos, first, samples.Length, ref uncorrected);
        Flush(nanos);
        return new Shares(nanos, unsampled, uncorrected, contested);
    }

    /// <summary>
    /// For each reading, whether threads waited for a core since the reading before: the threads together used nearly
    /// all the cores, or the threads whose samples are all in managed code, which can only run or wait for a core,
    /// got clearly less CPU time than their samples stand for (other processes had the cores).
    /// </summary>
    /// <param name="all">The CPU time of every thread of the process.</param>
    /// <param name="sampled">The threads that have samples.</param>
    public static bool[] ShortOfCores(IReadOnlyList<long> readings, IEnumerable<ThreadCpu> all, IEnumerable<(ThreadCpu? Cpu, Sample[] Samples)> sampled, int cores, double nanosPerTick)
    {
        var count = readings.Count;
        double[] process = new double[count], used = new double[count], managed = new double[count];
        foreach (var cpu in all) Used(cpu, readings, (r, nanos) => process[r] += nanos);
        foreach (var (cpu, samples) in sampled)
        {
            if (cpu is null || samples.Length == 0) continue;
            var next = 0;
            var sums = new double[count];
            for (var r = 0; r < count; r++)
            {
                var only = true;
                for (; next < samples.Length && samples[next].Ticks <= readings[r]; next++)
                {
                    if (samples[next].Managed) sums[r] += samples[next].Weight;
                    else if (!samples[next].Waits) only = false;
                }
                if (!only) sums[r] = 0;
            }
            Used(cpu, readings, (r, nanos) => { if (sums[r] > 0) (used[r], managed[r]) = (used[r] + nanos, managed[r] + sums[r]); });
        }
        var result = new bool[count];
        for (var r = 1; r < count; r++)
        {
            var (from, to) = (Math.Max(1, r - Around), Math.Min(count - 1, r + Around));
            double p = 0, u = 0, m = 0;
            for (var i = from; i <= to; i++) (p, u, m) = (p + process[i], u + used[i], m + managed[i]);
            var span = (readings[to] - readings[from - 1]) * nanosPerTick;
            result[r] = p >= Load * cores * span || (m >= Tells * span && u < Running * m);
        }
        return result;
    }

    private const int Around = 2;         // readings on each side: one alone is too uneven
    private const double Load = 0.8;      // of the cores: the sampler itself holds the threads for part of the time
    private const double Running = 0.9;   // of the time of threads in managed code
    private const double Tells = 0.2;     // samples for this much of the time, of one thread or of several
    private const double Waited = 0.5;    // of its samples' time: a thread that ran less waited for a core most of the time

    // What a thread used between each reading and the one before, where both have it. Where the time could not be read, what the
    // next reading tells is spread over the gap, by the time between the readings in it.
    private static void Used(ThreadCpu cpu, IReadOnlyList<long> readings, Action<int, double> add)
    {
        var v = 0;
        var told = 0;
        long? now = null, before;
        for (var r = 0; r < readings.Count; r++)
        {
            before = now;
            if (v < cpu.Values.Count && cpu.Values[v].Reading == r)
            {
                var n = cpu.Values[v++].Nanos;
                if (n == ThreadCpuLog.Unread) continue;
                now = n == ThreadCpuLog.Gone ? null : n;
            }
            if (now is { } c1 && before is { } c0 && c1 > c0)
                for (var i = told + 1; i <= r; i++) add(i, (double)(c1 - c0) * (readings[i] - readings[i - 1]) / (readings[r] - readings[told]));
            told = r;
        }
    }

    // The CPU time that the samples between the readings could not take: all of it when there is none to take it.
    // Beyond what they stand for, the samples take the CPU time of the stretches in which the thread was not sampled
    // at all (the runtime samples nothing during a GC, and with many threads it samples each one seldom): that was
    // used around them. Where the thread was sampled all along, more CPU time than the samples in managed and native
    // code stand for was used between samples of a wait, and they do not say where.
    //
    // Less CPU time than the samples stand for goes to the managed ones first: with cores to spare, a thread in
    // managed code runs, so the samples that did not run are native calls that block.
    //
    // When the threads wait for cores, the samples themselves are no longer spread like the CPU time: the runtime
    // needs longer to stop all threads, and a thread goes on until the next place where it can be held, a safe point
    // or its return from a native call, however short the call. Measured with more busy threads than cores, each in
    // functions by turns of 1.5 ms: 0.25 to 1.67 of their CPU time. How much CPU time was used that way is
    // "contested": the CPU time of a thread that got less than half of what its samples stand for. The profile says
    // it; it does not tell a right profile from a wrong one (measured), so nothing is decided by it.
    private static double Give(ReadOnlySpan<Sample> samples, double[] nanos, int first, int end, double cpu, double span, bool shortOfCores, ref double contested)
    {
        double managed = 0, other = 0, waits = 0;
        for (var i = first; i < end; i++)
        {
            if (samples[i].Managed) managed += samples[i].Weight;
            else if (samples[i].Waits) waits += samples[i].Weight;
            else other += samples[i].Weight;
        }
        var forManaged = managed <= 0 ? 0 : Math.Min(1, cpu / managed);
        var rest = cpu - managed * forManaged;
        var forOther = other <= 0 ? 0 : Math.Min(1, rest / other);
        rest -= other * forOther;
        var given = cpu - rest;
        if (given <= 0) return cpu;
        if (shortOfCores && cpu < Waited * (managed + other)) contested += cpu;
        var notSampled = Math.Max(0, span - managed - other - waits);
        var more = Math.Min(rest, notSampled + given * Slack);
        var stretch = (given + more) / given;
        for (var i = first; i < end; i++)
            nanos[i] = samples[i].Managed ? samples[i].Weight * forManaged * stretch : samples[i].Waits ? 0 : samples[i].Weight * forOther * stretch;
        return rest - more;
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
