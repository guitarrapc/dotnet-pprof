using System.Diagnostics;
using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using static DotNetPprof.Native.Sampling.Linux.PerfEventSource;

namespace DotNetPprof.Tests;

/// <summary>
/// The records of the ring buffers, as the kernel writes them (include/uapi/linux/perf_event.h), from several buffers
/// and several drains; and losses that the real kernel reports.
/// </summary>
[Collection(nameof(LifecycleState))]
public sealed class PerfRecordTests
{
    private const uint Lost = 2, Throttle = 5, Sample = 9, Switch = 14;
    private const ushort Out = 0x2000, Preempted = 0x2000 | 0x4000, Kernel = 1, User = 2;

    private static byte[] Bytes(params ReadOnlySpan<ulong> words) => MemoryMarshal.AsBytes(words).ToArray();
    private static ulong Id(int tid, int? pid = null) => (uint)(pid ?? Environment.ProcessId) | (ulong)tid << 32;

    private static (uint, ushort, byte[]) Taken(ulong time, int tid, ushort misc = User, int? pid = null) =>
        (Sample, misc, Bytes(0x1000, Id(tid, pid), time, 3, unchecked((ulong)-512), 0x1000, 0x2000));
    private static (uint, ushort, byte[]) Switched(ulong time, int tid, ushort misc, int? pid = null) => (Switch, misc, Bytes(Id(tid, pid), time));
    private static (uint, ushort, byte[])[] Leaves(ulong time, int tid, ushort misc = Out) => [Taken(time, tid), Switched(time, tid, misc)];
    private static (uint, ushort, byte[]) Dropped(ulong time, ulong count) => (Lost, 0, Bytes(7, count, Id(1), time));

    private static PerfEventSource Source(PerfMode mode, Func<int, bool>? alive = null)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        var source = new PerfEventSource(1_000, 64, null, mode, withPreempted: mode == PerfMode.OffCpu) { IsAlive = alive ?? (_ => true) };
        source.OpenWindow(100);
        source.CloseWindow(200);
        return source;
    }

    private static (long Samples, long Value, long Records, long Lost, long Discarded) Counts(SampleSet s) =>
        (s.Samples, s.Stacks.Sum(x => x.Value), s.Records, s.Lost, s.Discarded);

    [Fact]
    public void CpuSamplesCountByTheirOwnTime()
    {
        using var source = Source(PerfMode.Cpu);
        source.TestDrain(ulong.MaxValue, 300,
            (0, [Taken(99, 1), Taken(100, 1), Taken(150, 2, Kernel), Taken(150, 2, pid: 1), (Throttle, 0, Bytes(160, 1, 1)), Taken(201, 1)]),
            (1, [(Throttle, 0, Bytes(90, 1, 1)), Taken(200, 1), (Throttle, 0, Bytes(210, 1, 1))]));
        var set = source.Stop();
        Assert.Equal((3, 3_000, 3, 0, 0), Counts(set));
        Assert.Equal(1, set.Throttled);
        // The context mark of the chain is no frame, and the kernel is one.
        Assert.Contains(set.Stacks, s => s.Tid == 1 && s.Stack.SequenceEqual([0x1000UL, 0x2000UL]));
        Assert.Contains(set.Stacks, s => s.Tid == 2 && s.Stack.SequenceEqual([SampleSet.KernelFrame, 0x1000UL, 0x2000UL]));
        Assert.Contains(set.Notes, n => n.Kind == QualityIssueKind.ChildProcessesExcluded && n.Message.StartsWith("1 ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(90, 150, 0)] // the buffer took records again before the start: the report only came later
    [InlineData(110, 150, 4)]
    [InlineData(110, 250, 4)] // reported after the end, lost inside
    [InlineData(90, 95, 0)]
    public void LossIsDatedByWhenTheBufferWasFull(ulong published, ulong reported, long lost)
    {
        using var source = Source(PerfMode.Cpu);
        source.TestDrain(published - 1, published, (0, [Taken(80, 1)]));
        source.TestDrain(ulong.MaxValue, 300, (0, [Dropped(reported, 4), Taken(reported, 1)]));
        Assert.Equal(lost, source.Stop().Lost);
    }

    [Fact]
    public void LossAfterTheEndIsNotOfTheRecording()
    {
        using var source = Source(PerfMode.Cpu);
        source.TestDrain(ulong.MaxValue, 300, (0, [Taken(150, 1), Taken(205, 1), Dropped(210, 4), Taken(210, 1)]), (1, [Taken(150, 1)]));
        Assert.Equal((2, 2_000, 2, 0, 0), Counts(source.Stop()));
    }

    [Fact]
    public void LossDropsOnlyTheWaitsItCanHaveEnded()
    {
        using var source = Source(PerfMode.OffCpu);
        source.TestDrain(125, 130, (0, Leaves(110, 2)), (1, Leaves(105, 5, Preempted)));
        // Buffer 0 was full until 130. Thread 4 left after that; thread 3 with the very record that brought the report.
        source.TestDrain(ulong.MaxValue, 300,
            (0, [Dropped(180, 5), .. Leaves(180, 3), Switched(190, 3, 0)]),
            (1, [.. Leaves(140, 4), Switched(170, 4, 0), Switched(175, 2, 0)]));
        var block = source.Stop();
        Assert.Equal((2, 40, 11, 5, 1), Counts(block));
        Assert.Equal((2, 40, 11, 5, 2), Counts(source.AllOffCpu!)); // the preempted one too
    }

    [Fact]
    public void LossIsOlderThanTheRecordThatReportsIt()
    {
        using var source = Source(PerfMode.OffCpu);
        source.TestDrain(ulong.MaxValue, 300, (0, [.. Leaves(110, 2), Dropped(180, 5), .. Leaves(180, 3), Switched(190, 3, 0), Switched(195, 2, 0)]));
        Assert.Equal((1, 10, 6, 5, 1), Counts(source.Stop()));
    }

    [Fact]
    public void SwitchesPairAcrossBuffersAndDrains()
    {
        using var source = Source(PerfMode.OffCpu);
        source.TestDrain(120, 121, (0, Leaves(110, 2)), (1, [Switched(125, 2, 0), .. Leaves(126, 2, Preempted)]));
        source.TestDrain(ulong.MaxValue, 300, (0, [Switched(136, 2, 0), .. Leaves(90, 3), .. Leaves(190, 6), Switched(112, 9, 0, pid: 1)]), (1, [Switched(105, 3, 0)]));
        Assert.Equal((3, 15 + 5 + 10, 9, 0, 0), Counts(source.Stop()));
        Assert.Equal((4, 15 + 10 + 5 + 10, 9, 0, 0), Counts(source.AllOffCpu!));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)] // it ended, before the start for all that is known
    public void WaitOverTheWholeRecordingIsLeftOutAudibly(bool alive, long discarded)
    {
        using var source = Source(PerfMode.OffCpu, _ => alive);
        source.TestDrain(80, 81, (0, Leaves(50, 2)));
        source.TestDrain(ulong.MaxValue, 300, (0, [Dropped(90, 1), .. Leaves(110, 1), Switched(120, 1, 0)]));
        Assert.Equal((1, 10, 3, 0, discarded), Counts(source.Stop()));
        Assert.Equal(discarded, source.AllOffCpu!.Discarded);
    }

    [Fact]
    public void WaitThatEndsAfterTheRecordingIsLeftOutAudibly()
    {
        using var source = Source(PerfMode.OffCpu, _ => false);
        source.TestDrain(80, 81, (0, Leaves(50, 2)));
        source.TestDrain(ulong.MaxValue, 300, (0, [Dropped(90, 1), Switched(250, 2, 0)]));
        Assert.Equal(1, source.Stop().Discarded);
        Assert.Equal(1, source.AllOffCpu!.Discarded);
    }

    /// <summary>A burst while the reader is held up, and then nothing: the kernel has no record to report the loss with.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // as on a kernel before 6.0, which has no count
    public async Task LossAtTheEndIsSeen(bool readLost)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var scans = 0;
        void Hold()
        {
            // The first scan is the start's.
            if (Interlocked.Increment(ref scans) != 2) return;
            held.Set();
            release.Wait();
        }
        var burn = false;
        var burner = new Thread(() =>
        {
            while (!Volatile.Read(ref burn)) Thread.Sleep(1);
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 300) { }
        });
        burner.Start();
        using var source = new PerfEventSource(50_000, 1, Hold) { ReadLost = readLost };
        try { source.Start(); }
        catch (ProfilerUnavailableException e)
        {
            Volatile.Write(ref burn, true);
            Assert.Skip(e.Message);
        }
        held.Wait(TestContext.Current.CancellationToken);
        Volatile.Write(ref burn, true);
        burner.Join();
        var stopping = Task.Run(source.Stop, TestContext.Current.CancellationToken);
        Thread.Sleep(100); // it is asked to stop: the next drain is the last one
        release.Set();
        var set = await stopping;
        // A shorter record may have fitted, and told of the ones lost before it: not of all.
        Assert.True(source.UnreportedLoss > 0 && set.Lost >= source.UnreportedLoss, $"records={set.Records} lost={set.Lost} unreported={source.UnreportedLoss}");
        if (source.ReadLost) Assert.True(set.LossRatio > 0.5, $"{set.LossRatio:P1} lost"); // some thousand samples, a buffer for tens
    }

    [Fact]
    public void QuietRecordingLosesNothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        using var source = new PerfEventSource(1_000_000, 64, null);
        try { source.Start(); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 200) { }
        var set = source.Stop();
        Assert.True(set.Records > 0);
        Assert.Equal(0, set.Lost);
    }
}
