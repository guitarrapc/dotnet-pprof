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

    public MacCpuSourceTests() => _set = _source.Window(10, 1000);

    private long Value(params ulong[] stack) => _set.Stacks.Where(s => s.Stack.AsSpan().SequenceEqual(stack)).Sum(s => s.Value);

    [Fact]
    public void The_time_between_two_samples_is_shared_and_the_time_around_a_wait_goes_to_the_sample_next_to_it()
    {
        _source.Take(Waits, 7, 1, 5000, []);           // before the window
        _source.Take(Sample, 7, 20, 5100, [1, 2]);     // 100 since then
        _source.Take(Sample, 7, 30, 5300, [3, 2]);     // 200: half to each
        _source.Take(Waits, 7, 40, 5340, []);          // 40 before the wait: the sample before
        _source.Take(Waits, 7, 50, 5350, []);          // ran for 10 and waits again: kept ...
        _source.Take(Sample, 7, 60, 5370, [4, 2]);     // ... for the next sample, with its own 20
        Assert.Equal((200, 140, 30), (Value(1, 2), Value(3, 2), Value(4, 2)));
        Assert.Equal(3, _set.Samples);
    }

    [Fact]
    public void Records_outside_the_window_count_nothing()
    {
        _source.Take(Sample, 7, 5, 100, [1]);
        _source.Take(Sample, 7, 20, 300, [2]);
        _source.Take(Sample, 7, 1001, 900, [3]);
        Assert.Equal(200, _set.Stacks.Sum(s => s.Value));
        Assert.Equal(200, Value(2));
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
        Assert.Equal(50, Value(1, 2, SampleSet.TruncatedFrame, 9 | SampleSet.LinkRegisterTag));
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
