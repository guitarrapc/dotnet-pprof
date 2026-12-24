using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

// Prototype harness for a macOS sampler (dpp_sampler.c).
//   stress <seconds> <sampler: none|native|managed> [period-us]   does the app ever stop?
//   accuracy [suspend|optimistic] [realtime 0|1]                  CPU time per function against the thread's own CPU clock
//   edges [suspend|optimistic]                                    callers that cannot be: how often is a stack wrong?
//   overhead                                                      what sampling costs the app
var mode = args.Length > 0 ? args[0] : "accuracy";
using var names = new Names();
if (mode != "exits-child") Console.WriteLine($"{mode} {string.Join(' ', args.Skip(1))}: {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} cores, .NET {Environment.Version}, server GC {System.Runtime.GCSettings.IsServerGC}");
string A(int i, string fallback) => args.Length > i ? args[i] : fallback;
switch (mode)
{
    case "stress": return Stress.Run(int.Parse(A(1, "60")), A(2, "native"), uint.Parse(A(3, "1000")));
    case "accuracy": Accuracy.Run(names, A(1, "suspend") == "optimistic" ? 1u : 0, uint.Parse(A(2, "1")), A(3, "")); return 0;
    case "edges": Edges.Run(names, A(1, "suspend") == "optimistic" ? 1u : 0); return 0;
    case "overhead": Overhead.Run(); return 0;
    case "exits": return Exits.Run();
    case "exits-child": Exits.Child(args[1]); return 0;
    default: return 2;
}

/// <summary>The runtime's jitdump (DOTNET_PerfMapEnabled=1): JIT and ReadyToRun methods.</summary>
sealed class Names : IDisposable
{
    private ulong[] _starts = [], _ends = [];
    private string[] _names = [];

    public void Load()
    {
        var dump = DotNetPprof.Native.Symbols.JitDump.Read($"/tmp/jit-{Environment.ProcessId}.dump");
        var order = Enumerable.Range(0, dump.Count).OrderBy(i => dump.Starts[i]).ToArray(); // stable: the newest of a place is last
        _starts = order.Select(i => dump.Starts[i]).ToArray();
        _ends = order.Select(i => dump.Starts[i] + dump.Sizes[i]).ToArray();
        _names = order.Select(i => { var n = dump.Name(i); var m = System.Text.RegularExpressions.Regex.Match(n, @"([\w.<>`]+)::([\w.<>`]+)"); return m.Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : n; }).ToArray();
        if (_starts.Length == 0) Console.WriteLine("no jitdump: set DOTNET_PerfMapEnabled=1");
    }

    public string? Find(ulong address)
    {
        int low = 0, high = _starts.Length;
        while (low < high) { var mid = (low + high) / 2; if (_starts[mid] <= address) low = mid + 1; else high = mid; }
        return low > 0 && address < _ends[low - 1] ? _names[low - 1] : null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct DlInfo { public nint File, Base, Name, Address; }
    [DllImport("libSystem")] private static extern int dladdr(ulong address, out DlInfo info);
    public string FindAny(ulong address) => Find(address) ??
        (dladdr(address, out var i) != 0 ? $"{Path.GetFileName(Marshal.PtrToStringUTF8(i.File))}!{Marshal.PtrToStringUTF8(i.Name)}" : $"0x{address:x}");

    public void Dispose() { try { File.Delete($"/tmp/jit-{Environment.ProcessId}.dump"); File.Delete($"/tmp/perf-{Environment.ProcessId}.map"); } catch (IOException) { } }
}

[StructLayout(LayoutKind.Sequential)]
struct Stats
{
    public ulong Ticks, Samples, Waits, Lost, Failed, WindowTotal, WindowMax, Over100us, Over1ms, SamplerCpu, LateMax, Elapsed, Listed, StaleCpu, Skipped;
    public override readonly string ToString() => $"ticks={Ticks} samples={Samples} waits={Waits} skipped={Skipped} lost={Lost} failed={Failed} window: mean={(Samples == 0 ? 0 : WindowTotal / 1000.0 / Samples):0.0}us max={WindowMax / 1000.0:0}us >100us={Over100us} >1ms={Over1ms}; " +
        $"sampler cpu={100.0 * SamplerCpu / Math.Max(1, Elapsed):0.0}% of a core, latest tick={LateMax / 1000.0:0}us, cpu time not yet booked before the stop={StaleCpu / 1e6:0}ms";
}

static unsafe partial class Native
{
    [LibraryImport("dpp_sampler")] public static partial nint dpp_start(uint periodUs, uint mode, uint realtime);
    [LibraryImport("dpp_sampler")] public static partial int dpp_drain(nint s, ulong* buffer, int bytes);
    [LibraryImport("dpp_sampler")] public static partial void dpp_stop(nint s, Stats* stats);
    [LibraryImport("dpp_sampler")] public static partial void dpp_free(nint s);
    [LibraryImport("libSystem")] public static partial int clock_gettime(int clock, long* time);
    [LibraryImport("libSystem")] public static partial int pthread_threadid_np(nint thread, ulong* id);
    [LibraryImport("libSystem")] public static partial int getpid();
    [LibraryImport("libSystem")] public static partial nint malloc(nuint size);
    [LibraryImport("libSystem")] public static partial void free(nint p);

    public static long ThreadCpu()
    {
        long* time = stackalloc long[2];
        clock_gettime(16, time); // CLOCK_THREAD_CPUTIME_ID
        return time[0] * 1_000_000_000 + time[1];
    }

    public static ulong ThreadId() { ulong id; pthread_threadid_np(0, &id); return id; }
}

/// <summary>A running native sampler; the CPU time between two samples goes half to each, the time around waits to the sample next to it.</summary>
sealed unsafe class Sampling
{
    private sealed class PerThread { public ulong Cpu; public ulong[]? Previous; public ulong Carry; }
    private readonly nint _sampler;
    private readonly Thread _reader;
    private volatile bool _stop;
    private readonly Dictionary<ulong, PerThread> _threads = [];
    public readonly List<(ulong Tid, ulong[] Stack, uint Flags, double Nanos)> Samples = [];
    public double Unplaced;
    public long NotYetRun;
    public readonly List<double> Heads = [];
    public Stats Stats;

    public Sampling(uint periodUs, uint mode, uint realtime, bool keep = true)
    {
        _sampler = Native.dpp_start(periodUs, mode, realtime);
        if (_sampler == 0) throw new InvalidOperationException("dpp_start");
        _reader = new Thread(() =>
        {
            var buffer = new ulong[1 << 17];
            while (true)
            {
                var last = _stop;
                int n;
                fixed (ulong* p = buffer) while ((n = Native.dpp_drain(_sampler, p, buffer.Length * 8)) > 0) if (keep) Read(buffer.AsSpan(0, n / 8));
                if (last) return;
                Thread.Sleep(10);
            }
        }) { IsBackground = true, Name = "reader" };
        _reader.Start();
    }

    private void Read(ReadOnlySpan<ulong> data)
    {
        while (data.Length > 0)
        {
            var words = (int)(uint)data[0] / 8;
            var flags = (uint)(data[0] >> 32);
            Add(data[1], flags, data[3], data[4..words]);
            data = data[words..];
        }
    }

    private void Add(ulong tid, uint flags, ulong cpu, ReadOnlySpan<ulong> frames)
    {
        if (!_threads.TryGetValue(tid, out var t))
        {
            _threads[tid] = t = new PerThread();
            if (frames.Length == 0) { t.Cpu = cpu; return; } // the time before the recording
        }
        var delta = cpu > t.Cpu ? cpu - t.Cpu : 0;
        t.Cpu = cpu;
        if (frames.Length == 0)
        {
            if (t.Previous is { } previous) Samples.Add((tid, previous, 0, delta)); else t.Carry += delta;
            t.Previous = null;
            return;
        }
        if (delta == 0) { NotYetRun++; return; } // ready to run, and did not since: the stack is still the one before, often that of a wait
        var stack = frames.ToArray();
        if (t.Previous is { } before)
        {
            Samples.Add((tid, before, 0, delta / 2.0));
            Samples.Add((tid, stack, flags, delta / 2.0));
        }
        else { Samples.Add((tid, stack, flags, delta + t.Carry)); Heads.Add(delta); }
        t.Carry = 0;
        t.Previous = stack;
    }

    public void Stop()
    {
        Stats stats;
        Native.dpp_stop(_sampler, &stats);
        Stats = stats;
        _stop = true;
        _reader.Join();
        Native.dpp_free(_sampler);
        Unplaced = _threads.Values.Sum(t => (double)t.Carry);
    }
}

static class Accuracy
{
    [ThreadStatic] private static Dictionary<string, long>? t_times;
    private static readonly Dictionary<string, long> Totals = [];

    private static void Timed(string name, Action body)
    {
        var start = Native.ThreadCpu();
        body();
        t_times![name] = t_times.GetValueOrDefault(name) + Native.ThreadCpu() - start;
    }

    private static void On(int threads, Action body)
    {
        var all = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            t_times = [];
            body();
            lock (Totals) foreach (var (k, v) in t_times) Totals[k] = Totals.GetValueOrDefault(k) + v;
        })).ToArray();
        foreach (var t in all) t.Start();
        foreach (var t in all) t.Join();
    }

    private static readonly Action[] Bodies = [Work.Json, Work.Sort, Work.Hash, Work.Strings, Work.LeafOne, Work.LeafThree];
    private static readonly string[] BodyNames = ["Json", "Sort", "Hash", "Strings", "LeafOne", "LeafThree"];

    private static void Mix(double seconds, int waitMs, int repeat)
    {
        var end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < end)
        {
            for (var i = 0; i < Bodies.Length; i++)
            {
                var body = Bodies[i];
                Timed(BodyNames[i], () => { for (var n = 0; n < repeat; n++) body(); });
            }
            if (waitMs > 0) Thread.Sleep(waitMs);
        }
    }

    public static void Run(Names names, uint mode, uint realtime, string only)
    {
        foreach (var body in Bodies) for (var i = 0; i < 300; i++) body();
        Thread.Sleep(500);
        foreach (var body in Bodies)
        {
            var start = Native.ThreadCpu();
            for (var i = 0; i < 200; i++) body();
            Console.Write($"{body.Method.Name} {(Native.ThreadCpu() - start) / 200e3:0}us  ");
        }
        Console.WriteLine("per call");
        var cores = Environment.ProcessorCount;
        (string Name, Action Body)[] scenarios =
        [
            ("short functions in turn, 1 thread", () => On(1, () => Mix(5, 0, 1))),
            ("bursts (each once, then 20 ms wait), 4 threads", () => On(4, () => Mix(5, 20, 1))),
            ("bursts of 5 calls, 20 ms wait, 4 threads", () => On(4, () => Mix(5, 20, 5))),
            ("threads = cores", () => On(cores, () => Mix(5, 0, 1))),
            ("threads = 3 x cores", () => On(3 * cores, () => Mix(5, 0, 1))),
            ("200 waiting threads + bursts", () =>
            {
                using var stop = new ManualResetEventSlim();
                var idle = Enumerable.Range(0, 200).Select(_ => new Thread(() => { while (!stop.Wait(50)) { } }, 256 * 1024)).ToArray();
                foreach (var t in idle) t.Start();
                On(4, () => Mix(5, 20, 1));
                stop.Set();
                foreach (var t in idle) t.Join();
            }),
        ];
        foreach (var (name, body) in scenarios)
        {
            if (only.Length > 0 && !name.Contains(only)) continue;
            Totals.Clear();
            var process = Process.GetCurrentProcess();
            var sampling = new Sampling(1000, mode, realtime);
            Thread.Sleep(20);
            var cpu = process.TotalProcessorTime;
            body();
            process.Refresh();
            cpu = process.TotalProcessorTime - cpu;
            sampling.Stop();
            names.Load();
            var squares = new Dictionary<string, double>();
            var lost = new Dictionary<string, double>();
            var cumulative = new Dictionary<string, double>();
            double total = sampling.Unplaced, unnamed = 0, truncated = 0;
            var top = new Dictionary<string, double>();
            foreach (var (_, stack, flags, nanos) in sampling.Samples)
            {
                total += nanos;
                if ((flags & 2) != 0) truncated += nanos;
                var seen = new HashSet<string>();
                var end = (flags & 4) != 0 || OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? stack.Length - 1 : stack.Length;
                for (var i = 0; i < end; i++) if (names.Find(i == 0 ? stack[i] : stack[i] - 1) is { } f) seen.Add(f);
                foreach (var f in seen) { cumulative[f] = cumulative.GetValueOrDefault(f) + nanos; squares[f] = squares.GetValueOrDefault(f) + nanos * nanos; }
                if (!seen.Any(f => f.StartsWith("Work.")))
                {
                    unnamed += nanos;
                    if (!seen.Contains("Accuracy.Mix")) continue;
                    var key = string.Join(" < ", stack.Take(Math.Min(end, 5)).Select((x, i) => names.FindAny(i == 0 ? x : x - 1)).Select(n => n.StartsWith("0x") ? "?" : n.Length > 45 ? n[..45] : n));
                    lost[key] = lost.GetValueOrDefault(key) + nanos;
                }
            }
            Console.WriteLine($"== {name}");
            foreach (var (f, reference) in Totals.OrderBy(t => t.Key))
            {
                var got = cumulative.GetValueOrDefault("Work." + f);
                Console.WriteLine($"  {f,-10} clock {reference / 1e6,8:0} ms  profile {got / 1e6,8:0} ms  {got / reference,5:0.00} +- {Math.Sqrt(squares.GetValueOrDefault("Work." + f)) / reference:0.00}");
            }
            foreach (var (stack, nanos) in lost.OrderByDescending(l => l.Value).Take(6)) Console.WriteLine($"    outside: {nanos / 1e6:0} ms {stack}");
            // Where in a burst the first sample after a wait falls: even, unless the ticks and the wake-ups go together.
            if (sampling.Heads.Count > 50) Console.WriteLine($"    CPU time from the wake-up to its first sample, deciles (us): {string.Join(' ', Enumerable.Range(1, 9).Select(d => $"{sampling.Heads.Order().ElementAt(sampling.Heads.Count * d / 10) / 1000:0}"))}");
            Console.WriteLine($"  process    clock {cpu.TotalMilliseconds,8:0} ms  profile {total / 1e6,8:0} ms  {total / cpu.TotalNanoseconds,5:0.00}  (outside {unnamed / 1e6:0} ms, unplaced {sampling.Unplaced / 1e6:0} ms, truncated {truncated / 1e6:0} ms)");
            Console.WriteLine($"  {sampling.Stats}");
        }
    }
}

static class Edges
{
    // Leaf X is called by ParentX only, leaf Y by ParentY only, for a few nanoseconds per call.
    public static void Run(Names names, uint mode)
    {
        for (var i = 0; i < 200; i++) { Work.ParentX(1000); Work.ParentY(1000); }
        Thread.Sleep(500);
        var sampling = new Sampling(1000, mode, 1);
        var thread = new Thread(() => { for (var end = Environment.TickCount64 + 10_000; Environment.TickCount64 < end;) { Work.ParentX(20); Work.ParentY(20); } });
        thread.Start();
        thread.Join();
        sampling.Stop();
        names.Load();
        int right = 0, wrong = 0, missing = 0, broken = 0;
        foreach (var (_, stack, flags, _) in sampling.Samples)
        {
            if (flags == 0) continue; // the copy of a sample
            var end = (flags & 4) != 0 ? stack.Length - 1 : stack.Length;
            var chain = Enumerable.Range(0, end).Select(i => names.Find(i == 0 ? stack[i] : stack[i] - 1)).ToList();
            var leaf = chain[0];
            if (leaf is not ("Work.LeafX" or "Work.LeafY" or "Work.MidX" or "Work.MidY")) continue;
            var parents = chain.Skip(1).Where(n => n is "Work.ParentX" or "Work.ParentY" or "Work.MidX" or "Work.MidY").Select(n => n![^1]).ToHashSet();
            if ((flags & 2) != 0) broken++;
            if (parents.Count == 0) missing++;
            else if (parents.SetEquals([leaf[^1]])) right++;
            else wrong++;
        }
        Console.WriteLine($"stacks: right {right}, wrong caller {wrong}, no caller {missing}; chain cut {broken}");
        Console.WriteLine(sampling.Stats);
    }
}

/// <summary>A process that ends, or becomes another program, while its threads are being sampled: it must not stay.</summary>
static unsafe partial class Exits
{
    public static int Run()
    {
        var bad = 0;
        foreach (var how in new[] { "exec", "exit", "_exit", "return" })
        {
            var times = new List<double>();
            for (var i = 0; i < 40; i++)
            {
                var start = Stopwatch.GetTimestamp();
                using var p = Process.Start(Environment.ProcessPath!, [typeof(Exits).Assembly.Location, "exits-child", how]);
                if (!p.WaitForExit(20_000)) { bad++; p.Kill(); }
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            Console.WriteLine($"{how}: 40 processes, stayed: {bad}, ms: median {times.Order().ElementAt(20):0} max {times.Max():0}");
        }
        return bad == 0 ? 0 : 3;
    }

    public static void Child(string how)
    {
        _ = Native.dpp_start(50, 0, 1);
        for (var i = 0; i < 6; i++) new Thread(() => { while (true) Work.Json(); }) { IsBackground = true }.Start();
        Thread.Sleep(Random.Shared.Next(20, 60));
        var path = Marshal.StringToCoTaskMemUTF8("/usr/bin/true");
        var argv = (nint*)NativeMemory.Alloc(16); argv[0] = path; argv[1] = 0;
        var env = (nint*)NativeMemory.Alloc(8); env[0] = 0;
        switch (how)
        {
            case "exec": Console.WriteLine($"execve failed {execve(path, argv, env)}"); break;
            case "exit": Environment.Exit(0); break;
            case "_exit": _exit(0); break;
        }
    }

    [LibraryImport("libSystem")] private static partial int execve(nint path, nint* argv, nint* env);
    [LibraryImport("libSystem")] private static partial void _exit(int code);
}

static class Overhead
{
    public static void Run()
    {
        foreach (var threads in new[] { 1, Environment.ProcessorCount })
        {
            Once(threads, 1);
            var rows = new List<(double None, double On)>();
            Stats stats = default;
            for (var i = 0; i < 7; i++)
            {
                var none = Once(threads, 2);
                var s = new Sampling(1000, 0, 1);
                var on = Once(threads, 2);
                s.Stop();
                stats = s.Stats;
                rows.Add((none, on));
            }
            double Median(IEnumerable<double> x) { var a = x.Order().ToArray(); return a[a.Length / 2]; }
            Console.WriteLine($"{threads} busy threads: work done with the sampler / without = {Median(rows.Select(r => r.On / r.None)):0.000} (each: {string.Join(' ', rows.Select(r => $"{r.On / r.None:0.000}"))}); {stats}");
        }
    }

    private static double Once(int threads, double seconds)
    {
        long calls = 0;
        var end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        var all = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            long n = 0;
            for (; Stopwatch.GetTimestamp() < end; n++) { Work.Json(); Work.Sort(); Work.LeafOne(); }
            Interlocked.Add(ref calls, n);
        })).ToArray();
        foreach (var t in all) t.Start();
        foreach (var t in all) t.Join();
        return calls;
    }
}

static partial class Work
{
    private sealed record Order(int Id, string Customer, decimal Amount, DateTime At);
    private static readonly Order[] Orders = Enumerable.Range(0, 40).Select(i => new Order(i, "customer-" + i, i * 1.5m, new DateTime(2026, 1, 1).AddMinutes(i))).ToArray();
    [ThreadStatic] private static int[]? t_data;
    private static readonly byte[] Bytes = new byte[128 * 1024];
    private static double s_sink;

    [MethodImpl(MethodImplOptions.NoInlining)] public static void Json() => s_sink += JsonSerializer.Deserialize<Order[]>(JsonSerializer.Serialize(Orders))!.Length;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Sort()
    {
        var data = t_data ??= new int[2000];
        var x = 12345u;
        for (var i = 0; i < data.Length; i++) { x = x * 1664525 + 1013904223; data[i] = (int)x; }
        Array.Sort(data);
    }
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Hash() => s_sink += SHA256.HashData(Bytes)[0];
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Strings()
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < 300; i++) sb.Append("Item ").Append(i).Append(';');
        s_sink += sb.ToString().ToUpperInvariant().Split(';').Length;
    }
    [MethodImpl(MethodImplOptions.NoInlining)] public static void LeafOne() => s_sink += Compute(20_000);
    [MethodImpl(MethodImplOptions.NoInlining)] public static void LeafThree() => s_sink += Compute(60_000);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static double Compute(int n) { var x = 1.0; for (var i = 0; i < n; i++) x = x * 1.0000001 + 1; return x; }

    [MethodImpl(MethodImplOptions.NoInlining)] public static long ParentX(int n) { long s = 0; for (var i = 0; i < n; i++) s += MidX(i); return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] public static long ParentY(int n) { long s = 0; for (var i = 0; i < n; i++) s += MidY(i); return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] public static long MidX(int n) => LeafX(n) + LeafX(n + 1) + 1;
    [MethodImpl(MethodImplOptions.NoInlining)] public static long MidY(int n) => LeafY(n) + LeafY(n + 1) + 2;
    [MethodImpl(MethodImplOptions.NoInlining)] public static long LeafX(int n) { long s = n; for (var i = 0; i < 20; i++) s = s * 31 + i; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] public static long LeafY(int n) { long s = n; for (var i = 0; i < 20; i++) s = s * 37 + i; return s; }
}

static partial class Stress
{
    private static readonly string[] Kinds = ["gc", "allocate", "exceptions", "jit", "assemblies", "dlopen", "threads", "locks", "malloc", "recursion", "tasks", "files", "processes", "compute", "deep"];
    private static readonly long[] Progress = new long[Kinds.Length];

    public static int Run(int seconds, string sampler, uint periodUs)
    {
        var stop = false;
        var only = Environment.GetEnvironmentVariable("KINDS")?.Split(',');
        if (only is ["all"]) only = Kinds.Where(k => k != "deep").ToArray();
        for (var kind = 0; kind < Kinds.Length; kind++)
        {
            var k = kind;
            if (only is null ? Kinds[k] is "deep" or "recursion" : !only.Contains(Kinds[k])) continue;
            for (var copy = 0; copy < (Kinds[k] is "gc" or "processes" or "assemblies" ? 1 : 2); copy++)
                new Thread(() => { while (!Volatile.Read(ref stop)) { One(Kinds[k]); Interlocked.Increment(ref Progress[k]); } }, 16 << 20) { IsBackground = true, Name = Kinds[k] }.Start();
        }
        Thread.Sleep(1000);
        Sampling? sampling = null;
        if (sampler is "native" or "optimistic") sampling = new Sampling(periodUs, sampler == "native" ? 0u : 1u, 1, keep: false);
        if (sampler == "managed") new Thread(() => ManagedSampler(periodUs, ref stop)) { IsBackground = true }.Start();

        var last = new long[Kinds.Length];
        var still = new int[Kinds.Length];
        var worst = 0.0;
        var clock = Stopwatch.StartNew();
        var beat = Stopwatch.GetTimestamp();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(100);
            var gap = Stopwatch.GetElapsedTime(beat).TotalMilliseconds;
            beat = Stopwatch.GetTimestamp();
            worst = Math.Max(worst, gap);
            for (var k = 0; k < Kinds.Length; k++)
            {
                var now = Volatile.Read(ref Progress[k]);
                still[k] = now == last[k] && (only is null ? Kinds[k] is not ("deep" or "recursion") : only.Contains(Kinds[k])) ? still[k] + 1 : 0;
                last[k] = now;
                if (still[k] == 400) { Console.WriteLine($"FROZEN after {clock.Elapsed.TotalSeconds:0.0}s: {Kinds[k]} made no progress for 40 s"); Console.Out.Flush(); Native_exit(3); }
            }
            if ((int)(clock.Elapsed.TotalSeconds) / 5 != (int)(clock.Elapsed.TotalSeconds - gap / 1000) / 5) { Console.WriteLine($"  alive at {clock.Elapsed.TotalSeconds:0}s"); Console.Out.Flush(); }
        }
        Volatile.Write(ref stop, true);
        sampling?.Stop();
        Console.WriteLine($"no freeze in {seconds}s ({sampler}); longest 100 ms beat {worst:0} ms; GCs {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        Console.WriteLine("  " + string.Join(' ', Kinds.Select((n, k) => $"{n}={Progress[k]}")));
        if (sampling is not null) Console.WriteLine($"  {sampling.Stats}");
        else if (sampler == "managed") Console.WriteLine($"  samples={s_managedSamples}");
        Console.Out.Flush();
        Native_exit(0);
        return 0;
    }

    [LibraryImport("libSystem", EntryPoint = "_exit")] private static partial void Native_exit(int code);

    [MethodImpl(MethodImplOptions.NoInlining)] private static int Recurse(int n) { Span<byte> pad = stackalloc byte[64]; pad[n & 63] = 1; return n == 0 ? 0 : Recurse(n - 1) + pad[n & 63]; }

    private static readonly object Gate = new();
    private static int s_inside;
    private static readonly string[] Libraries = ["/usr/lib/libz.dylib", "/usr/lib/libsqlite3.dylib", "/usr/lib/libbz2.dylib", "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics"];

    private static void One(string kind)
    {
        switch (kind)
        {
            case "gc":
                GC.Collect(Random.Shared.Next(3), GCCollectionMode.Forced, blocking: true, compacting: true);
                Thread.Sleep(Random.Shared.Next(3));
                break;
            case "allocate":
                var list = new List<object>();
                for (var i = 0; i < 5000; i++) list.Add(new byte[Random.Shared.Next(16, 2000)]);
                break;
            case "exceptions":
                for (var i = 0; i < 20; i++) try { Throw(i); } catch (InvalidOperationException) { } finally { s_inside++; }
                break;
            case "jit":
                var method = new DynamicMethod("m", typeof(int), [typeof(int)]);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                for (var i = 0; i < 50; i++) { il.Emit(OpCodes.Ldc_I4, i); il.Emit(OpCodes.Add); }
                il.Emit(OpCodes.Ret);
                ((Func<int, int>)method.CreateDelegate(typeof(Func<int, int>)))(1);
                break;
            case "assemblies":
                var context = new AssemblyLoadContext(null, isCollectible: true);
                var assembly = context.LoadFromAssemblyPath(typeof(Stress).Assembly.Location);
                assembly.GetType("Work")!.GetMethod("Sort")!.Invoke(null, null);
                context.Unload();
                break;
            case "dlopen":
                NativeLibrary.Free(NativeLibrary.Load(Libraries[Random.Shared.Next(Libraries.Length)]));
                break;
            case "threads":
                var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => Thread.SpinWait(500))).ToArray();
                foreach (var t in threads) t.Start();
                foreach (var t in threads) t.Join();
                break;
            case "locks":
                for (var i = 0; i < 1000; i++) lock (Gate) s_inside++;
                break;
            case "malloc":
                for (var i = 0; i < 1000; i++) Native.free(Native.malloc((nuint)Random.Shared.Next(16, 40000)));
                break;
            case "recursion": Recurse(500); break;
            case "deep": Recurse(20_000); break; // freezes .NET 10.0.16 without any sampler: only on request
            case "tasks":
                Task.WhenAll(Enumerable.Range(0, 20).Select(async i => { await Task.Yield(); await Task.Delay(1); return i; })).Wait();
                break;
            case "files":
                var path = Path.GetTempFileName();
                File.WriteAllText(path, new string('x', 5000));
                File.ReadAllText(path);
                File.Delete(path);
                break;
            case "processes":
                using (var p = Process.Start(new ProcessStartInfo("/usr/bin/true"))!) p.WaitForExit();
                break;
            case "compute": Work.Json(); Work.LeafThree(); break;
        }
    }

    private static void Throw(int i) { if (i % 2 == 0) throw new InvalidOperationException("x"); try { throw new ArgumentException("y"); } catch (ArgumentException e) { throw new InvalidOperationException("z", e); } }

    // The same loop in C#, as careful as C# allows: everything called before, no allocation in the window.
    private static long s_managedSamples;
    private static unsafe void ManagedSampler(uint periodUs, ref bool stop)
    {
        var self = Mach.mach_thread_self();
        var task = Mach.mach_task_self();
        var state = stackalloc uint[200];
        var frames = stackalloc ulong[256];
        while (!Volatile.Read(ref stop))
        {
            uint* ports; uint count;
            if (Mach.task_threads(task, &ports, &count) != 0) continue;
            for (var i = 0u; i < count; i++)
            {
                if (ports[i] != self && Mach.thread_suspend(ports[i]) == 0)
                {
                    var n = 200u;
                    Mach.thread_get_state(ports[i], RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 6 : 4, state, &n);
                    var words = (ulong*)state;
                    for (var f = 0; f < 256; f++) frames[f] = words[f % 16]; // stands for the walk
                    Mach.thread_resume(ports[i]);
                    s_managedSamples++;
                }
                Mach.mach_port_deallocate(task, ports[i]);
            }
            Mach.vm_deallocate(task, (nuint)ports, count * 4);
            Thread.Sleep(TimeSpan.FromMicroseconds(periodUs));
        }
    }

    private static unsafe partial class Mach
    {
        [DllImport("libSystem")] public static extern uint mach_thread_self();
        [DllImport("libSystem")] public static extern int task_threads(uint task, uint** ports, uint* count);
        [DllImport("libSystem")] public static extern int thread_suspend(uint port);
        [DllImport("libSystem")] public static extern int thread_resume(uint port);
        [DllImport("libSystem")] public static extern int thread_get_state(uint port, int flavor, uint* state, uint* count);
        [DllImport("libSystem")] public static extern int mach_port_deallocate(uint task, uint port);
        [DllImport("libSystem")] public static extern int vm_deallocate(uint task, nuint address, nuint size);
        public static uint mach_task_self() => *(uint*)NativeLibrary.GetExport(NativeLibrary.Load("libSystem.dylib"), "mach_task_self_");
    }
}
