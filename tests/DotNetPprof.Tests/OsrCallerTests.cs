using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>The caller of a method whose loop the runtime moved to optimized code while it ran (OSR).</summary>
[Collection(nameof(LifecycleState))]
public sealed class OsrCallerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"dotnet-pprof-osr-{Guid.NewGuid():N}.pb.gz");

    public void Dispose() => File.Delete(_path);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Import(int milliseconds) => LongLoop(milliseconds) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Report(int milliseconds) => LongLoop(milliseconds) + 2;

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
        int[] milliseconds = [300, 100];
        PprofResult result;
        using (var session = Pprof.Start(new PprofOptions { Cpu = _path, CpuSampler = CpuSampler.Auto }))
        {
            var thread = new Thread(() => { for (var i = 0; i < 8; i++) callers[i % 2](milliseconds[i % 2]); });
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
            if (!functions.Exists(f => f.EndsWith(".LongLoop", StringComparison.Ordinal))) continue;
            all += s.Value[^1];
            Assert.DoesNotMatch(@"^\[(libcoreclr|coreclr|KERNEL32|ntdll)\.", functions[^1]); // a stack begins at .NET code, on every OS
            if (functions.Exists(f => f.EndsWith(".Import", StringComparison.Ordinal))) import += s.Value[^1];
            if (functions.Exists(f => f.EndsWith(".Report", StringComparison.Ordinal))) report += s.Value[^1];
        }
        var got = $"{all / 1e6:0} ms in the loop, {import / 1e6:0} of it from Import, {report / 1e6:0} from Report";
        TestContext.Current.SendDiagnosticMessage(got);
        Assert.True(import + report >= 0.98 * all && import + report <= all, got);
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
        if (smallBuffers) DotNetPprof.Native.Sampling.Linux.PerfEventSource.TestMaxDataPages = 32;
        try { CheckShortCalls(smallBuffers); }
        finally { if (smallBuffers) DotNetPprof.Native.Sampling.Linux.PerfEventSource.TestMaxDataPages = null; }
    }

    private void CheckShortCalls(bool callersAreMissing)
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
        Assert.True(all > 0, got);
        if (callersAreMissing) Assert.Contains(result.Outputs[0].Quality!.Issues, i => i.Kind == QualityIssueKind.StacksTruncated && i.Message.Contains("direct caller"));
        else Assert.True(right >= 0.98 * all, got);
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
        const ulong Osr = 0x10, Tier0 = 0x20, Other = 0x30, Caller = 0x40, Outer = 0x50, Unknown = 0x60;
        ResolvedFrame Frame(ulong address, bool _) => address switch
        {
            Osr => new(null, "Loop", "Loop", Osr: true),
            Tier0 => new(null, "Loop", "Loop"),
            Unknown => new(null, "0x60", "0x60", Unnamed: true),
            _ => new(null, $"{address}", $"{address}"),
        };
        ulong[] With(params ulong[] raw)
        {
            var repaired = 0;
            var stack = NativeProfileConverter.WithOsrCallers(raw, Frame, ref repaired, out var complete);
            Assert.Equal(stack.Contains(Caller), complete != 0);
            Assert.Equal(stack.Contains(Caller) ? 1 : 0, repaired);
            return stack;
        }
        Assert.Equal([Osr, Caller, Outer], With(Osr, Tier0, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Other, Osr, Caller, Outer], With(Other, Osr, Tier0, Outer, SampleSet.OsrCaller(2, Caller)));
        Assert.Equal([Other, Tier0, Outer], With(Other, Tier0, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Osr, Other, Outer], With(Osr, Other, Outer, SampleSet.OsrCaller(1, Caller)));
        Assert.Equal([Osr, Tier0, Outer], With(Osr, Tier0, Outer, SampleSet.OsrCaller(1, Unknown)));
        Assert.Equal([Osr, Tier0, Outer], With(Osr, Tier0, Outer));
    }

    private sealed class Symbols(Dictionary<ulong, ResolvedFrame> frames) : ISymbolizer
    {
        public CodeMapping? MainMapping => null;
        public IReadOnlyCollection<CodeMapping> Mappings => [];
        public IEnumerable<string> Notes => [];
        public void Snapshot() { }
        public ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch) => frames[address];
        public ulong? CallTarget(ulong returnAddress, int epoch) => null;
    }

    private static (Perftools.Profiles.Profile Profile, RecordingQuality Quality) Converted(params (ulong[] Stack, long Nanos)[] samples)
    {
        var set = new SampleSet { PeriodNanos = 1_000_000, Records = samples.Length };
        foreach (var (stack, nanos) in samples) set.Add(1, stack, nanos);
        var symbols = new Symbols(new()
        {
            [10] = new(null, "Loop", "Loop", Osr: true), [20] = new(null, "Loop", "Loop"), [30] = new(null, "Loop", "Loop"),
            [40] = new(null, "Outer", "Outer"), [50] = new(null, "Root", "Root"),
        });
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
        var (p, _) = Converted((frame == 0 ? walked : [.. walked, SampleSet.OsrCaller(frame, caller)], 1_000_000));
        Assert.Equal(expected, Assert.Single(p.Sample).LocationId.Select(id => p.Location.Single(l => l.Id == id).Address));
    }

    [Theory]
    [InlineData(10, false)] // 1 %
    [InlineData(11, true)]
    public void CallersThatAreMissingInMoreThanOnePercentOfTheTimeAreTold(int missing, bool told)
    {
        var (_, quality) = Converted(([10, 20, 40, 50], missing), ([40, 50], 1000 - missing));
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

    [Theory]
    // 516 KB per CPU, and of 8 MB or 64 KB for the process a CPU's share.
    [InlineData("8388608", 4, true)]
    [InlineData("8388608", 16, false)]
    [InlineData("65536", 1, false)]
    [InlineData("unlimited", 64, true)]
    public void TheLargerBufferLeavesRoomForTheOffCpuSampler(string limit, int cpus, bool room) =>
        Assert.Equal(room, DotNetPprof.Native.Sampling.Linux.PerfEventSource.LockedMemoryAllows((2 + 128 + 256) * 4096, 516 * 1024,
            $"Max processes             62800                62800                processes\nMax locked memory         {limit,-20} {limit,-20} bytes\n", cpus));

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
