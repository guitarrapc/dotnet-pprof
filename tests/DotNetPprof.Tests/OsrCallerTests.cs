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
        Assert.SkipUnless(Assert.Single(result.Outputs).Quality!.Source == ProfileSource.Os, "the OS sampler cannot run here");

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
        // Not all: the sampler looks a few milliseconds later, when a call near its end is over.
        Assert.True(import + report >= 0.85 * all && import + report <= all, got);
        Assert.True((double)import / (import + report) is > 0.68 and < 0.82, got);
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
            var stack = NativeProfileConverter.WithOsrCallers(raw, Frame, ref repaired);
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
