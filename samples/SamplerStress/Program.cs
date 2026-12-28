using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.MacOS;

// Checks of the macOS CPU sampler that a unit test is too short for.
//   SamplerStress stress <seconds> [period in ms, or "runtime": the runtime's sampler, or "none", for comparison]
//                                    every kind of work that takes locks in the runtime or the OS, while the sampler
//                                    runs: exit code 2 when a worker made no progress for 40 s, or when the sampler
//                                    stopped a thread for more than 100 ms
//   SamplerStress exit <times> ["none"]       the process ends while the sampler runs, in every way there is: exit code 2 when it hangs
//   SamplerStress none <seconds>     the same work without a sampler: what the runtime does on its own
var mode = args.Length > 0 ? args[0] : "stress";
var seconds = args.Length > 1 && int.TryParse(args[1], out var number) ? number : 30;
return mode switch
{
    "stress" => Stress.Run(seconds, args.Length > 2 ? args[2] : "1"),
    "exit" => Exits.Run(seconds, sampler: args is not [.., "none"]),
    "exit-child" => Exits.Child(args[1], sampler: args is not [.., "none"]),
    "none" => Stress.Run(seconds, "none"),
    _ => 1,
};

static class AsyncWork
{
    public static async Task Tasks() { await Task.Yield(); await Task.Run(() => Thread.SpinWait(200)); }
}

static unsafe partial class Stress
{
    private sealed class Worker { public required string Name; public required Action Step; public long Steps; public long LastSteps; public long LastChange; }

    public static int Run(int seconds, string sampler = "1")
    {
        var workers = new List<Worker>();
        void Add(string name, int count, Action step) { for (var i = 0; i < count; i++) workers.Add(new Worker { Name = name, Step = step }); }
        var cores = Environment.ProcessorCount;
        Add("allocate", cores, Allocate);
        Add("gc0", 1, () => GC.Collect(0));
        Add("gc2", 1, () => { GC.Collect(2, GCCollectionMode.Forced, blocking: true); Thread.Sleep(5); });
        Add("gcBackground", 1, () => { GC.Collect(2, GCCollectionMode.Optimized, blocking: false); Thread.Sleep(3); });
        Add("exception", 2, Throw);
        Add("jit", 2, Jit);
        Add("assembly", 1, LoadAssembly);
        Add("thread", 2, StartThreads);
        Add("lock", cores, Contend);
        Add("heap", 2, NativeHeap);
        Add("loader", 1, Library);
        Add("hash", 2, () => SHA256.HashData(s_bytes));
        Add("pool", 1, Pool);
        Add("sleep", 200, () => Thread.Sleep(20));
        // .NET 10 on macOS can hang by itself when a thread calls itself without a pause while GCs run: the GC never gets
        // that thread to stop ("DEEP=1 SamplerStress none 60" shows it).
        if (Environment.GetEnvironmentVariable("DEEP") == "1") Add("deep", 2, () => Deep(2000));

        var stop = false;
        var threads = workers.Select(w => new Thread(() => { while (!Volatile.Read(ref stop)) { w.Step(); Interlocked.Increment(ref w.Steps); } }, 4 << 20) { IsBackground = true, Name = "w " + w.Name }).ToArray();
        var frozen = "";
        // The watch must not need the runtime: it is a managed thread too, so the caller of this program has a time limit.
        foreach (var t in threads) t.Start();
        Thread.Sleep(500);

        var end = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
        var recordings = 0;
        ulong heldMost = 0, rescued = 0;
        // Stretches with the sampler and without, in turn: the work of a crowded machine goes up and down.
        List<Dictionary<string, double>> under = [], rates = [];
        while (Stopwatch.GetTimestamp() < end && frozen == "")
        {
            if (sampler == "none")
            {
                Thread.Sleep(1000);
                frozen = Check(workers);
            }
            else if (sampler != "runtime")
            {
                if (recordings % 2 == 1) rates.Add(Measure(workers, 2_000));
                using var source = new MacCpuSource(long.Parse(sampler) * 1_000_000);
                source.Start();
                source.OpenWindow(Stopwatch.GetTimestamp());
                if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                frozen = Check(workers);
                source.CloseWindow(Stopwatch.GetTimestamp());
                var set = source.Stop();
                recordings++;
                var s = source.Statistics;
                heldMost = Math.Max(heldMost, s.HeldMaxNanos); rescued += s.Rescued;
                if (recordings % 4 != 0) continue;
                Console.WriteLine($"{recordings} recordings, the last: {s.Samples} samples in {s.Ticks} ticks, skipped {s.Skipped}, lost {s.Lost}, failed {s.Failed}, up to {s.MostThreads} threads, " +
                    $"stopped for {s.HeldTotalNanos / 1e3 / Math.Max(1, s.Samples + s.Skipped):0.0} us on average, {s.HeldMaxNanos / 1e3:0} us at most, {s.Rescued} resumed by the watcher, after a wait of up to {s.WaitMaxNanos / 1e3:0} us; " +
                    $"the sampler used {100.0 * s.CpuNanos / Math.Max(1, s.ElapsedNanos):0.0} % of a core (its watching thread {100.0 * s.WatcherCpuNanos / Math.Max(1, s.ElapsedNanos):0.0} %); {set.Truncated} stacks not to the root; {GC.CollectionCount(0)} GCs");
            }
            else
            {
                if (recordings % 2 == 1) rates.Add(Measure(workers, 2_000));
                using (DotNetPprof.Pprof.Start(new() { Cpu = Path.Combine(Path.GetTempPath(), $"stress-{Environment.ProcessId}.pb.gz"), CpuSampler = DotNetPprof.CpuSampler.Runtime }))
                    if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                frozen = Check(workers);
                recordings++;
            }
        }
        if (frozen != "") { Console.WriteLine("FROZEN: " + frozen); Environment.Exit(2); }
        Console.WriteLine("steps a second without and with the sampler:");
        foreach (var name in workers.Select(w => w.Name).Distinct())
        {
            double without = rates.Select(r => r[name]).DefaultIfEmpty().Average(), with = under.Select(r => r[name]).DefaultIfEmpty().Average();
            Console.WriteLine($"  {name,-14} {without,12:0} {with,12:0} {with / without,8:0.00}  ({string.Join(' ', rates.Zip(under, (a, b) => $"{b[name] / a[name]:0.00}"))})");
        }
        Volatile.Write(ref stop, true);
        foreach (var t in threads) if (!t.Join(10_000)) { Console.WriteLine($"FROZEN at the end: {t.Name}"); Environment.Exit(2); }
        // A thread that the sampler holds for long is the harm that this run looks for (0.7 s before the watching thread).
        if (heldMost > 100_000_000) { Console.WriteLine($"HELD: the sampler stopped a thread for {heldMost / 1e6:0} ms"); return 2; }
        Console.WriteLine($"ok: {recordings} recordings, {threads.Length} workers; the longest time that one stood still: {s_longest.Seconds:0.0} s ({s_longest.Name})" +
            (sampler is not ("none" or "runtime") ? $"; the sampler stopped a thread for {heldMost / 1e3:0} us at most, {rescued} resumed by the watcher" : ""));
        return 0;
    }

    private static Dictionary<string, double> Measure(List<Worker> workers, int milliseconds)
    {
        var before = workers.Select(w => Interlocked.Read(ref w.Steps)).ToArray();
        var clock = Stopwatch.StartNew();
        Thread.Sleep(milliseconds);
        return workers.Select((w, i) => (w.Name, Rate: (Interlocked.Read(ref w.Steps) - before[i]) / clock.Elapsed.TotalSeconds)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Sum(x => x.Rate));
    }

    // Locks are not fair: with 220 threads on the 3 or 4 virtual cores of a Mac runner, a thread can wait for its turn for
    // more than 10 s, also without a sampler.
    private const int Patience = 40;
    private static (double Seconds, string Name) s_longest;
    private static long s_lastCheck, s_firstCheck;

    private static string Check(List<Worker> workers)
    {
        var now = Stopwatch.GetTimestamp();
        var frozen = "";
        var moved = 0;
        foreach (var w in workers)
        {
            var steps = Interlocked.Read(ref w.Steps);
            if (steps != w.LastSteps || w.LastChange == 0) { (w.LastSteps, w.LastChange) = (steps, now); moved++; }
            // Not one step in 40 s (see Patience), and in 30 times what a step of this worker takes on this
            // machine: with 50 times as many threads as cores, a worker that starts threads took 16 s for a step on a
            // runner, with or without a sampler.
            else if (Stopwatch.GetElapsedTime(w.LastChange).TotalSeconds is var still)
            {
                if (still > s_longest.Seconds) s_longest = (still, w.Name);
                if (frozen == "" && still > Patience &&
                    still > 30 * Stopwatch.GetElapsedTime(s_firstCheck, now).TotalSeconds / Math.Max(1, steps)) frozen = w.Name;
            }
        }
        if (s_firstCheck == 0) s_firstCheck = now;
        var gap = s_lastCheck == 0 ? 0 : Stopwatch.GetElapsedTime(s_lastCheck, now).TotalSeconds;
        if (frozen != "" || gap > 10) Console.WriteLine($"DIAGNOSE: {gap:0.0} s since the last check, {moved} of {workers.Count} workers have moved since then; frozen: '{frozen}'");
        s_lastCheck = now;
        return frozen;
    }

    private static readonly byte[] s_bytes = new byte[32 << 10];
    private static readonly Lock s_lock = new();
    private static readonly object s_monitor = new();
    private static readonly Dictionary<int, string> s_shared = [];
    [ThreadStatic] private static object?[]? t_keep;

    private static void Allocate()
    {
        var keep = t_keep ??= new object?[1000];
        for (var i = 0; i < 1000; i++) keep[i] = new byte[Random.Shared.Next(16, 2000)];
        if (Random.Shared.Next(100) == 0) keep[0] = new byte[200_000];
    }

    private static void Throw()
    {
        for (var i = 0; i < 20; i++)
            try { Inner(5); } catch (InvalidOperationException) { }
        static void Inner(int depth) { if (depth == 0) throw new InvalidOperationException(); try { Inner(depth - 1); } finally { GC.KeepAlive(depth); } }
    }

    private static void Jit()
    {
        var method = new DynamicMethod("dyn", typeof(int), [typeof(int)]);
        var il = method.GetILGenerator();
        var loop = il.DefineLabel();
        var sum = il.DeclareLocal(typeof(int));
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, sum); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, sum);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Starg_S, (byte)0);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brtrue, loop);
        il.Emit(OpCodes.Ldloc, sum); il.Emit(OpCodes.Ret);
        method.CreateDelegate<Func<int, int>>()(100_000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadAssembly()
    {
        var context = new AssemblyLoadContext("stress", isCollectible: true);
        var assembly = context.LoadFromAssemblyPath(typeof(Stress).Assembly.Location);
        assembly.GetType("Stress")!.GetMethod("Throw", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        context.Unload();
    }

    private static void StartThreads()
    {
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => { Allocate(); Thread.SpinWait(1000); })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
    }

    private static void Contend()
    {
        for (var i = 0; i < 100; i++)
        {
            lock (s_lock) s_shared[i % 50] = "x" + i;
            lock (s_monitor) { s_shared.TryGetValue(3, out _); if (i % 50 == 0) Monitor.PulseAll(s_monitor); }
        }
    }

    private static void NativeHeap()
    {
        var blocks = stackalloc void*[64];
        for (var round = 0; round < 50; round++)
        {
            for (var i = 0; i < 64; i++) blocks[i] = NativeMemory.Alloc((nuint)(16 + i * 97 % 9000));
            for (var i = 0; i < 64; i++) NativeMemory.Free(blocks[i]);
        }
    }

    private static readonly string[] s_macLibraries = ["/usr/lib/libz.dylib", "/usr/lib/libsqlite3.dylib", "/usr/lib/libbz2.dylib", "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics"];

    private static void Library()
    {
        if (OperatingSystem.IsMacOS()) NativeLibrary.Free(NativeLibrary.Load(s_macLibraries[Random.Shared.Next(s_macLibraries.Length)]));
    }

    private static void Pool() => Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(Allocate).ContinueWith(_ => Thread.SpinWait(500)))).Wait();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Deep(int depth) { if (depth == 0) { Allocate(); return 0; } return Deep(depth - 1) + 1; }

}

static partial class Exits
{
    private static readonly string[] s_ways = ["_exit", "exec", "Exit", "return", "FailFast", "Kill"];

    /// <summary>
    /// The process ends while the sampler may hold a thread: nobody is left to resume it, and the process must end all
    /// the same. In an app the profiler ends the sampler before an ordinary exit; here nothing does.
    /// </summary>
    public static int Run(int all, bool sampler)
    {
        var hung = 0;
        foreach (var way in s_ways)
        {
            // Each FailFast writes a crash report.
            var times = way == "FailFast" ? Math.Min(all, 20) : all;
            int ways = 0, next = 0, wrong = 0;
            var slowest = 0L;
            var runners = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
            {
                while (Interlocked.Increment(ref next) <= times)
                {
                    var clock = Stopwatch.StartNew();
                    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["exit-child", way, sampler ? "sampler" : "none"]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
                    child.ErrorDataReceived += (_, _) => { };
                    var ready = false;
                    child.OutputDataReceived += (_, e) => ready |= e.Data == "ready";
                    child.BeginErrorReadLine();
                    child.BeginOutputReadLine();
                    if (!child.WaitForExit(20_000)) { Interlocked.Increment(ref ways); child.Kill(); }
                    else
                    {
                        child.WaitForExit(); // the output to its end
                        lock (s_ways) slowest = Math.Max(slowest, clock.ElapsedMilliseconds);
                        // It must have come to its end, and ended in this way.
                        if (!ready || (way is "_exit" or "Exit" or "return" ? child.ExitCode != 7 : way == "exec" ? child.ExitCode != 1 : child.ExitCode is 0 or 7)) Interlocked.Increment(ref wrong);
                    }
                }
            })).ToArray();
            foreach (var r in runners) r.Start();
            foreach (var r in runners) r.Join();
            Console.WriteLine($"{way,-17} {times} times, hung {ways}, not as expected {wrong}, slowest of the others {slowest} ms");
            hung += ways + wrong;
        }
        return hung == 0 ? 0 : 2;
    }

    public static int Child(string way, bool sampler)
    {
        ISampleSource source = new MacCpuSource(1_000_000);
        if (sampler)
        {
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
        }
        for (var i = 0; i < 3; i++) new Thread(() => { while (true) { } }) { IsBackground = true }.Start();
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 100) { }
        Console.WriteLine("ready");
        switch (way)
        {
            case "_exit": _exit(7); break;
            case "exec": Execute("/usr/bin/false"); break;
            case "Exit": Environment.Exit(7); break;
            case "FailFast": Environment.FailFast("test"); break;
            case "Kill": Process.GetCurrentProcess().Kill(); break;
        }
        GC.KeepAlive(source);
        return 7;
    }

    // The process becomes another program: its other threads, the sampler's and one that it holds included, end first.
    private static unsafe void Execute(string program)
    {
        var path = Marshal.StringToCoTaskMemUTF8(program);
        var arguments = stackalloc nint[2] { path, 0 };
        var none = stackalloc nint[1] { 0 };
        Environment.Exit(100 + execve(path, arguments, none));
    }

    [LibraryImport("libSystem")] private static partial void _exit(int code);
    [LibraryImport("libSystem")] private static unsafe partial int execve(nint path, nint* arguments, nint* environment);
}
