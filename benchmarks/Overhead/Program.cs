using System.Diagnostics;
using System.Runtime.CompilerServices;
using DotNetPprof;

// What a recording costs the app it profiles. A fixed CPU-bound workload that allocates nothing runs on
// every core, without a profile and then with each set of profiles. Per scenario:
//   slowdown  how much longer the workload takes (median of the runs)
//   cpu       CPU time of the whole process beyond the workload's (the profiler's threads, EventPipe, the kernel's sampling)
//   alloc     bytes allocated while recording (the workload allocates none, so it is all the profiler's)
//   stop      time and bytes of Dispose: stopping, converting and writing the files
//
//   Overhead [--seconds 3] [--runs 5] [--scenario cpu,cpu+wall+block,...] [--threads N]
var seconds = Arg("--seconds", 3.0);
var runs = (int)Arg("--runs", 5.0);
var threads = (int)Arg("--threads", Environment.ProcessorCount);
var only = ArgText("--scenario")?.Split(',');
var dir = Path.Combine(Path.GetTempPath(), $"dotnet-pprof-overhead-{Environment.ProcessId}");
Directory.CreateDirectory(dir);

var aot = !RuntimeFeature.IsDynamicCodeSupported;
var scenarios = new List<(string Name, Func<PprofOptions>? Options)>
{
    ("none", null),
    ("cpu", () => new() { Cpu = Path.Combine(dir, "cpu.pb.gz") }),
    ("wall", () => new() { Wall = Path.Combine(dir, "wall.pb.gz") }),
    ("block", () => new() { Block = Path.Combine(dir, "block.pb.gz") }),
    ("cpu+wall+block", () => new() { Cpu = Path.Combine(dir, "cpu.pb.gz"), Wall = Path.Combine(dir, "wall.pb.gz"), Block = Path.Combine(dir, "block.pb.gz") }),
};
if (!aot)
{
    scenarios.Add(("cpu(runtime)", () => new() { Cpu = Path.Combine(dir, "cpu.pb.gz"), CpuSampler = CpuSampler.Runtime }));
    scenarios.Add(("allocs", () => new() { Allocs = Path.Combine(dir, "allocs.pb.gz") }));
}
if (only is not null) scenarios = scenarios.Where(s => s.Name == "none" || only.Contains(s.Name)).ToList();

// Size the work so that one run takes about --seconds without a profile.
Workload.Calibrate(threads, seconds);
if (args.Contains("--dogfood"))
{
    // One recording of the scenario, for a profiler attached from outside (DotNetPprof.Benchmarks dogfood).
    using (Pprof.Start(scenarios.Single(s => s.Name == only![0]).Options!()))
    {
        Console.WriteLine("recording");
        Workload.Run();
    }
    return;
}
Console.WriteLine($"# {(aot ? "NativeAOT" : "JIT")} {Environment.Version}, {threads} threads x {Workload.Iterations} iterations, {runs} runs, {Environment.ProcessorCount} CPUs");
Console.WriteLine($"{"scenario",-16} {"wall ms",9} {"slowdown",9} {"cpu ms",9} {"extra cpu",10} {"alloc KB",10} {"gc0",4} {"start ms",9} {"stop ms",8} {"stop KB",9} {"files KB",9} {"user ms",8} {"sys ms",7}");

double? baseWall = null, baseCpu = null;
foreach (var (name, options) in scenarios)
{
    // A first run warms up the code paths (JIT, file system caches), not measured.
    Run(options);
    var results = Enumerable.Range(0, runs).Select(_ => Run(options)).ToList();
    var wall = Median(results.Select(r => r.WallMs));
    var cpu = Median(results.Select(r => r.CpuMs));
    baseWall ??= wall;
    baseCpu ??= cpu;
    Console.WriteLine($"{name,-16} {wall,9:0} {(wall / baseWall.Value - 1) * 100,8:0.0}% {cpu,9:0} {(cpu / baseCpu.Value - 1) * 100,9:0.0}% " +
        $"{Median(results.Select(r => r.AllocKB)),10:0} {Median(results.Select(r => (double)r.Gc0)),4:0} {Median(results.Select(r => r.StartMs)),9:0.0} " +
        $"{Median(results.Select(r => r.StopMs)),8:0} {Median(results.Select(r => r.StopKB)),9:0} {Median(results.Select(r => r.FilesKB)),9:0} {Median(results.Select(r => r.UserMs)),8:0} {Median(results.Select(r => r.SysMs)),7:0}");
}
Directory.Delete(dir, true);

static RunResult Run(Func<PprofOptions>? options)
{
    // Under JIT, code of the last stop is tiered up in the background a little later: not in this run.
    Thread.Sleep(1000);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    var gc0 = GC.CollectionCount(0);
    var t0 = Stopwatch.GetTimestamp();
    var session = options is null ? null : Pprof.Start(options());
    var startMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

    var threads0 = ThreadCpu();
    var (user0, sys0) = ProcessCpu();
    var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
    var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
    var sw = Stopwatch.StartNew();
    Workload.Run();
    var wallMs = sw.Elapsed.TotalMilliseconds;
    var alloc1 = GC.GetTotalAllocatedBytes(precise: true);
    var cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds;
    var (user1, sys1) = ProcessCpu();
    if (Environment.GetEnvironmentVariable("OVERHEAD_THREADS") == "1")
        foreach (var (comm, ms) in ThreadCpu()) { var d = ms - threads0.GetValueOrDefault(comm); if (d > 0) Console.Error.WriteLine($"  thread {comm}: {d} ms"); }
    var gc = GC.CollectionCount(0) - gc0;

    var t1 = Stopwatch.GetTimestamp();
    session?.Dispose();
    var stopMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
    var alloc2 = GC.GetTotalAllocatedBytes(precise: true);
    var files = session?.Paths.Sum(p => new FileInfo(p).Length) ?? 0;
    return new RunResult(wallMs, cpuMs, (alloc1 - alloc0) / 1024.0, gc, startMs, stopMs, (alloc2 - alloc1) / 1024.0, files / 1024.0,
        user1 - user0, sys1 - sys0);
}

// CPU time (utime + stime, ms) per thread name, of the threads alive now.
static Dictionary<string, double> ThreadCpu()
{
    var result = new Dictionary<string, double>();
    if (!OperatingSystem.IsLinux()) return result;
    foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(dir, "stat"));
            var comm = stat[(stat.IndexOf('(') + 1)..stat.LastIndexOf(')')];
            var f = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            result[comm] = result.GetValueOrDefault(comm) + (long.Parse(f[11]) + long.Parse(f[12])) * 10.0;
        }
        catch (IOException) { }
    }
    return result;
}

// utime and stime of the process (Linux), in ms: where the extra CPU time goes, the app or the kernel.
static (double User, double Sys) ProcessCpu()
{
    if (!OperatingSystem.IsLinux()) return (0, 0);
    var stat = File.ReadAllText("/proc/self/stat");
    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
    return (long.Parse(fields[11]) * 10.0, long.Parse(fields[12]) * 10.0); // USER_HZ is 100
}

static double Median(IEnumerable<double> values)
{
    var sorted = values.Order().ToArray();
    return sorted[sorted.Length / 2];
}

double Arg(string name, double fallback) => ArgText(name) is { } v ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : fallback;
string? ArgText(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

record RunResult(double WallMs, double CpuMs, double AllocKB, int Gc0, double StartMs, double StopMs, double StopKB, double FilesKB, double UserMs, double SysMs);

/// <summary>CPU-bound work through a few levels of calls (realistic stacks), allocating nothing.</summary>
static class Workload
{
    private static int s_threads;
    public static long Iterations { get; private set; }
    private static readonly ulong[][] Data = Enumerable.Range(0, 64).Select(i => Enumerable.Range(0, 4096).Select(j => (ulong)(i * 7919 + j)).ToArray()).ToArray();

    public static void Calibrate(int threads, double seconds)
    {
        s_threads = threads;
        Iterations = 200;
        Run(); // JIT and tiering
        Run();
        Iterations = 2000;
        var sw = Stopwatch.StartNew();
        Run();
        Iterations = Math.Max(1, (long)(Iterations * seconds * 1000 / sw.Elapsed.TotalMilliseconds));
        Run();
    }

    public static void Run()
    {
        var workers = new Thread[s_threads];
        for (var t = 0; t < workers.Length; t++)
        {
            var seed = t;
            workers[t] = new Thread(() =>
            {
                ulong sink = 0;
                for (long i = 0; i < Iterations; i++) sink += Level1(Data[(seed + i) & 63], (int)i);
                GC.KeepAlive(sink);
            }) { Name = "worker" };
            workers[t].Start();
        }
        foreach (var w in workers) w.Join();
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static ulong Level1(ulong[] d, int i) => (i % 3) switch { 0 => Level2a(d, i), 1 => Level2b(d, i), _ => Level2c(d, i) };
    [MethodImpl(MethodImplOptions.NoInlining)] private static ulong Level2a(ulong[] d, int i) => Hash(d, 0) ^ Level3(d, i);
    [MethodImpl(MethodImplOptions.NoInlining)] private static ulong Level2b(ulong[] d, int i) => Hash(d, 1) + Level3(d, i);
    [MethodImpl(MethodImplOptions.NoInlining)] private static ulong Level2c(ulong[] d, int i) => Level3(d, i) * 3;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ulong Level3(ulong[] d, int i) => (i & 1) == 0 ? Hash(d, 2) : Mix(d);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Hash(ulong[] d, ulong salt)
    {
        var h = 14695981039346656037UL ^ salt;
        foreach (var x in d) h = (h ^ x) * 1099511628211UL;
        return h;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Mix(ulong[] d)
    {
        ulong a = 0;
        for (var j = 0; j < d.Length; j++) a = ulong.RotateLeft(a + d[j], 13) ^ (ulong)j;
        return a;
    }
}
