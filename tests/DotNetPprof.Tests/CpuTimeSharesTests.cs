using DotNetPprof.EventPipe;
using Sample = DotNetPprof.EventPipe.CpuTimeShares.Sample;

namespace DotNetPprof.Tests;

/// <summary>
/// How the CPU time that the OS counted for a thread is given to the samples that the runtime took of it. Times are in
/// one unit here (ms), for the readings, the samples and the CPU time alike.
/// </summary>
public class CpuTimeSharesTests
{
    private const int Tid = 7;

    // Readings every 20 ms, with the thread's CPU time so far (null: the thread is not there).
    private static CpuTimeShares.Shares Shares(long?[] cpuAtReadings, params Sample[] samples)
    {
        var log = ThreadCpuLog.Of(cpuAtReadings.Select((cpu, i) => (i * 20L, cpu is { } c ? new[] { (Tid, c) } : [])).ToArray());
        log.Threads.TryGetValue(Tid, out var thread);
        return CpuTimeShares.Of(log.Ticks, thread, samples);
    }

    // One sample per ms from start (exclusive) on, each standing for 1 ms.
    private static Sample[] Samples(int start, int count, bool managed = true) =>
        Enumerable.Range(1, count).Select(i => new Sample(start + i, 1, managed)).ToArray();

    [Fact]
    public void ThreadThatRanAllTheTimeKeepsItsSamples()
    {
        var shares = Shares([0, 20, 40], Samples(0, 40));
        Assert.All(shares.Nanos, n => Assert.Equal(1, n, 6));
        Assert.Equal(0, shares.Unsampled);
        Assert.Equal(0, shares.Uncorrected);
    }

    [Fact]
    public void ThreadThatWaitedForACoreGetsOnlyTheTimeItRan()
    {
        // Sampled as running managed code for 20 ms, on a CPU for 5 of them: three threads shared the core.
        var shares = Shares([100, 105], Samples(0, 20));
        Assert.Equal(5, shares.Nanos.Sum(), 6);
        Assert.All(shares.Nanos, n => Assert.Equal(0.25, n, 6));
    }

    [Fact]
    public void ThreadThatOnlyWaitedHasNoTime()
    {
        // The finalizer thread: sampled in managed code all the time, and the OS counted nothing for it.
        var shares = Shares([3, 3, 3], Samples(0, 40));
        Assert.Equal(0, shares.Nanos.Sum());
        Assert.Equal(0, shares.Unsampled);
    }

    [Fact]
    public void TimeBeyondTheManagedSamplesGoesToTheOnesOutsideManagedCode()
    {
        // 10 ms in managed code and 10 ms in native code under a P/Invoke: the thread ran for all 20.
        var busy = Shares([0, 20], [.. Samples(0, 10), .. Samples(10, 10, managed: false)]);
        Assert.Equal(10, busy.Nanos[..10].Sum(), 6);
        Assert.Equal(10, busy.Nanos[10..].Sum(), 6);
        // The same samples where the thread ran for 10 ms only: outside managed code it waited.
        var waited = Shares([0, 10], [.. Samples(0, 10), .. Samples(10, 10, managed: false)]);
        Assert.Equal(10, waited.Nanos[..10].Sum(), 6);
        Assert.Equal(0, waited.Nanos[10..].Sum(), 6);
    }

    [Fact]
    public void TimeBeyondAllSamplesStretchesThem()
    {
        // The runtime took no sample for a while (a GC on this thread): the samples around it stand for that time too.
        var shares = Shares([0, 15], Samples(0, 10));
        Assert.Equal(15, shares.Nanos.Sum(), 6);
        Assert.All(shares.Nanos, n => Assert.Equal(1.5, n, 6));
    }

    [Fact]
    public void TimeWithoutAnySampleIsKeptApart()
    {
        // A thread of the runtime (the JIT's, a GC's): never sampled, and it used 7 ms.
        var shares = Shares([0, 4, 7]);
        Assert.Equal(7, shares.Unsampled);
        // A sampled thread, in a stretch without samples.
        var later = Shares([0, 10, 16], Samples(0, 10));
        Assert.Equal(10, later.Nanos.Sum(), 6);
        Assert.Equal(6, later.Unsampled);
    }

    [Fact]
    public void ThreadThatBeganDuringTheRecordingStartsAtZero()
    {
        // Not there at the first two readings; at the third it has used 12 ms, all of them since it began.
        var shares = Shares([null, null, 12], Samples(22, 15));
        Assert.Equal(12, shares.Nanos.Sum(), 6);
        Assert.Equal(0, shares.Uncorrected);
    }

    [Fact]
    public void TheEndOfAThreadThatNobodyReadStaysAsSampled()
    {
        // There for two readings, gone at the third: what it used after the second is not known.
        var shares = Shares([0, 20, null], Samples(0, 30));
        Assert.Equal(30, shares.Nanos.Sum(), 6);
        Assert.Equal(10, shares.Uncorrected, 6);
    }

    [Fact]
    public void ThreadThatNoReadingHadStaysAsSampled()
    {
        var shares = Shares([null, null], [.. Samples(0, 8), .. Samples(8, 4, managed: false)]);
        Assert.Equal(8, shares.Nanos.Sum(), 6);
        Assert.Equal(8, shares.Uncorrected, 6);
    }

    [Fact]
    public void ReadingsKeepOnlyWhatChanged()
    {
        var log = ThreadCpuLog.Of((0, [(1, 5), (2, 9)]), (20, [(1, 5), (2, 11)]), (40, [(1, 5)]), (60, [(1, 5)]));
        Assert.Equal([(0, 5L)], log.Threads[1].Values);
        Assert.Equal([(0, 9L), (1, 11L), (2, ThreadCpuLog.Gone)], log.Threads[2].Values);
        Assert.Equal(4, log.Ticks.Count);
    }
}
