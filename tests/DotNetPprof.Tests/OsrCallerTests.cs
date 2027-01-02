using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>The caller of a method whose loop the runtime moved to optimized code while it ran (OSR).</summary>
[Collection(nameof(LifecycleState))]
public sealed class OsrCallerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"dotnet-pprof-osr-{Guid.NewGuid():N}.pb.gz");

    public void Dispose() => File.Delete(_path);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Import(int steps) => CountedLoop(steps) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Report(int steps) => CountedLoop(steps) + 2;

    // As LongLoop, with an amount of work in place of a time: its CPU time is the same however busy the machine is.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double CountedLoop(int steps)
    {
        var x = 1.0;
        for (var i = 0; i < steps; i++) x = Step(x);
        return x;
    }

    // Called a few times only, so its code stays tier 0 and each call moves to optimized code in the loop.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double LongLoop(int milliseconds)
    {
        var end = Stopwatch.GetTimestamp() + milliseconds * Stopwatch.Frequency / 1000;
        var x = 1.0;
        while (Stopwatch.GetTimestamp() < end) x = Step(x);
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Step(double x)
    {
        for (var i = 0; i < 500; i++) x = Math.Sqrt(x + i);
        return x;
    }

    [Fact]
    public void EachCallerOfALongLoopHasItsTime()
    {
        // Both callers are reached through a delegate at the same call: nothing below them in the stack tells them apart.
        Func<int, double>[] callers = [Import, Report];
        // About 300 and 100 ms of work. (A time would not do: on a busy machine the thread gets an unknown part of it.)
        var perMillisecond = 0;
        for (var end = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20; Stopwatch.GetTimestamp() < end; perMillisecond++) Step(1);
        perMillisecond /= 50;
        int[] steps = [300 * perMillisecond, 100 * perMillisecond];
        PprofResult result;
        using (var session = Pprof.Start(new PprofOptions { Cpu = _path, CpuSampler = CpuSampler.Auto }))
        {
            var thread = new Thread(() => { for (var i = 0; i < 8; i++) callers[i % 2](steps[i % 2]); });
            thread.Start();
            thread.Join();
            result = session.Stop();
        }
        SkipWithoutTheOsSampler(result);

        var p = KnownWorkloadTests.Read(_path);
        long all = 0, import = 0, report = 0;
        foreach (var s in p.Sample)
        {
            var functions = KnownWorkloadTests.Functions(p, s).ToList();
            if (!functions.Exists(f => f.EndsWith("." + nameof(CountedLoop), StringComparison.Ordinal))) continue;
            all += s.Value[^1];
            Assert.DoesNotMatch(@"^\[(libcoreclr|coreclr|KERNEL32|ntdll)\.", functions[^1]); // a stack begins at .NET code, on every OS
            if (functions.Exists(f => f.EndsWith(".Import", StringComparison.Ordinal))) import += s.Value[^1];
            if (functions.Exists(f => f.EndsWith(".Report", StringComparison.Ordinal))) report += s.Value[^1];
        }
        var got = $"{all / 1e6:0} ms in the loop, {import / 1e6:0} of it from Import, {report / 1e6:0} from Report";
        TestContext.Current.SendDiagnosticMessage(got);
        Assert.True(import + report <= all, got);
        CallersAreThereOrTold(p, result, all, import + report, got);
        Assert.True((double)import / (import + report) is > 0.68 and < 0.82, got);
    }

    // The OS sampler can run where the process may not read its own memory: the callers stay missing then, and the profile says so.
    private static void SkipWithoutTheOsSampler(PprofResult result)
    {
        Assert.SkipUnless(Assert.Single(result.Outputs).Quality!.Source == ProfileSource.Os, "the OS sampler cannot run here");
        if (!OperatingSystem.IsLinux() || DotNetPprof.Native.Sampling.Linux.LinuxInterop.ReadMemoryErrno == 0) return;
        Assert.Contains(result.Outputs[0].Quality!.Issues, i => i.Kind == QualityIssueKind.CodeNotReadable);
        Assert.Skip("process_vm_readv is refused here");
    }

    private static bool HasComment(Perftools.Profiles.Profile p, string text) => p.Comment.Any(c => p.StringTable[(int)c].Contains(text, StringComparison.Ordinal));

    private static bool CallersAreTold(PprofResult result) =>
        result.Outputs[0].Quality!.Issues.Any(i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller"));

    // Linux x64 reads the callers from a part of the stack in each sample, which takes more locked memory than some machines allow.
    private static bool LacksStacks(Perftools.Profiles.Profile p) =>
        OperatingSystem.IsLinux() && OsrCallers.Supported && !HasComment(p, "stack-bytes=");

    /// <summary>
    /// The callers are there. Or, without the stacks (this machine's locked-memory limit), they are missing and the profile
    /// says so: then the test cannot go on. Without the stacks they can be there too: the call tells a caller that is called
    /// directly, and a loop that the runtime did not move (a Debug build, OSR turned off) loses none.
    /// </summary>
    private static void CallersAreThereOrTold(Perftools.Profiles.Profile p, PprofResult result, long all, long right, string got)
    {
        Assert.True(all > 0, got);
        if (LacksStacks(p)) Assert.False(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "CI has room for the stacks");
        if (right >= 0.98 * all)
        {
            Assert.False(CallersAreTold(result), got);
            return;
        }
        Assert.True(LacksStacks(p), got);
        Assert.True(CallersAreTold(result), got);
        Assert.Skip("the locked-memory limit has no room for the stacks here: " + got);
    }

    /// <summary>Where the test took the stacks away itself: the callers are missing and told, unless the loop lost none (the runtime did not move it).</summary>
    private static void CallersAreToldWhereMissing(PprofResult result, long all, long right, string got)
    {
        Assert.True(all > 0, got);
        Assert.SkipWhen(right >= 0.98 * all, "no caller is missing: the runtime did not move the loop to optimized code while it ran");
        Assert.True(right < 0.5 * all, got);
        Assert.Contains(result.Outputs[0].Quality!.Issues, i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller") && i.Message.Contains("locked-memory limit"));
    }

    // Each call makes the next one, and the last has the long loop.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Recursive(int depth, int milliseconds)
    {
        if (depth > 0) return Recursive(depth - 1, milliseconds) + 1;
        var end = Stopwatch.GetTimestamp() + milliseconds * Stopwatch.Frequency / 1000;
        var x = 1.0;
        while (Stopwatch.GetTimestamp() < end) x = Step(x);
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double CallsRecursive(int depth, int milliseconds) => Recursive(depth, milliseconds) + 1;

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)] // the call itself tells the caller where the stacks are not there
    [InlineData(2, true)]
    public void EveryCallOfARecursionIsInTheStack(int depth, bool smallBuffers)
    {
        Assert.SkipWhen(smallBuffers && !(OperatingSystem.IsLinux() && OsrCallers.Supported), "perf_event on x64");
        PprofResult result;
        if (smallBuffers) PerfEventSource.TestMaxDataPages = 32;
        try
        {
            using var session = Pprof.Start(new PprofOptions { Cpu = _path, CpuSampler = CpuSampler.Auto });
            CallsRecursive(depth, 300);
            result = session.Stop();
        }
        finally { PerfEventSource.TestMaxDataPages = null; }
        SkipWithoutTheOsSampler(result);

        var p = KnownWorkloadTests.Read(_path);
        long all = 0, right = 0;
        var stacks = new Dictionary<string, long>();
        foreach (var s in p.Sample)
        {
            var calls = KnownWorkloadTests.Functions(p, s).Where(f => f.EndsWith("Recursive", StringComparison.Ordinal)).Select(f => f[(f.LastIndexOf('.') + 1)..]).ToList();
            if (calls.Count == 0) continue;
            all += s.Value[^1];
            if (calls.SequenceEqual([.. Enumerable.Repeat(nameof(Recursive), depth + 1), nameof(CallsRecursive)])) right += s.Value[^1];
            var key = string.Join(" < ", calls);
            stacks[key] = stacks.GetValueOrDefault(key) + s.Value[^1];
        }
        var got = string.Join("; ", stacks.Select(s => $"{s.Value / 1e6:0} ms in {s.Key}"));
        TestContext.Current.SendDiagnosticMessage(got);
        Assert.True(all > 0 && right >= 0.98 * all, got);
        Assert.False(CallersAreTold(result));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double CallsOuter(int calls, int milliseconds) => OuterLoop(calls, milliseconds) + 1;

    // Its loop runs long enough to be moved to optimized code, and then calls a method with a long loop of its own.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double OuterLoop(int calls, int milliseconds)
    {
        var x = 1.0;
        for (var i = 0; i < 200_000 + calls; i++) x = i < 200_000 ? x * 0.5 + i : x + LongLoop(milliseconds);
        return x;
    }

    [Fact]
    public void ALoopInALoopHasEachCallOnce()
    {
        PprofResult result;
        using (var session = Pprof.Start(new PprofOptions { Cpu = _path, CpuSampler = CpuSampler.Auto }))
        {
            CallsOuter(3, 150);
            result = session.Stop();
        }
        SkipWithoutTheOsSampler(result);

        var p = KnownWorkloadTests.Read(_path);
        long all = 0, right = 0;
        var stacks = new Dictionary<string, long>();
        foreach (var s in p.Sample)
        {
            var functions = KnownWorkloadTests.Functions(p, s).Select(f => f[(f.LastIndexOf('.') + 1)..]).ToList();
            var loop = functions.IndexOf(nameof(LongLoop));
            if (loop < 0) continue;
            all += s.Value[^1];
            var calls = string.Join(" < ", functions.Skip(loop).Take(4));
            if (calls.StartsWith($"{nameof(LongLoop)} < {nameof(OuterLoop)} < {nameof(CallsOuter)} < {nameof(ALoopInALoopHasEachCallOnce)}", StringComparison.Ordinal)) right += s.Value[^1];
            stacks[calls] = stacks.GetValueOrDefault(calls) + s.Value[^1];
        }
        var got = string.Join("; ", stacks.Select(s => $"{s.Value / 1e6:0} ms in {s.Key}"));
        TestContext.Current.SendDiagnosticMessage(got);
        CallersAreThereOrTold(p, result, all, right, got);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double CallsDeep(int milliseconds) => LoopOverDeepCalls(milliseconds) + 1;

    // What the loop calls is called so often that it gets optimized code, which keeps no frame pointer of its own.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double LoopOverDeepCalls(int milliseconds)
    {
        var end = Stopwatch.GetTimestamp() + milliseconds * Stopwatch.Frequency / 1000;
        var x = 1.0;
        while (Stopwatch.GetTimestamp() < end) x = Deep1(x, 1, 2);
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static double Deep1(double x, int a, long b) => Deep2(x, a + 1, b) + 1;
    [MethodImpl(MethodImplOptions.NoInlining)] private static double Deep2(double x, int a, long b) => Deep3(x, a + 1, b) + 1;
    [MethodImpl(MethodImplOptions.NoInlining)] private static double Deep3(double x, int a, long b) => Deep4(x, a + 1, b) + 1;
    [MethodImpl(MethodImplOptions.NoInlining)] private static double Deep4(double x, int a, long b) => Step(x) + a + b;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // the caller is itself called through a delegate: only the stack tells it
    [InlineData(false, true)] // without the stacks: the call of the caller does
    [InlineData(true, true)]  // or nothing, and the profile says so
    public void ALoopOverOptimizedCallsKeepsItsCaller(bool callerThroughDelegate, bool smallBuffers)
    {
        Assert.SkipWhen(smallBuffers && !(OperatingSystem.IsLinux() && OsrCallers.Supported), "perf_event on x64");
        Func<int, double> call = callerThroughDelegate ? CallsDeep : LoopOverDeepCalls;
        PprofResult result;
        if (smallBuffers) PerfEventSource.TestMaxDataPages = 32;
        try
        {
            using var session = Pprof.Start(new PprofOptions { Cpu = _path, CpuSampler = CpuSampler.Auto });
            var thread = new Thread(() => ThroughHere(call, 600));
            thread.Start();
            thread.Join();
            result = session.Stop();
        }
        finally { PerfEventSource.TestMaxDataPages = null; }
        SkipWithoutTheOsSampler(result);

        var p = KnownWorkloadTests.Read(_path);
        long all = 0, right = 0;
        foreach (var s in p.Sample)
        {
            var functions = KnownWorkloadTests.Functions(p, s).ToList();
            var loop = functions.FindIndex(f => f.EndsWith("." + nameof(LoopOverDeepCalls), StringComparison.Ordinal));
            if (loop < 0) continue;
            all += s.Value[^1];
            if (loop + 1 < functions.Count && functions[loop + 1].EndsWith("." + (callerThroughDelegate ? nameof(CallsDeep) : nameof(ThroughHere)), StringComparison.Ordinal)) right += s.Value[^1];
        }
        var got = $"{all / 1e6:0} ms in the loop, {right / 1e6:0} with its caller right above it";
        TestContext.Current.SendDiagnosticMessage(got);
        if (callerThroughDelegate && smallBuffers) CallersAreToldWhereMissing(result, all, right, got);
        else if (smallBuffers)
        {
            Assert.True(LacksStacks(p));
            Assert.True(all > 0 && right >= 0.98 * all, got);
            Assert.False(CallersAreTold(result));
        }
        else CallersAreThereOrTold(p, result, all, right, got);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double ThroughHere(Func<int, double> call, int milliseconds) => call(milliseconds) + 1;

    [Theory]
    // On each CPU 32 pages for cpu and 256 for the context switches, as without the stacks; these take 256 more until the 32 go.
    [InlineData(false, 32, false)]
    [InlineData(false, 287, false)]
    [InlineData(false, 288, true)]
    [InlineData(true, 96, false)]
    [InlineData(true, 288, false)]
    [InlineData(true, 543, false)]
    [InlineData(true, 544, true)]
    public void TheStacksTakeOnlyTheLockedMemoryThatIsLeft(bool block, int dataPages, bool stacks)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && OsrCallers.Supported, "perf_event on x64");
        // The limit of the test and that of this machine both count. What the recording is without the stacks, here and now, is
        // what it has to be with them.
        var without = Record(noStacks: true);
        var with = Record(noStacks: false);
        Assert.Equal(without.Error, with.Error);
        Assert.Equal(without.Notes, with.Notes);
        Assert.False(without.Stacks);
        if (!stacks) Assert.False(with.Stacks);
        else Assert.SkipUnless(with.Stacks, "the locked-memory limit has no room for the stacks here");

        (string? Error, string Notes, bool Stacks) Record(bool noStacks)
        {
            var blockPath = _path + ".block";
            (PerfEventSource.TestMaxTotalDataPages, PerfEventSource.TestNoStacks) = (dataPages, noStacks);
            try
            {
                PprofResult result;
                try
                {
                    using var session = Pprof.Start(new PprofOptions { Cpu = _path, Block = block ? blockPath : null, CpuSampler = CpuSampler.Auto });
                    LongLoop(100);
                    result = session.Stop();
                }
                catch (ProfilerUnavailableException e) { return (e.Message, "", false); }
                Assert.All(result.Outputs, o => Assert.True(o.Written, o.Error?.Message));
                // Who sampled, and how large the buffers are: of both profiles.
                var notes = result.Outputs.SelectMany(o => o.Quality!.Issues.Where(i => i.Kind is QualityIssueKind.BufferReduced or QualityIssueKind.SamplerFallback or QualityIssueKind.ThreadsNotSampled)
                    .Select(i => $"{Path.GetExtension(o.Path)} {o.Quality.Source}: {i.Message}").DefaultIfEmpty($"{Path.GetExtension(o.Path)} {o.Quality.Source}"));
                return (null, string.Join("\n", notes), HasComment(KnownWorkloadTests.Read(_path), "stack-bytes=1024"));
            }
            finally
            {
                (PerfEventSource.TestMaxTotalDataPages, PerfEventSource.TestNoStacks) = (null, false);
                File.Delete(blockPath);
            }
        }
    }

    private struct Nested<T>;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double First<T>(long ticks) => ShortLoop<T>(ticks, first: true) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Second<T>(long ticks) => ShortLoop<T>(ticks, first: false) + 2;

    // What runs in the loop tells which call it is. The two calls are alike otherwise: the same code, frames and addresses.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double ShortLoop<T>(long ticks, bool first)
    {
        var end = Stopwatch.GetTimestamp() + ticks;
        var x = 1.0;
        while (Stopwatch.GetTimestamp() < end) x = first ? StepOfFirst(x) : StepOfSecond(x);
        return x + typeof(T).Name.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double StepOfFirst(double x)
    {
        for (var i = 0; i < 100; i++) x = Math.Sqrt(x + i);
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double StepOfSecond(double x)
    {
        for (var i = 0; i < 100; i++) x = Math.Sqrt(x + i);
        return x;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the locked-memory limit refuses the buffers that have room for a part of each stack
    public void NoCallGetsTheTimeOfTheNextOne(bool smallBuffers)
    {
        Assert.SkipWhen(smallBuffers && !(OperatingSystem.IsLinux() && OsrCallers.Supported), "perf_event on x64");
        if (smallBuffers) PerfEventSource.TestMaxDataPages = 32;
        try { CheckShortCalls(smallBuffers); }
        finally { PerfEventSource.TestMaxDataPages = null; }
    }

    private void CheckShortCalls(bool smallBuffers)
    {
        // Calls of 4 ms, one after the other through the same delegate call: a look at the stack some milliseconds after
        // the sample would find the next call in the same place. Each loop is called 24 times: more, and its code is no longer tier 0.
        var calls = new List<(Func<long, double> First, Func<long, double> Second)>();
        var type = typeof(int);
        for (var i = 0; i < 12; i++)
        {
            Func<long, double> Of(string name) => typeof(OsrCallerTests).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(type).CreateDelegate<Func<long, double>>();
            calls.Add((Of(nameof(First)), Of(nameof(Second))));
            type = typeof(Nested<>).MakeGenericType(type);
        }
        PprofResult result;
        using (var session = Pprof.Start(new PprofOptions { Cpu = _path, CpuSampler = CpuSampler.Auto }))
        {
            var thread = new Thread(() =>
            {
                foreach (var (first, second) in calls)
                    for (var i = 0; i < 24; i++) (i % 2 == 0 ? first : second)(Stopwatch.Frequency / 250);
            });
            thread.Start();
            thread.Join();
            result = session.Stop();
        }
        SkipWithoutTheOsSampler(result);

        var p = KnownWorkloadTests.Read(_path);
        long all = 0, right = 0, wrong = 0;
        foreach (var s in p.Sample)
        {
            var functions = KnownWorkloadTests.Functions(p, s).ToList();
            bool Has(string name) => functions.Exists(f => f.Contains("OsrCallerTests." + name, StringComparison.Ordinal));
            var (first, second) = (Has("StepOfFirst"), Has("StepOfSecond"));
            if (!first && !second) continue;
            all += s.Value[^1];
            if (Has(first ? "First" : "Second")) right += s.Value[^1];
            if (Has(first ? "Second" : "First")) wrong += s.Value[^1];
        }
        var got = $"{all / 1e6:0} ms in the loops, {right / 1e6:0} with the right caller, {wrong / 1e6:0} with the wrong one";
        TestContext.Current.SendDiagnosticMessage(got);
        Assert.True(wrong == 0, got);
        if (smallBuffers)
        {
            Assert.True(LacksStacks(p));
            CallersAreToldWhereMissing(result, all, right, got);
        }
        else CallersAreThereOrTold(p, result, all, right, got);
    }

    [Theory]
    // push rbp; sub rsp, 0x40; lea rbp, [rsp+0x40]
    [InlineData("55 48 83 EC 40 48 8D 6C 24 40", 0x40)]
    // push rbp; push r15; push rbx; sub rsp, 0x108; lea rbp, [rsp+0x118]
    [InlineData("55 41 57 53 48 81 EC 08 01 00 00 48 8D AC 24 18 01 00 00", 0x118)]
    // push rbp; mov rbp, rsp
    [InlineData("55 48 8B EC", 0)]
    // endbr64 first
    [InlineData("F3 0F 1E FA 55 48 83 EC 20 48 8D 6C 24 20", 0x20)]
    // The frame pointer is not where the caller's was pushed, or another prologue (a large frame is probed page by page).
    [InlineData("55 48 83 EC 40 48 8D 6C 24 20", null)]
    [InlineData("55 48 8D AC 24 00 F0 FF FF", null)]
    [InlineData("48 83 EC 28", null)]
    public void FrameOfATier0MethodIsReadFromItsPrologue(string code, int? offset) =>
        Assert.Equal(offset, X64.FramePointerOffset([.. Convert.FromHexString(code.Replace(" ", "")), .. new byte[16]]));

    [Fact]
    public void CallerTakesThePlaceOfTheTier0FrameOfTheSameMethodOnly()
    {
        const ulong Osr = 0x10, InOsr = 0x11, Tier0 = 0x20, Other = 0x30, Caller = 0x40, Outer = 0x50, Unknown = 0x60;
        ResolvedFrame Frame(ulong address, bool _) => address switch
        {
            Osr or InOsr => new(null, "Loop", "Loop", Osr: true),
            Tier0 => new(null, "Loop", "Loop"),
            Unknown => new(null, "0x60", "0x60", Unnamed: true),
            _ => new(null, $"{address}", $"{address}"),
        };
        ulong[] With(params ulong[] raw)
        {
            var repaired = 0;
            var stack = NativeProfileConverter.WithOsrCallers(raw, Frame, ref repaired, out var complete);
            Assert.Equal(stack.Contains(Caller) ? 1UL << (Array.IndexOf(stack, Caller) - 1) : 0, complete); // the frame right below the caller has it
            Assert.Equal(stack.Contains(Caller) ? 1 : 0, repaired);
            return stack;
        }
        ulong[] WithTwo(params ulong[] raw) => WithBits(0b1001, raw);
        ulong[] WithBits(ulong bits, params ulong[] raw)
        {
            var repaired = 0;
            var stack = NativeProfileConverter.WithOsrCallers(raw, Frame, ref repaired, out var complete);
            Assert.Equal((bits, 2), (complete, repaired));
            return stack;
        }
        // A loop in a loop, both in optimized code: the caller of the inner one is the optimized code of the outer one (InOsr),
        // and the tier-0 code of the outer one, right above, is the same call as that.
        Assert.Equal([Osr, InOsr, Caller, Outer], WithBits(0b11, Osr, Tier0, Tier0, Outer, SampleSet.OsrCaller(1, InOsr), SampleSet.OsrCaller(2, Caller)));
        Assert.Equal([Other, Tier0, InOsr, Caller, Outer], WithBits(0b110, Other, Tier0, Tier0, Outer, SampleSet.OsrCaller(1, InOsr), SampleSet.OsrCaller(2, Caller)));
        Assert.Equal([Osr, Caller, Outer], With(Osr, Tier0, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Other, Osr, Caller, Outer], With(Other, Osr, Tier0, Outer, SampleSet.OsrCaller(2, Caller)));
        // Without the optimized code below it (what the loop calls has no frame of its own), the tier-0 code is the method's frame.
        Assert.Equal([Other, Tier0, Caller, Outer], With(Other, Tier0, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Osr, Other, Caller, Outer], With(Osr, Other, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Other, Unknown, Outer], With(Other, Unknown, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Tier0, Outer], With(Tier0, Outer, SampleSet.OsrCaller(0, Caller)));
        // Two of them in one stack: each caller goes above its own frame.
        Assert.Equal([Osr, Caller, Other, Tier0, Caller, Outer], WithTwo(Osr, Tier0, Other, Tier0, Outer, SampleSet.OsrCaller(1, Caller), SampleSet.OsrCaller(3, Caller)));
        Assert.Equal([Osr, Tier0, Outer], With(Osr, Tier0, Outer, SampleSet.OsrCaller(1, Unknown)));
        Assert.Equal([Osr, Tier0, Outer], With(Osr, Tier0, Outer));
    }

    private sealed class Symbols(Dictionary<ulong, ResolvedFrame> frames, Dictionary<ulong, ulong> calls, ulong[] runtimeCalls) : ISymbolizer
    {
        public CodeMapping? MainMapping => null;
        public IReadOnlyCollection<CodeMapping> Mappings => [];
        public IEnumerable<string> Notes => [];
        public void Snapshot() { }
        public ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch) =>
            frames.TryGetValue(address, out var frame) ? frame : new(null, SampleSet.MarkerName(address)!, SampleSet.MarkerName(address)!);
        public ulong? CallTarget(ulong returnAddress, int epoch) => calls.TryGetValue(returnAddress, out var target) ? target : null;
        public bool CallsRuntime(ulong returnAddress, int epoch) => runtimeCalls.Contains(returnAddress);
    }

    // Calls: the return address after a call, and the start of the method that it calls (known where the call is direct).
    private static (Perftools.Profiles.Profile Profile, RecordingQuality Quality) Converted((ulong[] Stack, long Nanos)[] samples, Dictionary<ulong, ulong>? calls = null, bool stepsOver = true, ulong[]? runtimeCalls = null)
    {
        var set = new SampleSet { PeriodNanos = 1_000_000, Records = samples.Length, OsrStepsOverItsCaller = stepsOver };
        foreach (var (stack, nanos) in samples) set.Add(1, stack, nanos);
        var symbols = new Symbols(new()
        {
            [10] = new(null, "Loop", "Loop", Osr: true, Generated: true), [20] = new(null, "Loop", "Loop", Generated: true), [30] = new(null, "Loop", "Loop", Generated: true),
            [40] = new(null, "Outer", "Outer", Generated: true), [50] = new(null, "Root", "Root", Generated: true),
            [60] = new(null, "Callee", "Callee", Generated: true), [70] = new(null, "[libcoreclr.so]", "[libcoreclr.so]", Unnamed: true),
            // The first byte of each method, as the repair gives it (one more than its start).
            [101] = new(null, "Loop", "Loop"), [201] = new(null, "Outer", "Outer"), [301] = new(null, "stub X<PrecodeStub>", "stub X<PrecodeStub>"), [401] = new(null, "?", "?", Unnamed: true),
        }, calls ?? [], runtimeCalls ?? []);
        var builder = NativeProfileConverter.Convert(set, symbols);
        using var gz = new System.IO.Compression.GZipStream(new MemoryStream(builder.ToGzipBytes()), System.IO.Compression.CompressionMode.Decompress);
        return (Perftools.Profiles.Profile.Parser.ParseFrom(gz), builder.Quality!);
    }

    [Theory]
    // Outer calls Loop, which calls itself, and the inner call is in the long loop: 20 is its tier-0 code, 30 the outer call.
    [InlineData(new ulong[] { 10, 20, 40, 50 }, 1, 30ul, new ulong[] { 10, 30, 40, 50 })]
    // The same where nothing tells the caller: only the tier-0 code goes.
    [InlineData(new ulong[] { 10, 20, 40, 50 }, 0, 0ul, new ulong[] { 10, 40, 50 })]
    [InlineData(new ulong[] { 10, 20, 50 }, 1, 40ul, new ulong[] { 10, 40, 50 })]
    // The outer call is in its loop too.
    [InlineData(new ulong[] { 10, 20, 10, 20, 50 }, 3, 40ul, new ulong[] { 10, 10, 40, 50 })]
    public void ARecursiveCallerStaysInTheProfile(ulong[] walked, int frame, ulong caller, ulong[] expected)
    {
        var (p, _) = Converted([(frame == 0 ? walked : [.. walked, SampleSet.OsrCaller(frame, caller)], 1_000_000)]);
        Assert.Equal(expected, Addresses(p));
    }

    private static IEnumerable<ulong> Addresses(Perftools.Profiles.Profile p) => Assert.Single(p.Sample).LocationId.Select(id => p.Location.Single(l => l.Id == id).Address);

    [Theory]
    // 10 is the optimized code of Loop, 20 its tier-0 code; the walk steps over the caller. What Outer (40) or Root (50) calls tells it:
    [InlineData(new ulong[] { 10, 20, 40, 50 }, 40, 100, new ulong[] { 10, 101, 40, 50 }, false)] // Loop: it calls itself
    [InlineData(new ulong[] { 10, 20, 30, 40, 50 }, 30, 100, new ulong[] { 10, 101, 30, 40, 50 }, false)] // three calls deep
    [InlineData(new ulong[] { 10, 20, 50 }, 50, 200, new ulong[] { 10, 201, 50 }, false)] // another method
    // Or nothing does: a call through a delegate, a stub, code without a name.
    [InlineData(new ulong[] { 10, 20, 40, 50 }, 0, 0, new ulong[] { 10, 40, 50 }, true)]
    [InlineData(new ulong[] { 10, 20, 30, 40, 50 }, 0, 0, new ulong[] { 10, 30, 40, 50 }, true)]
    [InlineData(new ulong[] { 10, 20, 50 }, 50, 300, new ulong[] { 10, 50 }, true)]
    [InlineData(new ulong[] { 10, 20, 50 }, 50, 400, new ulong[] { 10, 401, 50 }, true)]
    // The walk ends, or was cut, at the tier-0 code.
    [InlineData(new ulong[] { 10, 20 }, 0, 0, new ulong[] { 10 }, true)]
    [InlineData(new ulong[] { 10, 20, SampleSet.TruncatedFrame }, 0, 0, new ulong[] { 10, 0 }, true)]
    public void TheCallerThatTheWalkStepsOverIsPutBackOrTold(ulong[] walked, int returnAddress, int method, ulong[] expected, bool told)
    {
        var (p, quality) = Converted([(walked, 1_000_000)], new() { [(ulong)returnAddress] = (ulong)method });
        Assert.Equal(expected.Length, Addresses(p).Count());
        if (!expected.Contains(0ul)) Assert.Equal(expected, Addresses(p));
        Assert.Equal(told, quality.Issues.Any(i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller")));
    }

    [Theory]
    // What the loop calls (60) has no frame of its own: the walk goes from it to the tier-0 code of Loop (20), which is at its
    // call into the runtime (the patchpoint), and steps over the caller as before.
    [InlineData(new ulong[] { 60, 20, 50 }, 50, 200, new ulong[] { 60, 20, 201, 50 }, false)]
    [InlineData(new ulong[] { 60, 20, 40, 50 }, 40, 100, new ulong[] { 60, 20, 101, 40, 50 }, false)] // Loop called itself
    [InlineData(new ulong[] { 60, 20, 50 }, 0, 0, new ulong[] { 60, 20, 50 }, true)]
    [InlineData(new ulong[] { 60, 20 }, 0, 0, new ulong[] { 60, 20 }, true)]
    // A call into the runtime that is still in the runtime (a helper, an allocation): every frame is there.
    [InlineData(new ulong[] { 70, 20, 40, 50 }, 40, 100, new ulong[] { 70, 20, 40, 50 }, false)]
    [InlineData(new ulong[] { 20, 40, 50 }, 40, 100, new ulong[] { 20, 40, 50 }, false)]
    public void TheTier0CodeAloneStandsForTheMethodAndItsCallerIsPutBackOrTold(ulong[] walked, int returnAddress, int method, ulong[] expected, bool told)
    {
        var (p, quality) = Converted([(walked, 1_000_000)], new() { [(ulong)returnAddress] = (ulong)method }, runtimeCalls: [20]);
        Assert.Equal(expected, Addresses(p));
        Assert.Equal(told, quality.Issues.Any(i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller")));
    }

    [Theory]
    // Loop calls itself, and both calls are in their long loop: the walk has the optimized code of the inner call (10), its
    // tier-0 code (20) and the tier-0 code of the outer call (20). The stacks give the caller of each: the optimized code of
    // the outer call (10), and Outer (40). Two calls of Loop, whether Outer calls it directly or not.
    [InlineData(true, true, new ulong[] { 10, 10, 40, 50 }, false)]
    [InlineData(true, false, new ulong[] { 10, 10, 40, 50 }, false)]
    // Without the stacks the tier-0 code of the outer call stands for it, and what Root calls is its caller.
    [InlineData(false, true, new ulong[] { 10, 20, 201, 50 }, false)]
    [InlineData(false, false, new ulong[] { 10, 20, 50 }, true)]
    public void ALoopInALoopIsTwoCalls(bool stacks, bool direct, ulong[] expected, bool told)
    {
        ulong[] walked = stacks ? [10, 20, 20, 50, SampleSet.OsrCaller(1, 10), SampleSet.OsrCaller(2, 40)] : [10, 20, 20, 50];
        var (p, quality) = Converted([(walked, 1_000_000)], direct ? new() { [40] = 100, [50] = 200 } : [], runtimeCalls: [20]);
        Assert.Equal(expected, Addresses(p));
        Assert.Equal(told, quality.Issues.Any(i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller")));
    }

    [Fact]
    public void WhereTheWalkShowsEachCallOnceASecondFrameIsARecursion()
    {
        // Windows, arm64: nothing is stepped over, so nothing goes and nothing is missing.
        var (p, quality) = Converted([([10, 20, 40, 50], 1_000_000)], stepsOver: false, runtimeCalls: [20]);
        Assert.Equal([10, 20, 40, 50], Addresses(p));
        Assert.Empty(quality.Issues);
        (p, quality) = Converted([([60, 20, 50], 1_000_000)], stepsOver: false, runtimeCalls: [20]);
        Assert.Equal([60, 20, 50], Addresses(p));
        Assert.Empty(quality.Issues);
    }

    [Theory]
    [InlineData(10, false)] // 1 %
    [InlineData(11, true)]
    public void CallersThatAreMissingInMoreThanOnePercentOfTheTimeAreTold(int missing, bool told)
    {
        var (_, quality) = Converted([([10, 20, 40, 50], missing), ([40, 50], 1000 - missing)]);
        Assert.Equal(told, quality.Issues.Any(i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller")));
        Assert.Equal(QualityLevel.Ok, quality.Level);
    }

    // A stack at 0x1000: a method that the loop calls, the optimized code of the loop, its tier-0 code (frame pointer 0x20 above
    // its stack pointer), which has saved its caller's frame pointer and has the return address into the caller above it.
    private const ulong StackPointer = 0x1000, Patchpoint = 0x77, Caller = 0xAA, Above = 0xBB;
    private static readonly ulong[] Memory =
    [
        0, 0x1018, 0x51,        // 0x1000: a local; 0x1008: the frame of the method called, which returns into the optimized code
        0x1060, Patchpoint,     // 0x1018: the frame of the optimized code: the frame pointer is that of the caller
        0, 0, 0, 0,             // 0x1028: the tier-0 code's
        0x1060, Caller,         // 0x1048
        0, 0x1090, Above,       // 0x1058, the caller's: 0x1060
    ];

    private static ulong[] WithCallers(ulong[] memory, Func<ulong, int?> offset, params ulong[] stack)
    {
        using var history = new JitCodeHistory("none");
        var room = new ulong[stack.Length + 4];
        stack.CopyTo(room, 0);
        return room[..new OsrCallers(history) { ReadOffset = offset }.Append(room, stack.Length, 0x1008, StackPointer, memory)];
    }

    [Fact]
    public void TheCallerIsReadFromTheStackOfTheSample()
    {
        static int? Offset(ulong returnAddress) => returnAddress == Patchpoint ? 0x20 : null;
        ulong[] walked = [0x50, 0x51, Patchpoint, Above];
        Assert.Equal([.. walked, SampleSet.OsrCaller(2, Caller)], WithCallers(Memory, Offset, walked));
        Assert.Equal([SampleSet.KernelFrame, .. walked, SampleSet.OsrCaller(3, Caller)], WithCallers(Memory, Offset, [SampleSet.KernelFrame, .. walked]));
        Assert.Equal(walked, WithCallers(Memory[..10], Offset, walked));           // the copy ends before the caller's return address
        Assert.Equal(walked, WithCallers(Memory, _ => 0x18, walked));              // the frame pointer that was saved is not there
        Assert.Equal([0x50, 0x52, Patchpoint, Above], WithCallers(Memory, Offset, 0x50, 0x52, Patchpoint, Above)); // another stack
        Assert.Equal(walked, WithCallers([], Offset, walked));
    }

    [Fact]
    public void AMethodInReusedMemoryIsReadAgain()
    {
        var dump = Path.ChangeExtension(_path, ".dump");
        byte[] Method(ulong time, string name) =>
        [
            .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes((uint)(56 + name.Length + 1)), .. BitConverter.GetBytes(time),
            .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0x40ul), .. BitConverter.GetBytes(0x40ul),
            .. BitConverter.GetBytes(0x100ul), .. BitConverter.GetBytes(1ul), .. System.Text.Encoding.ASCII.GetBytes(name), 0,
        ];
        try
        {
            File.WriteAllBytes(dump, [.. BitConverter.GetBytes(0x4A695444u), .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(40u), .. new byte[28], .. Method(10, "first")]);
            using var history = new JitCodeHistory(dump);
            int? offset = null;
            var reads = 0;
            var callers = new OsrCallers(history) { ReadOffset = _ => { reads++; return offset; } };
            int Found()
            {
                ulong[] stack = [0x50, 0x51, Patchpoint, Above, 0, 0];
                return callers.Append(stack, 4, 0x1008, StackPointer, Memory) - 4;
            }
            Assert.Equal((0, 0), (Found(), Found())); // "first" has no patchpoint there
            var before = reads;
            Assert.Equal(0, Found());
            Assert.Equal(before, reads);
            using (var file = new FileStream(dump, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) file.Write(Method(20, "second"));
            history.Update();
            offset = 0x20;
            Assert.Equal(1, Found());
        }
        finally { File.Delete(dump); }
    }

    [Fact]
    public void CutStackWithACallerAfterItIsStillCut()
    {
        var set = new SampleSet { PeriodNanos = 1 };
        set.Add(1, [0x10, 0x20, SampleSet.TruncatedFrame, SampleSet.OsrCaller(1, 0x40)]);
        set.Add(1, [0x10, 0x20, SampleSet.TruncatedFrame, 0x40 | SampleSet.LinkRegisterTag]);
        set.Add(1, [0x10, 0x20, SampleSet.OsrCaller(1, 0x40)]);
        Assert.Equal(2, set.Truncated);
    }
}
