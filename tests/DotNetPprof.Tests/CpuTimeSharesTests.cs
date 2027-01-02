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
    private static CpuTimeShares.Shares Shares(long?[] cpuAtReadings, params Sample[] samples) =>
        Shares(cpuAtReadings.Select((cpu, i) => (i * 20L, cpu)).ToArray(), samples);

    private static CpuTimeShares.Shares Shares((long At, long? Cpu)[] readings, params Sample[] samples)
    {
        var log = ThreadCpuLog.Of(readings.Select(r => (r.At, r.Cpu is { } c ? new[] { (Tid, c) } : [])).ToArray());
        log.Threads.TryGetValue(Tid, out var thread);
        return CpuTimeShares.Of(log.Ticks, thread, samples, reach: 100, nanosPerTick: 1);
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
        // A sampled thread that goes on for long after its last sample: the samples take the time that began near
        // them (reach: 100 ms), a quarter more than they have, and the rest is nobody's.
        var later = Shares([(0, 0), (10, 10), (60, 16), (110, 22), (160, 28), (210, 34), (260, 40)], Samples(0, 10));
        Assert.Equal(10 + 2.5, later.Nanos.Sum(), 6);
        Assert.Equal(15.5 + 12, later.Unsampled, 6);
    }

    [Fact]
    public void SamplesTakeTheTimeInWhichTheThreadWasNotSampled()
    {
        // 20 ms between two readings, 10 ms of CPU time, and samples for 2 ms only: the runtime did not sample the
        // thread for the rest (a GC), and what it used then was used around the samples.
        var gap = Shares([0, 10], Samples(0, 2));
        Assert.Equal(10, gap.Nanos.Sum(), 6);
        Assert.Equal(0, gap.Unsampled, 6);
        // Sampled all along, in a wait but for 2 ms: where the other CPU time went, the samples do not say.
        var wait = Enumerable.Range(3, 18).Select(i => new Sample(i, 1, Managed: false, Waits: true)).ToArray();
        var sampled = Shares([0, 10], [.. Samples(0, 2), .. wait]);
        Assert.Equal(2.5, sampled.Nanos.Sum(), 6);
        Assert.Equal(7.5, sampled.Unsampled, 6);
    }

    [Fact]
    public void AWaitOfTheRuntimeGetsNoTime()
    {
        // A request on a thread-pool thread: 2 ms of managed code, 1 ms in native code, then the wait for the next one.
        var wait = Enumerable.Range(4, 17).Select(i => new Sample(i, 1, Managed: false, Waits: true)).ToArray();
        var shares = Shares([0, 3], [.. Samples(0, 2), new Sample(3, 1, false), .. wait]);
        Assert.Equal(2, shares.Nanos[..2].Sum(), 6);
        Assert.Equal(1, shares.Nanos[2], 6);
        Assert.Equal(0, shares.Nanos[3..].Sum());
        // CPU time of a thread that was only ever sampled waiting: it worked between the samples, where is not known.
        var onlyWaits = Shares([0, 4], wait);
        Assert.Equal(0, onlyWaits.Nanos.Sum());
        Assert.Equal(4, onlyWaits.Unsampled, 6);
    }

    [Fact]
    public void TimeBetweenReadingsWithoutASampleWaitsForTheNextSamples()
    {
        // Twelve busy threads on four cores: the runtime samples each one every 60 ms or so, the CPU time is read
        // every 20 ms. The time of the readings in between belongs to the sample that follows, not to nobody.
        var shares = Shares([0, 7, 14, 21, 28, 35, 42], new Sample(50, 60, true), new Sample(110, 60, true));
        Assert.Equal(0, shares.Unsampled);
        Assert.Equal(21, shares.Nanos[0], 6);
        Assert.Equal(21, shares.Nanos[1], 6);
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
    public void AThreadThatCouldNotBeReadAtFirstDoesNotStartAtZero()
    {
        // 5 s of CPU time 20 ms after the first reading: it was there before. It counts from the reading that has it.
        const long Ms = 1_000_000;
        var log = ThreadCpuLog.Of((0, []), (20 * Ms, [(1, 5000 * Ms)]), (40 * Ms, [(1, 5020 * Ms)]));
        var shares = CpuTimeShares.Of(log.Ticks, log.Threads[1], [], 1000 * Ms, nanosPerTick: 1);
        Assert.Equal(20.0 * Ms, shares.Unsampled, 6);
    }

    [Fact]
    public void AReadingThatFailedLeavesItsSamplesToTheNextOne()
    {
        // All the samples are from before the failed reading, and the CPU time of the gap is theirs.
        var shares = Shares([5000, ThreadCpuLog.Unread, 5020], Samples(0, 20));
        Assert.Equal(20, shares.Nanos.Sum(), 6);
        Assert.Equal((0, 0), (shares.Unsampled, shares.Uncorrected));
        // Two in a row, and samples on both sides of them.
        shares = Shares([5000, ThreadCpuLog.Unread, ThreadCpuLog.Unread, 5030, 5050], [.. Samples(0, 10), .. Samples(40, 40)]);
        Assert.Equal(50, shares.Nanos.Sum(), 6);
        Assert.Equal(30, shares.Nanos[..30].Sum(), 6);
        // A single sample: it takes the CPU time between the two readings that did not fail.
        shares = Shares([5000, ThreadCpuLog.Unread, 5040], new Sample(5, 10, true));
        Assert.Equal((40.0, 0.0), (shares.Nanos.Sum(), shares.Unsampled));
        // Nothing used: the samples have no time then either.
        Assert.Equal(0, Shares([5000, ThreadCpuLog.Unread, 5000], Samples(0, 20)).Nanos.Sum());
    }

    [Fact]
    public void AThreadWhoseLastReadingsFailedStaysAsSampled()
    {
        var shares = Shares([0, 20, ThreadCpuLog.Unread], Samples(0, 40));
        Assert.Equal((40.0, 20.0), (shares.Nanos.Sum(), shares.Uncorrected));
        shares = Shares([0, 20, ThreadCpuLog.Unread, null], Samples(0, 50));
        Assert.Equal((50.0, 30.0), (shares.Nanos.Sum(), shares.Uncorrected));
    }

    [Fact]
    public void AThreadWhoseFirstReadingFailedDoesNotStartAtZero()
    {
        // It was there before the recording: what of the 15 ms is from before nobody knows.
        var shares = Shares([ThreadCpuLog.Unread, 15, 35], Samples(0, 40));
        Assert.Equal((40.0, 20.0), (shares.Nanos.Sum(), shares.Uncorrected));
        // One that began during the recording does, also when its first reading failed.
        shares = Shares([null, ThreadCpuLog.Unread, 30], Samples(10, 30));
        Assert.Equal((30.0, 0.0), (shares.Nanos.Sum(), shares.Uncorrected));
    }

    [Theory]
    [InlineData(15)] // more than the thread before it had
    [InlineData(5)]
    public void AThreadThatGetsTheIdOfOneThatEndedStartsAtZero(long used)
    {
        var shares = Shares([10, null, used], Samples(25, (int)used));
        Assert.Equal(used, shares.Nanos.Sum(), 6);
        Assert.Equal(0, shares.Uncorrected);
    }

    [Fact]
    public void TimeThatWaitsForSamplesIsNotTheNextThreadsWithTheSameId()
    {
        // The first thread used 20 ms without a sample and ended. The second one has 15 ms, and samples for all of it.
        var shares = Shares([0, 20, null, 15], Samples(45, 15));
        Assert.Equal((15.0, 20.0), (shares.Nanos.Sum(), shares.Unsampled));
        // With samples right before, the first one's time goes back to them as far as it can, and nothing to the second.
        shares = Shares([0, 20, 30, null, 15], [.. Samples(0, 20), .. Samples(65, 15)]);
        Assert.Equal(15, shares.Nanos[20..].Sum(), 6);
        Assert.Equal(30, shares.Nanos[..20].Sum() + shares.Unsampled, 6);
        // What the second one used without a sample does not go back to the samples of the first.
        shares = Shares([0, 20, null, 15], Samples(0, 20));
        Assert.Equal((20.0, 15.0), (shares.Nanos.Sum(), shares.Unsampled));
    }

    [Theory]
    [InlineData(true)]  // the reading at which the first one was gone failed
    [InlineData(false)] // or both were there, one reading after the other
    public void AnIdThatIsUsedAgainBetweenTwoReadingsIsAnotherThread(bool failed)
    {
        // The first thread had 5 s and used 20 ms more without a sample. The second one has 15 ms, and samples for all of it.
        var shares = failed ? Shares([5000, 5020, ThreadCpuLog.Unread, 15], Samples(45, 15)) : Shares([5000, 5020, 15], Samples(25, 15));
        Assert.Equal((15.0, 20.0, 0.0), (shares.Nanos.Sum(), shares.Unsampled, shares.Uncorrected));
        // And it goes on from there.
        shares = failed ? Shares([5000, 5020, ThreadCpuLog.Unread, 15, 35], Samples(45, 35)) : Shares([5000, 5020, 15, 35], Samples(25, 35));
        Assert.Equal(35, shares.Nanos.Sum(), 6);
        // The first one's time stays near the samples that it had, and the second one's does not go there.
        shares = failed ? Shares([0, 20, ThreadCpuLog.Unread, 15], Samples(0, 20)) : Shares([0, 20, 15], Samples(0, 20));
        Assert.Equal((20.0, 15.0), (shares.Nanos.Sum(), shares.Unsampled));
    }

    [Fact]
    public void AReadingThatFailedIsSpreadByTheTimeBetweenTheReadings()
    {
        // One core of two all the time, and the readings get further apart.
        var log = ThreadCpuLog.Of((0, [(1, 0)]), (20, [(1, 20)]), (40, [(1, 40)]), (60, [(1, ThreadCpuLog.Unread)]), (260, [(1, 260)]));
        Assert.DoesNotContain(true, CpuTimeShares.ShortOfCores(log.Ticks, log.Threads.Values, [(log.Threads[1], Samples(0, 260))], 2, nanosPerTick: 1));
    }

    [Fact]
    public void AThreadWithMoreTimeThanSinceItsIdWasFreeIsNotNew()
    {
        const long Ms = 1_000_000;
        var log = ThreadCpuLog.Of((0, [(1, 0)]), (1000 * Ms, [(1, 10 * Ms)]), (1020 * Ms, []), (1040 * Ms, [(1, 500 * Ms)]), (1060 * Ms, [(1, 520 * Ms)]));
        Assert.Equal(30.0 * Ms, CpuTimeShares.Of(log.Ticks, log.Threads[1], [], 1000 * Ms, nanosPerTick: 1).Unsampled, 6);
    }

    [Fact]
    public void AReadingThatFailedDoesNotLookLikeBusyCores()
    {
        // One core of two, all the time. The time of the gap is not all in the reading after it.
        long[] cpu = [0, 20, 40, ThreadCpuLog.Unread, ThreadCpuLog.Unread, ThreadCpuLog.Unread, 120, 140];
        Assert.DoesNotContain(true, ShortOfCores(2, [cpu], Samples(0, 140)).Short);
    }

    [Fact]
    public void AThreadWhoseTimeCannotBeReadIsNotGone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "/proc");
        var tid = ProfilerThreads.CurrentId();
        using var source = new LinuxThreadCpu(Environment.ProcessId) { FailingThread = tid };
        var nanos = new Dictionary<int, long>();
        source.Read(nanos);
        Assert.Equal(ThreadCpuLog.Unread, nanos[tid]);
        Assert.True(nanos.Values.Count(n => n >= 0) > 0);
        source.FailingThread = 0;
        source.Read(nanos);
        Assert.True(nanos[tid] > 0);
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

    // Readings every 20 ms of several threads (CPU time so far), and the samples of each.
    private static (bool[] Short, ThreadCpuLog Log) ShortOfCores(int cores, long[][] cpuOfThreads, params Sample[][] samples)
    {
        var log = ThreadCpuLog.Of(Enumerable.Range(0, cpuOfThreads[0].Length)
            .Select(r => (r * 20L, cpuOfThreads.Select((cpu, t) => (t + 1, cpu[r])).ToArray())).ToArray());
        var sampled = samples.Select((s, t) => ((ThreadCpu?)log.Threads[t + 1], s));
        return (CpuTimeShares.ShortOfCores(log.Ticks, log.Threads.Values, sampled, cores, nanosPerTick: 1), log);
    }

    [Fact]
    public void ThreadsThatUseAllTheCoresAreShortOfThem()
    {
        // Two cores, four threads that each got half of the time.
        long[] half = [0, 10, 20, 30, 40, 50];
        var (shortOf, log) = ShortOfCores(2, [half, half, half, half], Samples(0, 100), Samples(0, 100), Samples(0, 100), Samples(0, 100));
        Assert.All(shortOf.Skip(1), Assert.True);
        // A thread that ran half of the time it was sampled in: its CPU time is right, where it used it is less so.
        var shares = CpuTimeShares.Of(log.Ticks, log.Threads[1], Samples(0, 100), reach: 100, nanosPerTick: 1, shortOf);
        Assert.Equal(50, shares.Nanos.Sum(), 6);
        Assert.Equal(0, shares.Contested);
        long[] third = [0, 6, 12, 18, 24, 30];
        (shortOf, log) = ShortOfCores(1, [third, third, third], Samples(0, 100), Samples(0, 100), Samples(0, 100));
        shares = CpuTimeShares.Of(log.Ticks, log.Threads[1], Samples(0, 100), reach: 100, nanosPerTick: 1, shortOf);
        Assert.Equal(30, shares.Nanos.Sum(), 6);
        Assert.Equal(30, shares.Contested, 6);
    }

    [Fact]
    public void ThreadsWithCoresToSpareAreNotShortOfThem()
    {
        // Eight cores, one busy thread, and one in a native call that blocks most of the time.
        long[] busy = [0, 20, 40, 60, 80, 100], blocked = [0, 2, 4, 6, 8, 10];
        var mixed = Enumerable.Range(0, 5).SelectMany(r => Samples(r * 20, 2).Concat(Samples(r * 20 + 2, 18, managed: false))).ToArray();
        var (shortOf, log) = ShortOfCores(8, [busy, blocked], Samples(0, 100), mixed);
        Assert.All(shortOf, Assert.False);
        var shares = CpuTimeShares.Of(log.Ticks, log.Threads[2], mixed, reach: 100, nanosPerTick: 1, shortOf);
        Assert.Equal(0, shares.Contested);
        Assert.Equal(10, mixed.Zip(shares.Nanos).Where(x => x.First.Managed).Sum(x => x.Second), 6);
    }

    [Fact]
    public void ThreadsInManagedCodeThatGetLittleTimeTellThatOthersHaveTheCores()
    {
        // Eight cores, but another process has them: the thread ran 5 ms of every 20 it was in managed code.
        var (shortOf, _) = ShortOfCores(8, [[0, 5, 10, 15, 20, 25]], Samples(0, 100));
        Assert.All(shortOf.Skip(1), Assert.True);
    }

    [Theory]
    [InlineData("System.Threading.Thread.PollGC()", true)]
    [InlineData("System.Threading.Thread.<PollGC>g__PollGCWorker|70_0()", true)]
    [InlineData("System.Threading.Thread.Sleep(int32)", false)]
    [InlineData("MyApp.Thread.PollGC()", false)]
    public void TheRuntimesSafePointPollIsNotWhereTheThreadWas(string method, bool poll) => Assert.Equal(poll, ProfileConverter.IsSafePointPoll(method));

    [Theory]
    [InlineData("System.Threading.WaitHandle.WaitOneNoCheck(int32,bool,class System.Object,value class WaitHandleWaitSourceMap)", true)]
    [InlineData("System.Threading.Monitor.Wait(class System.Object,int32)", true)]
    [InlineData("System.Threading.Thread.Sleep(int32)", true)]
    [InlineData("System.Threading.Thread.Join(int32)", true)]
    [InlineData("System.Threading.LowLevelLifoSemaphore.WaitForSignal(int32)", true)]
    [InlineData("Interop+Sys.WaitForSocketEvents(int,value class SocketEvent*,int32*)", true)]
    [InlineData("Interop+Kernel32.GetQueuedCompletionStatusEx(int,value class OVERLAPPED_ENTRY*,int32,int32&,int32,bool)", true)]
    // Native code that runs: a P/Invoke of the app or of a library, whatever its name.
    [InlineData("Interop+BCrypt.BCryptHash(unsigned int,unsigned int8*,int32,unsigned int8*,int32,unsigned int8*,int32)", false)]
    [InlineData("MyApp.Native.WaitAndCompute(int32)", false)]
    [InlineData("System.Security.Cryptography.SHA256.HashData(value class System.ReadOnlySpan`1<unsigned int8>)", false)]
    [InlineData("System.Threading.Thread.StartCallback()", false)]
    [InlineData("", false)]
    public void OnlyTheRuntimesOwnWaitsCountAsWaits(string method, bool waits) => Assert.Equal(waits, RuntimeWaits.Is(method));
}
