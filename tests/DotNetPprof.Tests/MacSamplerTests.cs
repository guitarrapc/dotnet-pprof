using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.MacOS;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>Which stack gets which CPU time (every OS: no sampler runs).</summary>
public class MacCpuSourceTests
{
    private const uint Sample = MacCpuSource.Running, Waits = 0;
    private readonly MacCpuSource _source = new(1_000_000);
    private readonly SampleSet _set;

    public MacCpuSourceTests() => _set = _source.Window(10, 1000, newest: 7, null, (7, 0));

    private long Value(params ulong[] stack) => _set.Stacks.Where(s => s.Stack.AsSpan().SequenceEqual(stack)).Sum(s => s.Value);

    [Fact]
    public void The_samples_between_two_waits_share_the_CPU_time_equally()
    {
        _source.Window(10, 1000, newest: 7, null, (7, 50_000));
        _source.Take(Waits, 7, 1, 40_000, []);             // before the window
        _source.Take(Sample, 7, 20, 150_000, [1, 2]);
        _source.Take(Sample, 7, 30, 350_000, [3, 2]);
        _source.Take(Sample, 7, 35, 350_010, [9, 2]);      // it waited for a core and ran no further: not one more
        _source.Take(Waits, 7, 40, 450_000, []);
        _source.Take(Waits, 7, 50, 460_000, []);           // ran for 10 us and waits again: kept ...
        _source.Take(Sample, 7, 60, 480_000, [4, 2]);      // ... for the next sample, with its own 20
        _source.Take(MacCpuSource.Ended, 7, 70, 480_000, []);
        Assert.Equal((200_000, 200_000, 30_000, 0), (Value(1, 2), Value(3, 2), Value(4, 2), Value(9, 2)));
        Assert.Equal(3, _set.Samples);
    }

    [Fact]
    public void Work_that_goes_on_is_shared_in_groups()
    {
        for (var i = 1; i <= MacCpuSource.GroupSamples; i++) _source.Take(Sample, 7, 10 + i, (ulong)i * 100_000, [1]);
        _source.Take(Sample, 7, 100, MacCpuSource.GroupSamples * 100_000 + 1_000_000, [2]); // the time between: half to each group
        _source.Take(Waits, 7, 110, MacCpuSource.GroupSamples * 100_000 + 1_000_000, []);
        Assert.Equal((MacCpuSource.GroupSamples * 100_000 + 500_000, 500_000), (Value(1), Value(2)));
    }

    [Fact]
    public void Records_outside_the_window_count_nothing()
    {
        _source.Window(10, 1000, newest: 7, null, (7, 100));
        _source.Take(Sample, 7, 5, 90, [1]);
        _source.Take(Sample, 7, 20, 300, [2]);
        _source.Take(Sample, 7, 1001, 900, [3]);
        Assert.Equal(200, _set.Stacks.Sum(s => s.Value));
        Assert.Equal(200, Value(2));
    }

    [Fact]
    public void A_thread_that_is_first_seen_in_the_window_has_only_the_time_since_it_opened()
    {
        _source.Window(10, 1_000_000_000, newest: 9, 25, (7, 5_000_000_000), (8, 5_000_000_000));
        _source.Take(Sample, 7, 20, 5_000_300_000, [1]);
        // The loop took it just before the window's own look, and wrote it as in the window: nothing, and the next one is right.
        _source.Take(Sample, 8, 20, 4_999_900_000, [2]);
        _source.Take(Sample, 8, 30, 5_000_200_000, [3]);
        // There as the window opened, but its time could not be read: it counts from its first record on.
        _source.Take(Sample, 9, 20, 3_000_000_000, [4]);
        _source.Take(Waits, 9, 30, 3_000_100_000, []);
        // Began in the window: all of its time.
        _source.Take(Sample, 10, 1_000_000, 400_000, [5]);
        foreach (var tid in new ulong[] { 7, 8, 9, 10 }) _source.Take(MacCpuSource.Ended, tid, 2_000_000, 0, []);
        Assert.Equal((300_000, 200_000, 100_000, 400_000), (Value(1), Value(3), Value(4), Value(5)));
    }

    [Fact]
    public void A_thread_that_ended_right_before_the_window_opened_has_no_time()
    {
        // It was the newest one, so its id is higher than every one of the list, which no longer has it.
        _source.Window(10_000, 1_000_000_000, newest: 9);
        _source.Take(Waits, 10, 5, 500_000_000, []);
        _source.Take(MacCpuSource.Ended, 10, 30_000_000, 500_000_000, []);
        Assert.Equal(0, _set.Stacks.Sum(s => s.Value));
    }

    // The window opens at 10 ms, and its list of the threads is there only at 14 ms.
    private void LateList() => _source.Window(10_000_000, 100_000_000, newest: 9, listedAt: 14_000_000);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_thread_that_ended_before_the_list_was_there_has_no_time_from_before(bool seenBefore)
    {
        LateList();
        if (seenBefore) _source.Take(Waits, 10, 5_000_000, 1_000_000, []);
        _source.Take(Sample, 10, 13_000_000, 2_000_000, [1]);
        _source.Take(MacCpuSource.Ended, 10, 20_000_000, 2_000_000, []);
        Assert.InRange(_set.Stacks.Sum(s => s.Value), 0, 1_000_000); // 1 ms of it is of the window, at the most
    }

    [Fact]
    public void A_thread_that_was_seen_before_the_window_is_not_new()
    {
        _source.Window(10_000_000, 100_000_000, newest: 9);
        _source.Take(Waits, 10, 5_000_000, 1_000_000, []);
        _source.Take(Sample, 10, 13_000_000, 2_000_000, [1]);
        _source.Take(MacCpuSource.Ended, 10, 14_000_000, 2_000_000, []);
        Assert.InRange(_set.Stacks.Sum(s => s.Value), 0, 1_000_000);
    }

    [Fact]
    public void A_record_that_was_written_late_does_not_make_a_thread_new()
    {
        // The loop looked at the thread at 9 ms, and lost its core before it wrote the record.
        LateList();
        _source.Take(Waits, 10, 15_000_000, 8_000_000, [9_000_000]);
        _source.Take(MacCpuSource.Ended, 10, 20_000_000, 8_000_000, []);
        Assert.Equal(0, _set.Stacks.Sum(s => s.Value));
    }

    [Fact]
    public void A_thread_that_began_while_the_list_was_taken_has_all_its_time()
    {
        LateList();
        _source.Take(Sample, 10, 13_000_000, 500_000, [1]);
        _source.Take(Sample, 10, 16_000_000, 3_000_000, [2]);
        _source.Take(Waits, 10, 17_000_000, 3_500_000, [16_500_000]);
        _source.Take(MacCpuSource.Ended, 10, 20_000_000, 3_500_000, []);
        Assert.Equal((1_750_000, 1_750_000), (Value(1), Value(2)));
        Assert.Equal(2, _set.Samples);
    }

    [Fact]
    public void Each_stack_from_before_the_list_keeps_the_time_between_its_own_waits()
    {
        LateList();
        _source.Take(Sample, 10, 12_000_000, 500_000, [1]);
        _source.Take(Waits, 10, 12_500_000, 800_000, [12_400_000]);
        _source.Take(MacCpuSource.Running | 2, 10, 13_000_000, 1_000_000, [2, 3]); // its callers are missing
        _source.Take(Waits, 10, 13_500_000, 1_400_000, [13_400_000]);
        _source.Take(Waits, 10, 16_000_000, 1_500_000, [15_000_000]); // only this one tells that it was there after the list
        _source.Take(MacCpuSource.Ended, 10, 20_000_000, 1_500_000, []);
        Assert.Equal((800_000, 600_000, 100_000), (Value(1), Value(2, 3, SampleSet.TruncatedFrame), Value(SampleSet.WithoutSampleFrame)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_a_thread_used_between_two_records_in_the_window_counts_also_if_it_ended_before_the_list(bool seenBefore)
    {
        // How much of the first 2 ms is from before the window nobody knows. The rest is not.
        LateList();
        if (seenBefore) _source.Take(Waits, 10, 5_000_000, 1_000_000, []);
        _source.Take(Waits, 10, 10_500_000, 1_500_000, [9_000_000]); // looked at before the window
        _source.Take(Sample, 10, 12_000_000, 2_000_000, [1]);
        _source.Take(Sample, 10, 13_000_000, 2_600_000, [2]);
        _source.Take(MacCpuSource.Ended, 10, 20_000_000, 2_600_000, []);
        Assert.Equal((300_000, 300_000), (Value(1), Value(2)));
    }

    [Fact]
    public void A_record_after_the_window_tells_too_that_the_thread_began_in_it()
    {
        LateList();
        _source.Take(Sample, 10, 13_000_000, 500_000, [1]);
        _source.Take(Sample, 10, 101_000_000, 3_000_000, [2]);
        _source.Take(MacCpuSource.Ended, 10, 120_000_000, 3_000_000, []);
        Assert.Equal((500_000, 0), (Value(1), Value(2)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20_000)]
    [InlineData(1_000_000)]
    public void A_stack_from_before_the_thread_was_listed_gets_no_time(int before)
    {
        // Listed with 3 ms: what it had used until then does not count, and nor does where it was.
        _source.Window(10_000_000, 100_000_000, newest: 9, 14_000_000, (8, 3_000_000));
        _source.Take(Sample, 8, 12_000_000, 3_000_000 - (ulong)before, [1]);
        _source.Take(Sample, 8, 16_000_000, 4_000_000, [2]);
        _source.Take(MacCpuSource.Ended, 8, 20_000_000, 4_000_000, []);
        Assert.Equal((0, 1_000_000, 1), (Value(1), Value(2), _set.Samples));
    }

    [Fact]
    public void Without_a_list_of_the_threads_no_thread_has_time_from_before_its_first_record()
    {
        _source.Window(10, 1000, newest: ulong.MaxValue);
        _source.Take(Sample, 7, 20, 5_000_000_000, [1]);
        _source.Take(Sample, 7, 30, 5_000_200_000, [2]);
        _source.Take(MacCpuSource.Ended, 7, 40, 5_000_200_000, []);
        Assert.Equal(200_000, _set.Stacks.Sum(s => s.Value));
    }

    [Fact]
    public void Time_that_no_sample_has_is_said_and_the_thread_has_its_name()
    {
        var name = new ulong[8];
        Encoding.UTF8.GetBytes("wörker").CopyTo(MemoryMarshal.AsBytes(name.AsSpan()));
        _source.Take(MacCpuSource.Name, 7, 15, 0, name);
        _source.Take(Waits, 7, 20, 50, []);
        _source.Take(MacCpuSource.Ended, 7, 30, 50, []);
        Assert.Equal(50, Value(SampleSet.WithoutSampleFrame));
        Assert.Equal("wörker", _set.ThreadNames[7]);
    }

    [Fact]
    public void A_cut_stack_has_its_mark_before_the_link_register()
    {
        _source.Take(Sample | MacCpuSource.CallersMissing | MacCpuSource.Link, 7, 20, 50, [1, 2, 9]);
        _source.Take(MacCpuSource.Ended, 7, 30, 50, []);
        Assert.Equal(50, Value(1, 2, SampleSet.TruncatedFrame, 9 | SampleSet.LinkRegisterTag));
        Assert.Equal(1, _set.Truncated);
    }

    [Fact]
    public void A_cut_stack_has_its_mark_before_the_callers_of_osr_methods()
    {
        _source.Take(Sample | MacCpuSource.CallersMissing, 7, 20, 50, [1, 2, 3, SampleSet.OsrCaller(1, 9)]);
        _source.Take(MacCpuSource.Ended, 7, 30, 50, []);
        Assert.Equal(50, Value(1, 2, 3, SampleSet.TruncatedFrame, SampleSet.OsrCaller(1, 9)));
        Assert.Equal(1, _set.Truncated);
    }
}

/// <summary>The sampler itself (macOS). samples/SamplerStress has the checks that take longer.</summary>
[Collection(nameof(LifecycleState))]
public partial class MacSamplerTests
{
    private static void SkipElsewhere() => Assert.SkipUnless(OperatingSystem.IsMacOS() && NativeRecording.CpuUnavailable is null, "the macOS sampler");

    private volatile bool _stop;

    private Thread Run(string name, Action body)
    {
        var thread = new Thread(() => { while (!_stop) body(); }) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }

    [Fact]
    public void A_thread_has_its_CPU_time_and_a_waiting_one_next_to_none()
    {
        SkipElsewhere();
        long cpu = 0;
        var burns = Run("test burns", () => { while (!_stop) Volatile.Write(ref cpu, ThreadCpuNanos()); });
        var waits = Run("test waits", () => Thread.Sleep(5));
        SpinWait.SpinUntil(() => Volatile.Read(ref cpu) > 0);
        SampleSet set;
        long used;
        using (var source = new MacCpuSource(1_000_000))
        {
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            used = Volatile.Read(ref cpu);
            Thread.Sleep(1000);
            used = Volatile.Read(ref cpu) - used;
            source.CloseWindow(Stopwatch.GetTimestamp());
            set = source.Stop();
            Assert.Equal(0UL, source.Statistics.Lost);
            // Every 30 ms at the very least, and what a loaded machine adds: a long function must not go without samples.
            Assert.True(source.Statistics.Ticks > 15, $"{source.Statistics.Ticks} looks at the threads in a second");
        }
        _stop = true;
        burns.Join();
        waits.Join();
        var perThread = set.Stacks.Where(s => set.ThreadNames.ContainsKey(s.Tid)).GroupBy(s => set.ThreadNames[s.Tid]).ToDictionary(g => g.Key, g => g.Sum(s => s.Value) / 1e6);
        Assert.InRange(perThread["test burns"], used / 1e6 * 0.9 - 20, used / 1e6 * 1.1 + 20);
        Assert.True(perThread.GetValueOrDefault("test waits") < 100, $"{perThread.GetValueOrDefault("test waits")} ms for a thread that waits");
        // The sampler's own threads are not the app's.
        Assert.DoesNotContain(set.ThreadNames.Values, name => name is "dotnet-pprof sampler" or "dotnet-pprof reader");
    }

    private static void Burn(int milliseconds) { for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds;) { } }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_a_thread_used_before_the_window_is_not_in_the_profile(bool lateLook)
    {
        SkipElsewhere();
        // It has far more CPU time behind it than the window is long.
        while (ThreadCpuNanos() < 1_000_000_000) { }
        var id = ProfilerThreads.CurrentId();
        var inOrder = 0;
        for (var i = 0; i < 40 && inOrder < 10; i++)
        {
            // The loop sees this thread for the first time when the window is open, or before it. A busy machine can turn that
            // around, so the thread's records say which it was, and only the rounds in the order that is meant count.
            var records = new List<(uint Flags, long Time, long Cpu)>();
            using var source = new MacCpuSource(1_000_000)
            {
                FirstLookDelayNanos = lateLook ? 30_000_000u : 0,
                RecordHook = (flags, tid, time, cpu) => { if (unchecked((int)tid) == id && flags != MacCpuSource.Name) records.Add((flags, time, (long)cpu)); },
            };
            source.Start();
            if (!lateLook) Burn(20);
            var before = ThreadCpuNanos();
            var start = source.OpenWindow(Stopwatch.GetTimestamp());
            var opened = ThreadCpuNanos();
            Burn(100);
            var end = source.CloseWindow(Stopwatch.GetTimestamp());
            var mine = source.Stop().Stacks.Where(s => s.Tid == id).ToArray();
            var inside = records.Where(r => r.Time >= start && r.Time <= end).ToArray();
            // The thread has what it used from the opening to its last record in the window. That can be long before the end: on a
            // busy machine the loop itself waits for a core.
            var last = inside.Length == 0 ? opened : inside.Max(r => r.Cpu);
            var sum = mine.Sum(s => s.Value);
            Assert.True(sum <= last - before + 100_000 && sum >= last - opened - 100_000,
                $"{sum / 1e6} ms in the profile; until the last of {inside.Length} records in the window the thread used {(last - opened) / 1e6} to {(last - before) / 1e6} ms");
            if (records.Count == 0 || records[0].Time > start != lateLook || inside.Count(r => (r.Flags & MacCpuSource.Running) != 0) < 2 || last - opened < 10_000_000) continue;
            inOrder++;
            Assert.Contains(mine, s => !s.Stack.Contains(SampleSet.WithoutSampleFrame) && s.Value > 0);
        }
        Assert.Equal(10, inOrder);
    }

    [Fact]
    public void A_thread_that_ended_right_before_the_window_is_not_in_the_profile()
    {
        SkipElsewhere();
        var inOrder = 0;
        for (var i = 0; i < 40 && inOrder < 10; i++)
        {
            var (id, ended) = (0, (Time: 0L, Cpu: 0UL));
            using var source = new MacCpuSource(1_000_000)
            {
                RecordHook = (flags, tid, time, cpu) => { if (unchecked((int)tid) == Volatile.Read(ref id) && (flags & MacCpuSource.Ended) != 0) ended = (time, cpu); },
            };
            source.Start();
            var thread = new Thread(() =>
            {
                Volatile.Write(ref id, ProfilerThreads.CurrentId());
                Burn(100);
            });
            thread.Start();
            thread.Join();
            var start = source.OpenWindow(Stopwatch.GetTimestamp());
            Burn(100); // the loop finds out that the thread is gone
            var end = source.CloseWindow(Stopwatch.GetTimestamp());
            var set = source.Stop();
            Assert.Equal(0, set.Stacks.Where(s => s.Tid == id).Sum(s => s.Value));
            Assert.True(set.Samples > 0);
            // The loop had seen the thread at work, and said only in the window that it is gone.
            if (ended.Time > start && ended.Time <= end && ended.Cpu > 10_000_000) inOrder++;
        }
        Assert.Equal(10, inOrder);
    }

    [Fact]
    public void No_record_of_the_window_is_taken_before_the_window_is_open()
    {
        SkipElsewhere();
        // The list of the threads takes 50 ms, in which the reader would read the ring some times.
        var records = new List<(long Time, bool Opened)>();
        MacCpuSource? opening = null;
        using var source = opening = new MacCpuSource(1_000_000)
        {
            RecordHook = (_, _, time, _) => records.Add((time, opening!.Opened)),
            ListedHook = () => Burn(50),
        };
        source.Start();
        Burn(20);
        var start = source.OpenWindow(Stopwatch.GetTimestamp());
        source.CloseWindow(Stopwatch.GetTimestamp());
        source.Stop();
        Assert.Contains(records, r => r.Time >= start && r.Time < start + 50_000_000);
        Assert.DoesNotContain(records, r => r.Time >= start && !r.Opened);
    }

    [Fact]
    public unsafe void The_list_of_the_threads_has_each_with_its_CPU_time_and_newer_ones_have_higher_ids()
    {
        SkipElsewhere();
        ulong Tid() => (uint)ProfilerThreads.CurrentId();
        var before = ThreadCpuNanos();
        var pairs = new ulong[2 * 4096];
        uint count;
        fixed (ulong* p = pairs) count = MacInterop.dpp_sampler_threads(p, 4096);
        var after = ThreadCpuNanos();
        Assert.InRange(count, 2u, 4096u);
        var mine = Enumerable.Range(0, (int)count).Single(i => (uint)pairs[2 * i] == Tid());
        Assert.InRange((long)pairs[2 * mine + 1], before - 100_000, after + 100_000);
        fixed (ulong* p = pairs) Assert.True(MacInterop.dpp_sampler_threads(p, 1) > 1); // no room: how many there are
        ulong newest = 0, fresh = 0;
        for (var i = 0; i < count; i++) newest = Math.Max(newest, (uint)pairs[2 * i]);
        var thread = new Thread(() => fresh = Tid());
        thread.Start();
        thread.Join();
        Assert.True(fresh > newest, $"{fresh} began after {newest}");
    }

    [Fact]
    public void Recordings_one_after_the_other_start_and_stop_while_the_GC_runs()
    {
        SkipElsewhere();
        var threads = Enumerable.Range(0, 4).Select(_ => Run("test gc", () => { GC.KeepAlive(new byte[1000]); GC.Collect(0); })).ToArray();
        for (var i = 0; i < 10; i++)
        {
            using var source = new MacCpuSource(1_000_000);
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(50);
            source.CloseWindow(Stopwatch.GetTimestamp());
            Assert.True(source.Stop().Samples > 0);
        }
        // Dispose without Stop, and without a window.
        using (var source = new MacCpuSource(1_000_000)) source.Start();
        _stop = true;
        foreach (var t in threads) Assert.True(t.Join(10_000), "a thread stands still");
    }

    [Fact]
    public unsafe void An_address_of_a_library_has_the_name_of_its_file()
    {
        SkipElsewhere();
        var symbols = new MacSymbolizer(jitDumpPath: null, perfMapPath: "/nonexistent");
        var frame = symbols.Resolve((ulong)NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "malloc"), returnAddress: false);
        Assert.Equal("[libsystem_malloc.dylib]", frame.Function);
        Assert.InRange(frame.Mapping!.Limit - frame.Mapping.Start, 4096UL, 100UL << 20);
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), Path.GetFileName(symbols.MainMapping!.File));
        ulong value = 42;
        Assert.True(ProcessMemory.ReadPointer((ulong)&value, out var read) && read == 42);
        Assert.False(ProcessMemory.ReadPointer(8, out _));
    }

    private static unsafe long ThreadCpuNanos()
    {
        var time = stackalloc long[2];
        clock_gettime(16, time); // CLOCK_THREAD_CPUTIME_ID
        return time[0] * 1_000_000_000 + time[1];
    }

    [LibraryImport("libSystem")]
    private static unsafe partial int clock_gettime(int clock, long* time);
}
