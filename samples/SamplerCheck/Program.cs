using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetPprof;

// Workloads whose CPU time per function is known, on every OS: each function is timed with the CPU clock of its
// thread (the OS's accounting), and the cpu profile of the same run is written next to it. scripts/sampler-check.sh
// compares the two. It answers how far a sampler is off per function, not only in total.
//
//   SamplerCheck <out-dir> [--sampler auto|runtime|os] [--scenario name,...]
var dir = args.Length > 0 ? args[0] : "out";
Directory.CreateDirectory(dir);
string Arg(string name, string fallback) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
var sampler = Arg("--sampler", "auto") switch { "runtime" => CpuSampler.Runtime, "os" => CpuSampler.Os, _ => CpuSampler.Auto };
var wanted = Arg("--scenario", "ordinary,parallel,bursts,wakes,busy,blocking,interleaved,leaves,pinvoke,oversubscribed,idle").Split(',');

// Before any recording: what one cheap native call costs.
var tinyNativeUnits = Timed.Calibrate(() => Work.TinyNative(), 2_000_000);

var leafOneUnits = Timed.Calibrate(Work.LeafOne, 20_000);
var leafThreeUnits = Timed.Calibrate(Work.LeafThree, 20_000);
var small = new (string Name, Action Body)[] { ("SmallSort", Work.SmallSort), ("SmallJson", Work.SmallJson), ("SmallHash", Work.SmallHash), ("SmallStrings", Work.SmallStrings) };
var smallUnits = small.Select(x => Timed.Calibrate(x.Body, 3000)).ToArray();

// How many calls of the small functions make about a millisecond and a half.
var burstCalls = small.Take(3).Select(x =>
{
    for (var end = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2; Stopwatch.GetTimestamp() < end;) x.Body(); // until the JIT is done with it
    var start = Stopwatch.GetTimestamp();
    for (var i = 0; i < 200; i++) x.Body();
    return Math.Max(1, (int)(300 / Stopwatch.GetElapsedTime(start).TotalMilliseconds));
}).ToArray();

var scenarios = new Dictionary<string, Action>
{
    // One thread, the usual kinds of managed work, one after another.
    ["ordinary"] = () => OnThread(() =>
    {
        Timed.Run("Sort", () => Work.Sort(400));
        Timed.Run("Linq", () => Work.Linq(400));
        Timed.Run("Strings", () => Work.Strings(400));
        Timed.Run("Dictionary", () => Work.Dictionary(400));
        Timed.Run("Json", () => Work.Json(400));
        Timed.Run("Regex", () => Work.Regex(400));
        Timed.Run("Hash", () => Work.Hash(400));
        Timed.Run("Allocate", () => Work.Allocate(400));
    }),
    // As many threads as cores, each with its own mix.
    ["parallel"] = () => OnThreads(Environment.ProcessorCount, i =>
    {
        Timed.Run("Sort", () => Work.Sort(300 + 100 * (i % 3)));
        Timed.Run("Json", () => Work.Json(500 - 100 * (i % 3)));
        Timed.Run("Hash", () => Work.Hash(300));
    }),
    // Many short calls: two leaves with a 1 : 3 split of the work, called in turn, with nothing in between.
    // The reference is the cost of one call, measured before the recording, times the calls.
    ["leaves"] = () => OnThread(() =>
    {
        long calls = 0;
        for (var end = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end; calls++)
        {
            Work.LeafOne();
            Work.LeafThree();
        }
        Timed.Add("LeafOne", (long)(leafOneUnits * calls));
        Timed.Add("LeafThree", (long)(leafThreeUnits * calls));
    }),
    // Short calls of ordinary work in turn, each a fraction of a millisecond, as in a request handler.
    ["interleaved"] = () => OnThread(() =>
    {
        long calls = 0;
        for (var end = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end; calls++)
        {
            Work.SmallSort();
            Work.SmallJson();
            Work.SmallHash();
            Work.SmallStrings();
        }
        for (var i = 0; i < small.Length; i++) Timed.Add(small[i].Name, (long)(smallUnits[i] * calls));
    }),
    // Work in bursts, as a lightly loaded server has it: a few milliseconds of work (one part of it in native
    // code), then a wait for the next request. Most of the time the threads wait.
    ["bursts"] = () => OnThreads(4, _ =>
    {
        using var next = new AutoResetEvent(false);
        for (var end = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end;)
        {
            Timed.Run("BurstJson", () => Work.BurstJson(burstCalls[1]));
            Timed.Run("BurstSort", () => Work.BurstSort(burstCalls[0]));
            Timed.Run("BurstHash", () => Work.BurstHash(burstCalls[2]));
            next.WaitOne(20);
        }
    }),
    // The same with long waits: threads that a sampler may have stopped looking at closely.
    ["light"] = () => OnThreads(4, _ =>
    {
        for (var end = Stopwatch.GetTimestamp() + 8 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end;)
        {
            Timed.Run("BurstJson", () => Work.BurstJson(burstCalls[1]));
            Timed.Run("BurstSort", () => Work.BurstSort(burstCalls[0]));
            Timed.Run("BurstHash", () => Work.BurstHash(burstCalls[2]));
            Thread.Sleep(100);
        }
    }),
    // The same pieces without the waits, on three times as many threads as cores: every thread waits for a core
    // most of the time, in managed and in native code alike.
    ["busy"] = () => OnThreads(3 * Environment.ProcessorCount, _ =>
    {
        for (var end = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end;)
        {
            Timed.Run("BurstJson", () => Work.BurstJson(burstCalls[1]));
            Timed.Run("BurstSort", () => Work.BurstSort(burstCalls[0]));
            Timed.Run("BurstHash", () => Work.BurstHash(burstCalls[2]));
        }
    }),
    // A little work after each wait, as a timer or a request starts it: what comes first must not have more than its share.
    ["wakes"] = () => OnThreads(2, _ =>
    {
        for (var end = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end;)
        {
            Thread.Sleep(5);
            Timed.Run("BurstHash", () => Work.BurstHash(Math.Max(1, burstCalls[2] / 6)));
            Timed.Run("BurstSort", () => Work.BurstSort(Math.Max(1, burstCalls[0] / 6)));
            Timed.Run("BurstJson", () => Work.BurstJson(Math.Max(1, burstCalls[1] / 6)));
        }
    }),
    // Work between native calls that block and are not one of the runtime's own waits, as a synchronous read is:
    // the call uses no CPU time, however long the thread is in it.
    ["blocking"] = () => OnThreads(2, _ =>
    {
        for (var end = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency; Stopwatch.GetTimestamp() < end;)
        {
            Timed.Run("BurstJson", () => Work.BurstJson(burstCalls[1]));
            Timed.Run("BlockInNative", () => Work.BlockInNative(3));
            Timed.Run("BurstSort", () => Work.BurstSort(burstCalls[0]));
        }
    }),
    // A loop that computes for about half a millisecond and then makes one cheap native call.
    ["pinvoke"] = () => OnThread(() =>
    {
        var calls = 0L;
        Timed.Run("ComputeWithNativeCall", () => calls = Work.ComputeWithNativeCall(2000));
        Timed.Add("TinyNative", (long)(tinyNativeUnits * calls));
    }),
    // Three times as many busy threads as cores.
    ["oversubscribed"] = () => OnThreads(3 * Environment.ProcessorCount, _ => Timed.Run("Spin", () => Work.Spin(600_000_000))),
    // One busy thread, and threads that only wait in the usual ways.
    ["idle"] = () =>
    {
        using var stop = new ManualResetEventSlim();
        var gate = new object();
        using var semaphore = new SemaphoreSlim(0);
        var waiters = new[]
        {
            new Thread(() => Timed.Run("WaitEvent", () => Work.WaitEvent(stop))),
            new Thread(() => Timed.Run("WaitMonitor", () => Work.WaitMonitor(gate))),
            new Thread(() => Timed.Run("WaitSemaphore", () => Work.WaitSemaphore(semaphore))),
            new Thread(() => Timed.Run("Sleep", () => Work.Sleep(stop))),
        };
        foreach (var t in waiters) t.Start();
        OnThread(() => Timed.Run("Sort", () => Work.Sort(2000)));
        stop.Set();
        lock (gate) Monitor.PulseAll(gate);
        semaphore.Release();
        foreach (var t in waiters) t.Join();
    },
};

foreach (var name in wanted)
{
    Timed.Reset();
    // Everything once before the recording: the JIT's work is not what is compared.
    if (name is "ordinary" or "parallel") { Work.Sort(20); Work.Linq(20); Work.Strings(20); Work.Dictionary(20); Work.Json(20); Work.Regex(20); Work.Hash(20); Work.Allocate(20); }
    var process = Process.GetCurrentProcess();
    var session = Pprof.Start(new() { Cpu = Path.Combine(dir, $"{name}.cpu.pb.gz"), CpuSampler = sampler });
    var cpu0 = process.TotalProcessorTime;
    var clock = Stopwatch.StartNew();
    scenarios[name]();
    process.Refresh();
    var cpu = process.TotalProcessorTime - cpu0;
    var elapsed = clock.Elapsed;
    var result = session.Stop();
    var lines = Timed.Results().Select(r => $"{r.Name} {r.Nanos / 1e6:0.0}")
        .Append($"[process] {cpu.TotalMilliseconds:0.0}").Append($"[elapsed] {elapsed.TotalMilliseconds:0.0}").ToArray();
    File.WriteAllLines(Path.Combine(dir, $"{name}.expected.txt"), lines);
    Console.WriteLine($"{name}: {result.Outputs[0].Quality}");
}

static void OnThread(Action body) => OnThreads(1, _ => body());

static void OnThreads(int count, Action<int> body)
{
    var threads = Enumerable.Range(0, count).Select(i => new Thread(() => { Timed.Begin(); body(i); Timed.End(); })).ToArray();
    foreach (var t in threads) t.Start();
    foreach (var t in threads) t.Join();
}

/// <summary>The CPU time of each named function, summed over the threads, from the CPU clock of the calling thread.</summary>
static class Timed
{
    private static readonly Dictionary<string, long> Totals = [];
    [ThreadStatic] private static Dictionary<string, long>? t_units;
    [ThreadStatic] private static long t_startUnits, t_startNanos;

    public static void Reset() { lock (Totals) Totals.Clear(); }

    public static void Begin() { t_units = []; t_startUnits = ThreadCpu.Units(); t_startNanos = ThreadCpu.Nanos(); }

    /// <summary>Units to nanoseconds with the thread's own totals (Windows counts cycles), then into the totals.</summary>
    public static void End()
    {
        var units = ThreadCpu.Units() - t_startUnits;
        var nanos = ThreadCpu.Nanos() - t_startNanos;
        var perUnit = units > 0 ? (double)nanos / units : 0;
        lock (Totals)
            foreach (var (name, u) in t_units!) Totals[name] = Totals.GetValueOrDefault(name) + (long)(u * perUnit);
    }

    public static void Run(string name, Action body)
    {
        if (t_units is null) { Begin(); try { Run(name, body); } finally { End(); } return; }
        var start = ThreadCpu.Units();
        body();
        var used = ThreadCpu.Units() - start;
        t_units[name] = t_units.GetValueOrDefault(name) + used;
    }

    public static void Add(string name, long units) => t_units![name] = t_units.GetValueOrDefault(name) + units;

    /// <summary>Units of one call, from many.</summary>
    public static double Calibrate(Action body, int calls)
    {
        for (var i = 0; i < 10_000; i++) body();
        var start = ThreadCpu.Units();
        for (var i = 0; i < calls; i++) body();
        return (double)(ThreadCpu.Units() - start) / calls;
    }

    public static (string Name, long Nanos)[] Results() { lock (Totals) return Totals.Select(kv => (kv.Key, kv.Value)).OrderBy(r => r.Key).ToArray(); }
}

/// <summary>The CPU clock of the calling thread. Units are nanoseconds, on Windows CPU cycles (its times tick every 15.6 ms).</summary>
static unsafe partial class ThreadCpu
{
    public static long Units()
    {
        if (!OperatingSystem.IsWindows()) return Nanos();
        QueryThreadCycleTime(GetCurrentThread(), out var cycles);
        return (long)cycles;
    }

    public static long Nanos()
    {
        if (OperatingSystem.IsWindows()) return (long)(Units() * NanosPerCycle.Value);
        long* time = stackalloc long[2];
        clock_gettime(OperatingSystem.IsMacOS() ? 16 : 3, time); // CLOCK_THREAD_CPUTIME_ID
        return time[0] * 1_000_000_000 + time[1];
    }

    // GetThreadTimes goes on in steps of 15.6 ms, and whoever runs at that moment gets the whole step: threads that work
    // for a few milliseconds at a time were at 0.6 to 1.9 of their cycles there. The cycle counter has one rate; the
    // fastest of several spins against the clock is the one that nothing interrupted.
    private static readonly Lazy<double> NanosPerCycle = new(() => Enumerable.Range(0, 10).Min(_ =>
    {
        var (units, start) = (Units(), Stopwatch.GetTimestamp());
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 10) { }
        return Stopwatch.GetElapsedTime(start).TotalNanoseconds / (Units() - units);
    }));

    [LibraryImport("libc")] private static partial int clock_gettime(int clock, long* time);
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool QueryThreadCycleTime(nint thread, out ulong cycles);
}

static partial class Work
{
    private static bool Until(long end) => Stopwatch.GetTimestamp() < end;
    private static long In(int ms) => Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Sort(int ms)
    {
        var random = new Random(1);
        var data = new int[50_000];
        long sum = 0;
        for (var end = In(ms); Until(end);)
        {
            for (var i = 0; i < data.Length; i++) data[i] = random.Next();
            Array.Sort(data);
            sum += data[100];
        }
        return sum;
    }

    private sealed record Order(int Id, string Customer, decimal Amount, DateTime At);
    private static readonly Order[] Orders = Enumerable.Range(0, 20_000)
        .Select(i => new Order(i, "customer-" + i % 500, i % 97 * 1.5m, new DateTime(2026, 1, 1).AddMinutes(i))).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Linq(int ms)
    {
        long sum = 0;
        for (var end = In(ms); Until(end);)
            sum += Orders.Where(o => o.Amount > 10).GroupBy(o => o.Customer)
                .Select(g => (g.Key, Total: g.Sum(o => o.Amount), Last: g.Max(o => o.At)))
                .OrderByDescending(x => x.Total).Take(50).Count();
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Strings(int ms)
    {
        long sum = 0;
        for (var end = In(ms); Until(end);)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < 2000; i++) sb.Append("Item ").Append(i).Append(": ").Append((i * 7).ToString("X8")).Append(';');
            var text = sb.ToString();
            sum += text.ToUpperInvariant().Split(';').Count(s => s.Contains("A1", StringComparison.Ordinal)) + text.Replace("Item", "Row").Length;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Dictionary(int ms)
    {
        long sum = 0;
        for (var end = In(ms); Until(end);)
        {
            var map = new Dictionary<string, int>();
            for (var i = 0; i < 20_000; i++) map["key" + (i % 5000)] = map.GetValueOrDefault("key" + (i % 5000)) + i;
            sum += map.Count;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Json(int ms)
    {
        long sum = 0;
        var orders = Orders.AsSpan(0, 2000).ToArray();
        for (var end = In(ms); Until(end);)
        {
            var json = JsonSerializer.Serialize(orders);
            sum += JsonSerializer.Deserialize<Order[]>(json)!.Length;
        }
        return sum;
    }

    [GeneratedRegex(@"customer-(\d+)\D+(\d+\.\d)")] private static partial Regex CustomerPattern();
    private static readonly string Log = string.Join('\n', Orders.Take(5000).Select(o => $"{o.At:O} {o.Customer} paid {o.Amount:0.0}"));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Regex(int ms)
    {
        long sum = 0;
        for (var end = In(ms); Until(end);)
            foreach (Match m in CustomerPattern().Matches(Log)) sum += m.Groups[1].Length;
        return sum;
    }

    // Native code under a P/Invoke: OpenSSL, CNG or CommonCrypto.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Hash(int ms)
    {
        var data = new byte[64 * 1024];
        long sum = 0;
        for (var end = In(ms); Until(end);) sum += SHA256.HashData(data)[0];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Allocate(int ms)
    {
        long sum = 0;
        for (var end = In(ms); Until(end);)
        {
            var list = new List<byte[]>();
            for (var i = 0; i < 20_000; i++) list.Add(new byte[64 + i % 200]);
            sum += list.Count;
        }
        return sum;
    }

    private static double s_sink;
    private static readonly int[] SmallData = new int[2000];
    private static readonly Order[] SmallOrders = Orders.AsSpan(0, 40).ToArray();
    private static readonly byte[] SmallBytes = new byte[32 * 1024];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void BurstSort(int calls) { for (var i = 0; i < calls; i++) SmallSort(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void BurstJson(int calls) { for (var i = 0; i < calls; i++) SmallJson(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void BurstHash(int calls) { for (var i = 0; i < calls; i++) SmallHash(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SmallSort()
    {
        var x = 12345u;
        for (var i = 0; i < SmallData.Length; i++) { x = x * 1664525 + 1013904223; SmallData[i] = (int)x; }
        Array.Sort(SmallData);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SmallJson() => s_sink += JsonSerializer.Deserialize<Order[]>(JsonSerializer.Serialize(SmallOrders))!.Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SmallHash() => s_sink += SHA256.HashData(SmallBytes)[0];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SmallStrings()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 300; i++) sb.Append("Item ").Append(i).Append(';');
        s_sink += sb.ToString().ToUpperInvariant().Split(';').Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LeafOne() => s_sink += Compute(20_000);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LeafThree() => s_sink += Compute(60_000);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Compute(int iterations)
    {
        var x = 1.0;
        for (var i = 0; i < iterations; i++) x = x * 1.0000001 + 1;
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Spin(long iterations)
    {
        long x = 1;
        for (long i = 0; i < iterations; i++) x = x * 6364136223846793005 + 1442695040888963407;
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int TinyNative() => OperatingSystem.IsWindows() ? (int)GetCurrentThreadId() : getpid();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long ComputeWithNativeCall(int ms)
    {
        long calls = 0;
        for (var end = In(ms); Until(end); calls++)
        {
            s_sink += Compute(400_000);
            s_sink += TinyNative();
        }
        return calls;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void BlockInNative(int ms)
    {
        if (OperatingSystem.IsWindows()) WaitForSingleObject(GetCurrentThread(), (uint)ms); // its own thread never ends: times out
        else poll(0, 0, ms);
    }

    [LibraryImport("libc")] private static partial int poll(nint fds, nuint count, int timeout);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(nint handle, uint ms);
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
    [LibraryImport("libc")] private static partial int getpid();
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();

    [MethodImpl(MethodImplOptions.NoInlining)] public static void WaitEvent(ManualResetEventSlim stop) => stop.Wait();
    [MethodImpl(MethodImplOptions.NoInlining)] public static void WaitMonitor(object gate) { lock (gate) Monitor.Wait(gate); }
    [MethodImpl(MethodImplOptions.NoInlining)] public static void WaitSemaphore(SemaphoreSlim semaphore) => semaphore.Wait();
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Sleep(ManualResetEventSlim stop) { while (!stop.IsSet) Thread.Sleep(50); }
}
