using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace DotNetPprof.Tests;

/// <summary>A cpu profile has only calls that the program makes, and gives a call no line when its line is not known.</summary>
[Collection(nameof(LifecycleState))]
public sealed class CallerTests : IDisposable
{
    private readonly string _path = Path.Combine(Directory.CreateTempSubdirectory("dotnet-pprof-callers-").FullName, "cpu.pb.gz");
    private static double s_sink;

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true); } catch (IOException) { }
    }

    // The last call of a void method is a jump in optimized code: Steps has no frame while Second runs, and the OS
    // sampler puts it back from the call in its caller, at its first byte. That byte belongs to the line of First.
    // (Not NoInlining: the JIT makes no such jump from a method that has it. AggressiveOptimization is not inlined either.)
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Steps()
    {
        First();
        Second();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void First() => Compute(20_000);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Second() => Compute(40_000);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Compute(int iterations)
    {
        var x = 1.0;
        for (var i = 0; i < iterations; i++) x = x * 1.0000001 + 1;
        s_sink += x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(TimeSpan time)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < time;) Steps();
    }

    [Theory]
    [InlineData(CpuSampler.Auto)]
    [InlineData(CpuSampler.Runtime)]
    public void AProfileHasOnlyTheCallsOfTheProgram(CpuSampler sampler)
    {
        // Until the optimized code runs.
        for (var i = 0; i < 6; i++) { Run(TimeSpan.FromMilliseconds(150)); Thread.Sleep(50); }
        PprofOutput output;
        using (var session = Pprof.Start(new() { Cpu = _path, CpuSampler = sampler }))
        {
            Run(TimeSpan.FromSeconds(1));
            output = Assert.Single(session.Stop().Outputs);
        }
        Assert.True(output.Written, output.Error?.Message);

        var p = KnownWorkloadTests.Read(_path);
        var functions = p.Function.ToDictionary(f => f.Id, f => p.StringTable[(int)f.Name]);
        var locations = p.Location.ToDictionary(l => l.Id);
        Assert.All(p.Location, l => Assert.Single(l.Line)); // a frame per call: no inlined method is guessed
        const string Type = "DotNetPprof.Tests.CallerTests.";
        string Name(ulong location) => functions[locations[location].Line[0].FunctionId];
        var firstLines = new HashSet<long>();
        var secondLines = new HashSet<long>();
        var seen = 0;
        foreach (var sample in p.Sample)
        {
            for (var i = 0; i + 1 < sample.LocationId.Count; i++)
            {
                var callee = Name(sample.LocationId[i]);
                if (callee != Type + "First" && callee != Type + "Second") continue;
                seen++;
                var caller = Name(sample.LocationId[i + 1]);
                Assert.True(caller is Type + "Steps" or Type + "Run", $"{callee} is called by {caller}"); // Run: Steps jumped to Second
                var line = locations[sample.LocationId[i + 1]].Line[0].Line_;
                if (caller == Type + "Steps" && line != 0) (callee == Type + "First" ? firstLines : secondLines).Add(line);
            }
        }
        Assert.True(seen > 0, "neither method is in the profile");
        Assert.Empty(firstLines.Intersect(secondLines));
    }
}
