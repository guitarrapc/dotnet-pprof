using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Proto;
using Perftools.Profiles;

namespace DotNetPprof.Tests;

/// <summary>Known workloads: the values of a profile are what a clock says, not only a file of the right format.</summary>
[Collection(nameof(LifecycleState))]
public sealed class KnownWorkloadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-known-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string At(string name) => Path.Combine(_dir, name + ".pb.gz");

    internal static Profile Read(string path)
    {
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        return Profile.Parser.ParseFrom(gz);
    }

    internal static string? Label(Profile p, Sample s, string key) =>
        s.Label.Where(l => p.StringTable[(int)l.Key] == key).Select(l => p.StringTable[(int)l.Str]).FirstOrDefault();

    internal static IEnumerable<string> Functions(Profile p, Sample s) =>
        s.LocationId.SelectMany(id => p.Location.Single(l => l.Id == id).Line)
            .Select(l => p.StringTable[(int)p.Function.Single(f => f.Id == l.FunctionId).Name]);

    [Theory]
    [InlineData("runtime-cpu")]
    [InlineData("allocs-mutex-heap")]
    [InlineData("os-or-fallback")]
    public void DurationIsTheTimeBetweenStartAndStop(string profiles)
    {
        var options = profiles switch
        {
            "runtime-cpu" => new PprofOptions { Cpu = At("cpu"), CpuSampler = CpuSampler.Runtime },
            "allocs-mutex-heap" => new PprofOptions { Allocs = At("allocs"), Mutex = At("mutex"), Heap = At("heap") },
            _ => new PprofOptions { Cpu = At("cpu"), Wall = At("wall") },
        };
        var session = Pprof.Start(options);
        var clock = Stopwatch.StartNew();
        Thread.Sleep(500);
        var workload = clock.Elapsed;
        var result = session.Stop();
        Assert.True(result.Succeeded);
        Assert.All(result.Outputs, o =>
        {
            // The stop alone (the runtime's rundown, the trace) takes 50 to 500 ms: it is not in the duration.
            Assert.InRange(o.Quality!.Duration, workload, workload + TimeSpan.FromMilliseconds(50));
            Assert.Equal(o.Quality.Duration.TotalMilliseconds, Read(o.Path).DurationNanos / 1e6, 0.01);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SpinFirst(int milliseconds) => Spin(milliseconds);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SpinSecond(int milliseconds) => Spin(milliseconds);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Asleep(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        Thread.Sleep(milliseconds);
        return clock.Elapsed.TotalMilliseconds;
    }

    private static double Spin(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        var x = 1.0;
        while (clock.ElapsedMilliseconds < milliseconds)
            for (var i = 0; i < 10_000; i++) x = Math.Sqrt(x + i);
        return x > 0 ? clock.Elapsed.TotalMilliseconds : 0;
    }

    /// <summary>What the runtime's sampler says is right in its wall profile: waits, and functions that run for long.</summary>
    [Fact]
    public void WallOfTheRuntimeSamplerHasWaitsAndLongFunctionsAtTheirTime()
    {
        double first = 0, second = 0, asleep = 0;
        PerfEventSource.TestMmapErrno = 1; // no OS sampler (Linux): elsewhere the wall profile is the runtime's anyway
        try
        {
            using var session = Pprof.Start(new PprofOptions { Wall = At("wall") });
            var runs = Run(() => { first = SpinFirst(400); second = SpinSecond(800); });
            var sleeps = Run(() => asleep = Asleep(1000));
            runs.Join();
            sleeps.Join();
        }
        finally { PerfEventSource.TestMmapErrno = null; }

        var p = Read(At("wall"));
        double Of(string method) => WaitsIn(p, "." + method).Sum(s => s.Value[^1]) / 1e6;
        var got = $"first {Of(nameof(SpinFirst)):0} of {first:0} ms, second {Of(nameof(SpinSecond)):0} of {second:0}, asleep {Of(nameof(Asleep)):0} of {asleep:0}; {p.Comment.Select(c => p.StringTable[(int)c]).Single(c => c.StartsWith("dotnet-pprof wall: "))}";
        TestContext.Current.SendDiagnosticMessage(got);
        // A machine that gives the runtime's sampler no core for long (a busy macOS runner: 17 % of the time without a sample)
        // leaves holes. The profile says then that it is a rough guide only, and its values can only be too low.
        var low = p.Comment.Any(c => p.StringTable[(int)c].Contains("How to read this wall profile: as a rough guide only.")) ? 0 : 0.75;
        Assert.All([Of(nameof(SpinFirst)) / first, Of(nameof(SpinSecond)) / second, Of(nameof(Asleep)) / asleep], r => Assert.True(r > low && r < 1.3, got));
    }

    private Profile Mutex(Action<PprofSession> workload, out RecordingQuality quality)
    {
        var path = At("mutex");
        var session = Pprof.Start(new PprofOptions { Mutex = path });
        workload(session);
        var output = Assert.Single(session.Stop().Outputs);
        Assert.True(output.Written, output.Error?.ToString());
        quality = output.Quality!;
        return Read(path);
    }

    private static void Wait(object gate) { lock (gate) { } }

    private static void WaitOnLock(Lock gate) { lock (gate) { } }

    private static Thread Run(Action body)
    {
        var thread = new Thread(() => body()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    // The waits of this test: the runtime and the test host may have some of their own.
    private static Sample[] WaitsIn(Profile p, string method) => [.. p.Sample.Where(s => Functions(p, s).Any(f => f.Contains(method)))];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockWaitThatOutlivesTheRecordingCountsUntilItsEnd(bool newLock)
    {
        var monitor = new object();
        var gate = new Lock();
        if (newLock) gate.Enter(); else Monitor.Enter(monitor);
        Thread? waiter = null;
        try
        {
            TimeSpan atLeast = default, atMost = default;
            var p = Mutex(_ =>
            {
                // The wait begins between two clocks: one that the waiting thread starts before it, and one from when it is
                // seen waiting. A busy machine (macOS runners) let 0.3 s pass before a new thread ran, and between that
                // thread's own clock and its wait.
                Stopwatch? clock = null;
                using var started = new ManualResetEventSlim();
                waiter = Run(() => { clock = Stopwatch.StartNew(); started.Set(); if (newLock) WaitOnLock(gate); else Wait(monitor); });
                started.Wait();
                Assert.True(SpinWait.SpinUntil(() => waiter.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), 10_000));
                var waiting = Stopwatch.StartNew();
                Thread.Sleep(500); // at least: a busy machine sleeps longer, so the clocks are the reference
                atLeast = waiting.Elapsed;
                atMost = clock!.Elapsed;
            }, out var quality);
            var wait = Assert.Single(WaitsIn(p, newLock ? nameof(WaitOnLock) : "KnownWorkloadTests.Wait"));
            Assert.Equal(1, wait.Value[0]);
            Assert.InRange(wait.Value[1] / 1e6, atLeast.TotalMilliseconds - 100, atMost.TotalMilliseconds + 50);
            Assert.True(wait.Value[1] <= p.DurationNanos);
            Assert.Equal("unfinished", Label(p, wait, "contention"));
            Assert.False(Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.LockWaitsUnfinished).Degrades);
        }
        finally
        {
            if (newLock) gate.Exit(); else Monitor.Exit(monitor);
            waiter?.Join();
        }
    }

    [Fact]
    public void LockWaitThatGaveUpIsNotTakenForAnUnfinishedOne()
    {
        // The runtime writes no Stop event when Lock.TryEnter gives up: without care it looks like a wait to the end.
        var gate = new Lock();
        gate.Enter();
        Profile p;
        RecordingQuality quality;
        try
        {
            p = Mutex(_ => { Run(() => GiveUp(gate)).Join(); Thread.Sleep(300); }, out quality);
        }
        finally { gate.Exit(); }
        var wait = Assert.Single(WaitsIn(p, nameof(GiveUp)));
        Assert.Equal([1L, 0L], wait.Value);
        Assert.Equal("end-unknown", Label(p, wait, "contention"));
        Assert.True(Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.LockWaitsWithoutEnd).Degrades);
    }

    /// <summary>
    /// Windows soon gives the id of a thread that ended to a new one: here the thread that stops the recording gets the id
    /// of the thread that waited. The wait was the app's all the same.
    /// </summary>
    [Fact]
    public void ThreadThatEndedKeepsItsEventsWhenTheProfilerGetsItsId()
    {
        var gate = new Lock();
        gate.Enter();
        Profile p;
        ProfilerThread? later = null;
        try
        {
            p = Mutex(_ =>
            {
                var id = 0;
                Run(() => { id = ProfilerThreads.CurrentId(); GiveUp(gate); }).Join();
                Assert.NotEqual(0, id);
                later = ProfilerThreads.Add(id, Stopwatch.GetTimestamp());
            }, out var _);
        }
        finally
        {
            gate.Exit();
            ProfilerThreads.Remove(later);
        }
        Assert.Single(WaitsIn(p, nameof(GiveUp)));
    }

    /// <summary>
    /// The profiler's threads wait most of the time, so one that is not left out has the whole recording in a wall profile.
    /// Some begin after the recording and some end before its conversion: the reader of the CPU time, and all threads of
    /// another recording inside this one.
    /// </summary>
    [Theory]
    [InlineData(false, CpuSampler.Runtime)]
    [InlineData(true, CpuSampler.Runtime)] // Linux: the wall profile of the OS sampler
    [InlineData(false, CpuSampler.Os)]     // Windows and macOS: the reader of the OS sampler runs as well
    public void NoThreadOfTheProfilerIsInAWallProfile(bool osWall, CpuSampler sampler)
    {
        Assert.SkipWhen(sampler == CpuSampler.Os && OperatingSystem.IsLinux(), "not with the runtime's wall profile here");
        Assert.SkipWhen(osWall && !OperatingSystem.IsLinux(), "elsewhere the wall profile is the runtime's");
        PerfEventSource.TestMmapErrno = osWall ? null : 1;
        PprofOutput output;
        try
        {
            using var session = Pprof.Start(new PprofOptions { Cpu = At("cpu"), Wall = At("wall"), CpuSampler = sampler });
            var start = Stopwatch.GetTimestamp();
            var other = EventPipeRecording.Start([ProfileKind.Cpu], Environment.ProcessId);
            other.OpenWindow();
            Asleep(200);
            other.CloseWindow();
            // On a thread of the profiler, as every stop: on this one a moment of it would be the app's, and rightly in the profile.
            ProfilerThreads.Run("dotnet-pprof stop", () => other.Stop(new RecordingWindow(DateTimeOffset.UtcNow, start, Stopwatch.GetTimestamp()))).Wait();
            Asleep(200);
            output = session.Stop().Outputs.Single(o => o.Kind == ProfileKind.Wall);
        }
        // One core, an old Windows, Rosetta ...
        catch (ProfilerUnavailableException e) when (sampler == CpuSampler.Os) { Assert.Skip(e.Message); return; }
        finally { PerfEventSource.TestMmapErrno = null; }
        Assert.True(output.Written, output.Error?.Message);
        if (osWall) Assert.SkipWhen(output.Quality!.Source == ProfileSource.Runtime, "perf_event_open is refused here");

        var p = Read(output.Path);
        Assert.NotEmpty(WaitsIn(p, nameof(Asleep)));
        string[] loops = ["ThreadCpuLog.Loop", "TraceCopy.Copy", "PerfEventSource.ReaderLoop", "MacCpuSource.Read", "WindowsCpuSource.Read", .. OperatingSystem.IsWindows() ? [] : new[] { "ProfilerThreads.Remove" }];
        var own = p.Sample.Where(s => Functions(p, s).Any(f => loops.Any(f.Contains))).ToList();
        // Windows: a thread's last moment, after it said that it ends, stays in (see ProfilerThread). Only the readers of the CPU
        // time say so while their function is still on the stack. It is short, but nothing limits it: 1 ms was seen, once in
        // some 20 runs, and 2 ms are allowed. A thread that is not left out has 200 ms and more.
        if (OperatingSystem.IsWindows())
        {
            var ending = own.Where(s => Functions(p, s).Any(f => f.Contains("ThreadCpuLog.Loop"))).ToList();
            if (ending.Sum(s => s.Value[^1]) <= 2_000_000) own = [.. own.Except(ending)];
        }
        Assert.True(own.Count == 0, $"{own.Sum(s => s.Value[^1]) / 1e6:0.0} ms: " + string.Join("; ", own.SelectMany(s => Functions(p, s)).Where(f => loops.Any(f.Contains)).Distinct()));
    }

    private static void GiveUp(Lock gate) => Assert.False(gate.TryEnter(50));

    [Fact]
    public void FinishedLockWaitHasItsFullTimeAndNoLabel()
    {
        var gate = new object();
        Monitor.Enter(gate);
        var held = TimeSpan.Zero;
        var p = Mutex(_ =>
        {
            var clock = Stopwatch.StartNew();
            var waiter = Run(() => Wait(gate));
            Thread.Sleep(300);
            Monitor.Exit(gate);
            waiter.Join();
            held = clock.Elapsed;
        }, out var quality);
        var wait = Assert.Single(WaitsIn(p, "KnownWorkloadTests.Wait"));
        Assert.InRange(wait.Value[1] / 1e6, held.TotalMilliseconds - 100, held.TotalMilliseconds + 1);
        Assert.Null(Label(p, wait, "contention"));
        Assert.DoesNotContain(quality.Issues, i => i.Kind is QualityIssueKind.LockWaitsUnfinished);
    }

    [Fact]
    public void SamplersDoNotSampleEachOther()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        PprofSession session;
        try { session = Pprof.Start(new() { Cpu = At("cpu"), CpuSampler = CpuSampler.Os, Block = At("block") }); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); return; }
        // Context switches give the reader of the switches work, which the cpu sampler (started before it) would see;
        // the reader of the cpu samples waits every 10 ms, which the switch sampler would see.
        using (var ping = new SemaphoreSlim(0))
        using (var pong = new SemaphoreSlim(0))
        {
            const int Rounds = 20_000;
            var other = Run(() => { for (var i = 0; i < Rounds; i++) { ping.Wait(TestContext.Current.CancellationToken); pong.Release(); } });
            for (var i = 0; i < Rounds; i++) { ping.Release(); pong.Wait(TestContext.Current.CancellationToken); }
            other.Join();
        }
        Thread.Sleep(200);
        var written = session.Stop().Outputs.Where(o => o.Written).ToList(); // block may be refused on a slow machine (records lost)
        Assert.Contains(written, o => o.Kind == ProfileKind.Cpu);
        foreach (var output in written)
        {
            var p = Read(output.Path);
            Assert.DoesNotContain(p.Sample, s => Functions(p, s).Any(f => f.Contains("PerfEventSource.ReaderLoop")));
        }
    }
}

/// <summary>The files of a recording belong to it until they are in place.</summary>
[Collection(nameof(LifecycleState))]
public sealed class OutputOwnershipTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-own-").FullName;

    public void Dispose()
    {
        ProfileFile.WriteHook = null;
        EventPipeRecording.ConvertHook = null;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task NextRecordingCannotStartBeforeTheFilesAreWritten()
    {
        var shared = Path.Combine(_dir, "shared.pb.gz");
        using var writing = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        ProfileFile.WriteHook = path =>
        {
            if (path != shared) return;
            writing.Set();
            go.Wait(TimeSpan.FromSeconds(30));
        };
        var first = Pprof.Start(new() { Allocs = Path.Combine(_dir, "allocs.pb.gz"), Mutex = shared });
        var stopping = Task.Run(first.Stop, TestContext.Current.CancellationToken);
        Assert.True(writing.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        try { Assert.Throws<ProfilerBusyException>(() => Pprof.Start(new() { Allocs = shared })); }
        finally { go.Set(); }
        Assert.True((await stopping).Succeeded);

        // Free as soon as Stop is back, and the later recording's file stays.
        ProfileFile.WriteHook = null;
        Assert.True(Pprof.Start(new() { Allocs = shared }).Stop().Succeeded);
        var p = KnownWorkloadTests.Read(shared);
        Assert.Equal("alloc_space", p.StringTable[(int)p.SampleType[^1].Type]);
    }
}

/// <summary>What is counted where, without a sampler.</summary>
public sealed class CountingTests
{
    private static readonly long Ms = Stopwatch.Frequency / 1000;

    [Theory]
    [InlineData(true, "System.Threading.Lock.TryEnterSlow(int32,value class ThreadId)", "System.Threading.Lock.TryEnter_Outlined(int32)", "App.Work()")]
    [InlineData(true, "System.Threading.Lock.TryEnterSlow(int32,value class ThreadId)", "App.Work()")] // inlined: which one is not known
    [InlineData(false, "System.Threading.Lock.TryEnterSlow(int32,value class ThreadId)", "System.Threading.Lock.Enter()", "App.Work()")]
    [InlineData(false, "System.Threading.Lock.TryEnterSlow(int32,value class ThreadId)", "System.Threading.Lock.EnterAndGetCurrentThreadId()", "System.Threading.Lock.EnterScope()")]
    [InlineData(false, "System.Threading.Monitor.TryEnter_Slowpath(class System.Object)", "App.Work()")]
    public void OnlyLockTryEnterMayGiveUpUnseen(bool expected, params string[] stack) =>
        Assert.Equal(expected, ProfileConverter.MayGiveUp(stack.Prepend("System.Diagnostics.Tracing.NativeRuntimeEventSource.ContentionStart()")));

    [Fact]
    public void LockWaitsAreCutToTheRecording()
    {
        var b = new ProfileBuilder().WithQuality(ProfileSource.Runtime).AddSampleType("contentions", "count").AddSampleType("delay", "nanoseconds");
        ulong[] Stack(string name) => [b.Location(name)];
        var waits = new LockWaits<ulong[]>(new RecordingWindow(default, 100 * Ms, 200 * Ms), b, stack => stack, _ => false);
        waits.Start(1, 90 * Ms, Stack("over the start"));
        waits.Stop(1, 110 * Ms);
        waits.Start(2, 190 * Ms, Stack("over the end"));
        waits.Stop(2, 205 * Ms);            // seen while the session stops
        waits.Start(3, 201 * Ms, Stack("after"));
        waits.Stop(4, 95 * Ms);                   // its start is not in the trace
        waits.Start(6, 120 * Ms, Stack("interrupted"));
        waits.Start(6, 150 * Ms, Stack("again"));
        waits.Stop(6, 160 * Ms);
        waits.Finish();

        using var gz = new GZipStream(new MemoryStream(b.ToGzipBytes()), CompressionMode.Decompress);
        var p = Profile.Parser.ParseFrom(gz);
        var got = p.Sample.ToDictionary(s => KnownWorkloadTests.Functions(p, s).Single(),
            s => (s.Value[0], Math.Round(s.Value[1] / 1e6, 3), KnownWorkloadTests.Label(p, s, "contention")));
        Assert.Equal(new()
        {
            ["over the start"] = (1, 10, null),
            ["over the end"] = (1, 10, "unfinished"),
            ["interrupted"] = (1, 0, "end-unknown"),
            ["again"] = (1, 10, null),
        }, got);
        Assert.Equal(4, b.Quality!.Samples);
    }

    private static readonly ulong[] Cut = [0x1000, SampleSet.TruncatedFrame];

    private static (SampleSet Block, SampleSet Wall) Replay(Action<PerfEventSource>? before, params (ulong, PerfEventSource.SwitchKind, int, ulong[]?)[] records)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        using var source = new PerfEventSource(1_000_000, 64, null, PerfMode.OffCpu, withPreempted: true);
        before?.Invoke(source);
        source.TestReplay(records);
        return (source.Stop(), source.AllOffCpu!);
    }

    [Fact]
    public void CutStacksCountWhereTheirSampleIs()
    {
        var (block, wall) = Replay(null,
            (10, PerfEventSource.SwitchKind.OutSample, 1, Cut), (10, PerfEventSource.SwitchKind.Out, 1, null), (20, PerfEventSource.SwitchKind.In, 1, null),
            (30, PerfEventSource.SwitchKind.OutSample, 1, Cut), (30, PerfEventSource.SwitchKind.OutPreempted, 1, null), (40, PerfEventSource.SwitchKind.In, 1, null));
        Assert.Equal((1, 1), (block.Samples, block.Truncated)); // the preempted one is no block sample
        Assert.Equal((2, 2), (wall.Samples, wall.Truncated));

        var arm = new SampleSet { PeriodNanos = 1 };
        arm.Add(1, [0x1000, SampleSet.TruncatedFrame, 0x2000 | SampleSet.LinkRegisterTag]);
        arm.Add(1, [0x1000, 0x2000 | SampleSet.LinkRegisterTag]);
        Assert.Equal(1, arm.Truncated);
    }

    [Fact]
    public void OffCpuTimeIsCutToTheRecording()
    {
        ulong[] stack = [0x1000];
        var (block, wall) = Replay(s => { s.OpenWindow(100); s.CloseWindow(200); },
            (50, PerfEventSource.SwitchKind.OutSample, 1, stack), (50, PerfEventSource.SwitchKind.Out, 1, null), (60, PerfEventSource.SwitchKind.In, 1, null),   // before
            (70, PerfEventSource.SwitchKind.OutSample, 1, stack), (70, PerfEventSource.SwitchKind.Out, 1, null), (130, PerfEventSource.SwitchKind.In, 1, null),  // 30 inside
            (190, PerfEventSource.SwitchKind.OutSample, 1, stack), (190, PerfEventSource.SwitchKind.Out, 1, null), (230, PerfEventSource.SwitchKind.In, 1, null), // 10 inside
            (195, PerfEventSource.SwitchKind.OutSample, 2, stack), (195, PerfEventSource.SwitchKind.Out, 2, null));                                              // 5: never back
        Assert.Equal((3, 45), (block.Samples, block.Stacks.Sum(s => s.Value)));
        Assert.Equal((3, 45), (wall.Samples, wall.Stacks.Sum(s => s.Value)));
    }

    [Fact]
    public void ManyNotesOfOneKindDoNotHideAnother()
    {
        var notes = Enumerable.Range(0, 25).Select(i => new QualityIssue(QualityIssueKind.ThreadsNotSampled, $"thread {i} not sampled", degrades: true))
            .Append(new QualityIssue(QualityIssueKind.ThreadsNotSampled, "thread 0 not sampled", degrades: true))
            .Append(new QualityIssue(QualityIssueKind.SamplingStoppedEarly, "stopped", degrades: true));
        var kept = NativeProfileConverter.Summarize(notes).ToList();
        Assert.Contains(kept, n => n.Kind == QualityIssueKind.SamplingStoppedEarly);
        Assert.Equal(11, kept.Count(n => n.Kind == QualityIssueKind.ThreadsNotSampled));
        Assert.Contains(kept, n => n.Message.Contains("15 more") && n.Degrades);
    }

    [Fact]
    public void BuilderRefusesWhatPprofCannotRead()
    {
        var b = new ProfileBuilder();
        ulong[] stack = [b.Location("F")];
        Assert.Throws<InvalidOperationException>(() => b.AddSample(stack, []));
        b.AddSampleType("samples", "count");
        b.AddSample(stack, [1]);
        Assert.Throws<InvalidOperationException>(() => b.AddSampleType("cpu", "nanoseconds"));
        Assert.Throws<ArgumentException>(() => b.AddSample([99], [1]));
        b.AddSample(stack, [2]);
        using var gz = new GZipStream(new MemoryStream(b.ToGzipBytes()), CompressionMode.Decompress);
        Assert.Equal([3L], Assert.Single(Profile.Parser.ParseFrom(gz).Sample).Value);
    }
}
