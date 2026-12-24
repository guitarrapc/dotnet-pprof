using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Windows;

// Checks of the Windows CPU sampler that a unit test is too short for.
//   SamplerStress running            does QueryThreadCycleTime tell a running thread from a waiting one?
//   SamplerStress unwind             X64Unwinder against RtlVirtualUnwind, over the code of the loaded modules
//   SamplerStress walk <seconds>     whole stacks of ordinary .NET work, against the tables that the runtime has for them:
//                                    exit code 3 when more than 0.5 % have a wrong caller or 2 % stop too early
//   SamplerStress stress <seconds> [period in ms, or "runtime": the runtime's sampler, or "none", for comparison]
//                                    every kind of work that takes locks in the runtime or the OS, while the sampler
//                                    runs: exit code 2 when a worker made no progress for 10 s
//   SamplerStress exit <times> ["none"]       the process ends while the sampler runs, in every way there is: exit code 2 when it hangs
//   SamplerStress phase <seconds> [sleep|event]  how long after a thread woke do the looks of the sampler see it?
//   SamplerStress managed <seconds>  the same with a sampling loop in C#, to see it freeze
var mode = args.Length > 0 ? args[0] : "stress";
var seconds = args.Length > 1 && int.TryParse(args[1], out var number) ? number : 30;
return mode switch
{
    "running" => Checks.Running(),
    "unwind" => Checks.Unwind(),
    "walk" => Checks.Walk(seconds),
    "stress" => Stress.Run(seconds, native: true, args.Length > 2 ? args[2] : "1"),
    "exit" => Exits.Run(seconds, sampler: args is not [.., "none"]),
    "exit-child" => Exits.Child(args[1], sampler: args is not [.., "none"]),
    "managed" => Stress.Run(seconds, native: false),
    "phase" => Phase.Run(seconds, args.Length > 2 ? args[2] : "sleep"),
    _ => 1,
};

static unsafe partial class Checks
{
    public static int Running()
    {
        var stop = false;
        uint spinId = 0, sleepId = 0;
        using var gate = new ManualResetEventSlim();
        var spin = new Thread(() => { spinId = GetCurrentThreadId(); while (!Volatile.Read(ref stop)) { } });
        var sleep = new Thread(() => { sleepId = GetCurrentThreadId(); gate.Wait(); });
        spin.Start(); sleep.Start();
        Thread.Sleep(200);
        foreach (var (name, id) in new[] { ("spinning", spinId), ("waiting", sleepId) })
        {
            var handle = WindowsInterop.OpenThread(WindowsInterop.ThreadQueryLimitedInformation, 0, id);
            int moved = 0; const int Rounds = 200_000;
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < Rounds; i++)
            {
                WindowsInterop.QueryThreadCycleTime(handle, out var a);
                WindowsInterop.QueryThreadCycleTime(handle, out var b);
                if (b != a) moved++;
            }
            Console.WriteLine($"{name}: the cycles went on in {100.0 * moved / Rounds:0.00} % of the pairs, {Stopwatch.GetElapsedTime(start).TotalNanoseconds / Rounds / 2:0} ns a call");
        }
        Volatile.Write(ref stop, true);
        gate.Set();
        return 0;
    }

    private static string s_last = "";

    public static int Unwind()
    {
        var trace = Environment.GetEnvironmentVariable("TRACE") == "1";
        const int StackBytes = 4 << 20;
        var stack = (ulong*)NativeMemory.Alloc(StackBytes);
        var random = new Random(1);
        for (var i = 0; i < StackBytes / 8; i++) stack[i] = (ulong)random.NextInt64();
        var context = (byte*)NativeMemory.AlignedAlloc(1232, 16);
        var unwinder = new X64Unwinder();
        var mine = stackalloc ulong[17];
        var failed = 0;
        _ = SHA256.HashData(new byte[10]);
        foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
        {
            var image = (ulong)module.BaseAddress;
            var pe = (byte*)image + *(int*)(image + 0x3C);
            if (*(ushort*)(pe + 4) != 0x8664) continue;
            var directory = (uint*)(pe + 24 + 112 + 3 * 8);
            var table = (uint*)(image + directory[0]);
            var functions = (int)directory[1] / 12;
            long compared = 0, different = 0, skipped = 0;
            var step = Math.Max(1, functions / 3000);
            for (var n = 0; n < functions; n += step)
            {
                uint begin = table[n * 3], end = table[n * 3 + 1];
                if (end <= begin || !Sizes(image, table + n * 3, out var allocated) || allocated > 1 << 20) { skipped++; continue; }
                foreach (var offset in Offsets(end - begin))
                {
                    var pc = image + begin + offset;
                    var registers = (ulong*)(context + 0x78);
                    var sp = (ulong)stack + 4096;
                    for (var r = 0; r < 16; r++) registers[r] = sp + 0x800 + (ulong)r * 64;
                    registers[4] = sp;
                    registers[16] = pc;
                    for (var r = 0; r < 17; r++) mine[r] = registers[r];
                    var entry = RtlLookupFunctionEntry(pc, out var found, null);
                    if (entry == null) continue;
                    unwinder.Use((ulong)stack, (byte*)stack, StackBytes);
                    var ok = unwinder.Step(mine, leaf: true);
                    // Not an instruction's start, or not a real frame: RtlVirtualUnwind would read outside the buffer.
                    if (!ok || *(byte*)pc == 0x5C || ((*(byte*)pc & 0xF1) == 0x40 && *(byte*)(pc + 1) == 0x5C)) { skipped++; continue; }
                    s_last = $"{module.ModuleName}+{begin:x}+{offset:x} of {end - begin:x}, mine rsp +{mine[4] - sp:x}, code {Convert.ToHexString(new ReadOnlySpan<byte>((void*)pc, 16))}, unwind {Convert.ToHexString(new ReadOnlySpan<byte>((void*)(image + (table[n * 3 + 2] & ~1u)), 32))}";
                    if (trace) Console.WriteLine(s_last);
                    RtlVirtualUnwind(0, found, pc, entry, context, out _, out _, null);
                    var same = ok;
                    // The frame of the walk: where it returns to, and the registers that later frames need.
                    foreach (var r in (ReadOnlySpan<int>)[16, 4, 5, 3, 6, 7, 12, 13, 14, 15]) same &= mine[r] == registers[r];
                    compared++;
                    if (same) continue;
                    if (different++ < 3)
                        Console.WriteLine($"  {module.ModuleName}+{begin:x}+{offset:x} of {end - begin:x}: rip {mine[16]:x} / {registers[16]:x}, rsp +{mine[4] - sp:x} / +{registers[4] - sp:x}, ok {ok}, code {Convert.ToHexString(new ReadOnlySpan<byte>((void*)pc, 16))}");
                }
            }
            if (functions > 0) Console.WriteLine($"{module.ModuleName,-40} {functions,7} functions, compared {compared,8}, different {different,6} ({100.0 * different / Math.Max(1, compared):0.000} %), skipped {skipped}");
            if (different > compared / 50) failed++;
        }
        return failed == 0 ? 0 : 3;

        static IEnumerable<uint> Offsets(uint size)
        {
            for (uint i = 0; i < Math.Min(size, 48); i++) yield return i;
            if (size > 96) yield return size / 2;
            for (var i = Math.Max(48, size > 48 ? size - 48 : 48); i < size; i++) yield return i;
        }

        static bool Sizes(ulong image, uint* entry, out ulong allocated)
        {
            allocated = 0;
            for (var depth = 0; depth < 32; depth++)
            {
                if ((entry[2] & 1) != 0) { entry = (uint*)(image + (entry[2] & ~1u)); continue; }
                var info = (byte*)(image + entry[2]);
                if ((info[0] & 7) > 2) return false;
                var codes = (ushort*)(info + 4);
                for (var i = 0; i < info[2]; i++)
                    if (((codes[i] >> 8) & 15) == 1) { allocated += (codes[i] >> 12) == 0 ? codes[i + 1] * 8UL : *(uint*)(codes + i + 1); i += (codes[i] >> 12) == 0 ? 1 : 2; }
                    else if (((codes[i] >> 8) & 15) is 4 or 6 or 8) i++;
                    else if (((codes[i] >> 8) & 15) is 5 or 9) i += 2;
                if ((info[0] >> 3 & 4) == 0) return true;
                entry = (uint*)(info + 4 + ((info[2] + 1) & ~1) * 2);
            }
            return false;
        }
    }

    private sealed record Item(int Id, string Name, decimal Price, string[] Tags);
    private abstract class Shape { public abstract double Area(double x); }
    private sealed class Square : Shape { [MethodImpl(MethodImplOptions.NoInlining)] public override double Area(double x) => x * x; }
    private sealed class Round : Shape { [MethodImpl(MethodImplOptions.NoInlining)] public override double Area(double x) => Math.Sin(x) * x; }

    /// <summary>
    /// The reference asks the runtime for the tables of JIT code (RtlLookupFunctionEntry). That is safe only because
    /// nothing here is a dynamic method or a collectible assembly: this code is never freed.
    /// </summary>
    public static int Walk(int seconds)
    {
        var stop = false;
        var items = Enumerable.Range(0, 300).Select(i => new Item(i, "item " + i, i * 1.5m, ["a" + i % 7, "b"])).ToArray();
        Shape[] shapes = [new Square(), new Round()];
        Action[] work =
        [
            () => GC.KeepAlive(System.Text.Json.JsonSerializer.Deserialize<Item[]>(System.Text.Json.JsonSerializer.Serialize(items))),
            () => GC.KeepAlive(items.Where(i => i.Price > 10).GroupBy(i => i.Tags[0]).Select(g => (g.Key, Sum: g.Sum(i => i.Price))).OrderBy(x => x.Sum).ToList()),
            () => { double s = 0; for (var i = 0; i < 20_000; i++) s += shapes[i & 1].Area(i); GC.KeepAlive(s); },
            () => GC.KeepAlive(string.Join(',', items.Select(i => i.Name.ToUpperInvariant())).Split(',').Length),
            () => { try { int.Parse("x"); } catch (FormatException) { } },
            () => GC.KeepAlive(SHA256.HashData(new byte[2000])),
            () => AsyncWork.Tasks().GetAwaiter().GetResult(),
            () => { var d = new Dictionary<string, int>(); for (var i = 0; i < 500; i++) d["k" + i % 50] = i; },
        ];
        var threads = Enumerable.Range(0, Math.Max(2, Environment.ProcessorCount - 1)).Select(_ => new Thread(() => { while (!Volatile.Read(ref stop)) foreach (var w in work) w(); })).ToArray();
        foreach (var t in threads) t.Start();

        var unwinder = new X64Unwinder();
        var reference = new X64Unwinder();
        long same = 0, longer = 0, different = 0, leafOnly = 0;
        var examples = new Dictionary<string, int>();
        var dumps = new List<(string Key, string Text)>();
        var mine = new ulong[1024];
        void Compare(NativeRecord* record)
        {
            var registers = stackalloc ulong[17];
            for (var i = 0; i < 17; i++) registers[i] = record->Registers[i];
            var count = unwinder.Walk(registers, (byte*)(record + 1), (int)record->StackBytes, mine, out var complete);
            for (var i = 0; i < 17; i++) registers[i] = record->Registers[i];
            reference.Use(registers[4], (byte*)(record + 1), (int)record->StackBytes);
            var n = 0;
            for (; n < 1000 && registers[16] != 0; n++)
            {
                var pc = registers[16];
                if (n >= count || mine[n] != pc) break;
                var entry = RtlLookupFunctionEntry(n == 0 ? pc : pc - 1, out var image, null);
                if (entry != null) { if (!reference.StepByEntry(registers, image, entry, n == 0)) break; }
                else { registers[16] = *(ulong*)((byte*)(record + 1) + (registers[4] - record->Registers[4])); registers[4] += 8; }
            }
            if (registers[16] == 0 && n == count && complete) { same++; return; }
            if (n == count) longer++; else different++;
            if (n <= 1) leafOnly++;
            var at = n > 0 ? mine[n - 1] : 0;
            var bytes = new byte[24];
            WindowsInterop.TryRead(at - 8, bytes);
            var table = RtlLookupFunctionEntry(n <= 1 ? at : at - 1, out var its, null);
            var shape = table == null ? "no table" : Convert.ToHexString(new ReadOnlySpan<byte>((void*)(its + table[2]), 16)) + $" at +{at - its - table[0]:x} of {table[1] - table[0]:x}";
            var key = $"{(n == count ? "stops" : "wrong")} above frame {(n == 1 ? "0" : "1+")}: code {Convert.ToHexString(bytes, 0, 8)} | {Convert.ToHexString(bytes, 8, 16)} | {shape}";
            examples[key] = examples.GetValueOrDefault(key) + 1;
            if (examples[key] == 1 && dumps.Count < 60 && table != null)
                dumps.Add((key, $"DUMP {key} at {at:x} method {its + table[0]:x} rsp {registers[4]:x} rbp {registers[5]:x} {Convert.ToHexString(new ReadOnlySpan<byte>((void*)(its + table[0]), (int)Math.Min(table[1] - table[0], 9000)))}"));
        }
        Thread.Sleep(2000);
        using (var source = new WindowsCpuSource(1_000_000) { RecordHook = Compare })
        {
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(seconds * 1000);
            source.CloseWindow(Stopwatch.GetTimestamp());
            source.Stop();
        }
        Volatile.Write(ref stop, true);
        foreach (var t in threads) t.Join();
        var all = Math.Max(1, same + longer + different);
        Console.WriteLine($"{all} stacks: {100.0 * same / all:0.00} % the same, {100.0 * longer / all:0.00} % stop too early, {100.0 * different / all:0.00} % have a wrong caller ({leafOnly} right above the leaf)");
        foreach (var (what, n) in examples.OrderByDescending(e => e.Value).Take(25)) Console.WriteLine($"  {n,6} {what}");
        foreach (var (key, text) in dumps.OrderByDescending(d => examples[d.Key]).Take(6)) Console.WriteLine(text);
        // Measured: 0.05 % wrong and 0.14 to 0.34 % early.
        return all < 1000 || different > all / 200 || longer > all / 50 ? 3 : 0;
    }

    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] private static partial uint* RtlLookupFunctionEntry(ulong pc, out ulong imageBase, void* history);
    [LibraryImport("kernel32")] private static partial void* RtlVirtualUnwind(uint type, ulong image, ulong pc, uint* entry, byte* context, out void* data, out ulong frame, void* pointers);
}

static class AsyncWork
{
    public static async Task Tasks() { await Task.Yield(); await Task.Run(() => Thread.SpinWait(200)); }
}

static unsafe partial class Stress
{
    private sealed class Worker { public required string Name; public required Action Step; public long Steps; public long LastSteps; public long LastChange; }

    public static int Run(int seconds, bool native, string sampler = "1")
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
        Add("deep", 2, () => Deep(2000));

        var stop = false;
        var threads = workers.Select(w => new Thread(() => { while (!Volatile.Read(ref stop)) { w.Step(); Interlocked.Increment(ref w.Steps); } }, 4 << 20) { IsBackground = true, Name = "w " + w.Name }).ToArray();
        var frozen = "";
        // The watch must not need the runtime: it is a managed thread too, so the caller of this program has a time limit.
        foreach (var t in threads) t.Start();
        Thread.Sleep(500);

        var end = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
        var recordings = 0;
        var totals = new NativeSampler();
        long walked = 0, incomplete = 0;
        // Stretches with the sampler and without, in turn: the work of a crowded machine goes up and down.
        List<Dictionary<string, double>> under = [], rates = [];
        while (Stopwatch.GetTimestamp() < end && frozen == "")
        {
            if (native)
            {
                if (recordings % 2 == 1) rates.Add(Measure(workers, 2_000));
                if (sampler == "none")
                {
                    if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                    frozen = Check(workers);
                    recordings++;
                    continue;
                }
                if (sampler == "runtime")
                {
                    using (DotNetPprof.Pprof.Start(new() { Cpu = Path.Combine(Path.GetTempPath(), $"stress-{Environment.ProcessId}.pb.gz"), CpuSampler = DotNetPprof.CpuSampler.Runtime }))
                        if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                    frozen = Check(workers);
                    recordings++;
                    continue;
                }
                using var source = new WindowsCpuSource(long.Parse(sampler) * 1_000_000) { IncompleteHook = Where };
                source.Start();
                source.OpenWindow(Stopwatch.GetTimestamp());
                // Short recordings and long ones: the start and the stop are part of the test.
                if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                frozen = Check(workers);
                source.CloseWindow(Stopwatch.GetTimestamp());
                var set = source.Stop();
                var s = source.Statistics;
                totals.Ticks += s.Ticks; totals.Samples += s.Samples; totals.Lost += s.Lost; totals.Failed += s.Failed; totals.Rescued += s.Rescued;
                totals.OffCpu += s.OffCpu; totals.HeldTotal += s.HeldTotal; totals.HeldMax = Math.Max(totals.HeldMax, s.HeldMax); totals.WaitTotal += s.WaitTotal; totals.WaitMax = Math.Max(totals.WaitMax, s.WaitMax); totals.Busy += s.Busy; totals.Woken += s.Woken;
                walked += source.Walked; incomplete += source.Incomplete;
                recordings++;
                if (recordings % 4 == 0) Print();
            }
            else
            {
                if (recordings++ == 0) ManagedLoop(() => Volatile.Read(ref stop));
                Thread.Sleep(1000);
                frozen = Check(workers);
                Console.WriteLine($"managed loop: {Stopwatch.GetElapsedTime(end - seconds * Stopwatch.Frequency).TotalSeconds:0} s, {s_managedSamples} samples");
            }
        }
        if (frozen != "") { Console.WriteLine("FROZEN: " + frozen); Environment.Exit(2); }
        foreach (var (where, n) in s_where.OrderByDescending(x => x.Value).Take(12)) Console.WriteLine($"  not to the root {n,7}: {where}");
        Console.WriteLine("steps a second without and with the sampler:");
        foreach (var name in workers.Select(w => w.Name).Distinct())
        {
            double without = rates.Select(r => r[name]).DefaultIfEmpty().Average(), with = under.Select(r => r[name]).DefaultIfEmpty().Average();
            Console.WriteLine($"  {name,-14} {without,12:0} {with,12:0} {with / without,8:0.00}  ({string.Join(' ', rates.Zip(under, (a, b) => $"{b[name] / a[name]:0.00}"))})");
        }
        Volatile.Write(ref stop, true);
        foreach (var t in threads) if (!t.Join(10_000)) { Console.WriteLine($"FROZEN at the end: {t.Name}"); Environment.Exit(2); }
        Console.WriteLine($"ok: {recordings} recordings, {threads.Length} workers");
        return 0;

        void Print()
        {
            double micros = 1e6 / Stopwatch.Frequency;
            Console.WriteLine($"{recordings} recordings: {totals.Samples} samples in {totals.Ticks} ticks, lost {totals.Lost}, woken {totals.Woken}, failed {totals.Failed}, rescued {totals.Rescued}, " +
                $"stopped for {totals.HeldTotal * micros / Math.Max(1, totals.Samples):0.0} us on average, {totals.HeldMax * micros:0} us at most, after a wait of {totals.WaitTotal * micros / Math.Max(1, totals.Samples):0.0} us, {totals.WaitMax * micros:0} at most; " +
                $"loop {totals.Busy * micros / Math.Max(1, totals.Ticks):0} us a tick; {100.0 * incomplete / Math.Max(1, walked):0.00} % of the stacks not to the root; {GC.CollectionCount(0)} GCs");
        }
    }

    private static Dictionary<string, double> Measure(List<Worker> workers, int milliseconds)
    {
        var before = workers.Select(w => Interlocked.Read(ref w.Steps)).ToArray();
        var clock = Stopwatch.StartNew();
        Thread.Sleep(milliseconds);
        return workers.Select((w, i) => (w.Name, Rate: (Interlocked.Read(ref w.Steps) - before[i]) / clock.Elapsed.TotalSeconds)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Sum(x => x.Rate));
    }

    private static string Check(List<Worker> workers)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var w in workers)
        {
            var steps = Interlocked.Read(ref w.Steps);
            if (steps != w.LastSteps || w.LastChange == 0) (w.LastSteps, w.LastChange) = (steps, now);
            else if (Stopwatch.GetElapsedTime(w.LastChange).TotalSeconds > 10) return w.Name;
        }
        return "";
    }

    private static readonly Dictionary<string, int> s_where = [];
    private static readonly (ulong Start, ulong End, string Name)[] s_modules = Modules().Cast<ProcessModule>().Select(m => ((ulong)m.BaseAddress, (ulong)m.BaseAddress + (ulong)m.ModuleMemorySize, m.ModuleName)).ToArray();

    // It fails while another thread loads or unloads a library.
    private static ProcessModuleCollection Modules()
    {
        while (true) try { return Process.GetCurrentProcess().Modules; } catch (System.ComponentModel.Win32Exception) { }
    }

    private static void Where(ReadOnlySpan<ulong> frames, NativeRecord* record)
    {
        uint flags = record->Flags, bytes = record->StackBytes;
        string Name(ulong a) => s_modules.FirstOrDefault(m => a >= m.Start && a < m.End) is { Name: { } n } m ? $"{n}+{a - m.Start:x}" : "?";
        var key = $"flags {flags} {(bytes == 0 ? "no stack " : "")}{(frames.Length > 1 ? frames.Length > 2 ? "3+" : "2" : "1")} frames, last {Name(frames[^1])}{(frames.Length > 1 ? " below " + Name(frames[^2]) : "")}";
        lock (s_where) s_where[key] = s_where.GetValueOrDefault(key) + 1;
    }

    private static long s_managedSamples;

    private static void ManagedLoop(Func<bool> stopped) => new Thread(() =>
    {
        var context = (byte*)NativeMemory.AlignedAlloc(1232, 16);
        var own = WindowsInterop.GetCurrentThreadId();
        while (!stopped())
        {
            foreach (ProcessThread t in Process.GetCurrentProcess().Threads)
            {
                if (t.Id == own) continue;
                var handle = WindowsInterop.OpenThread(WindowsInterop.ThreadSuspendResume | WindowsInterop.ThreadGetContext, 0, (uint)t.Id);
                if (handle == 0) continue;
                for (var i = 0; i < 20; i++)
                {
                    *(uint*)(context + 0x30) = 0x100003;
                    if (SuspendThread(handle) == 0xFFFFFFFF) break;
                    GetThreadContext(handle, context);
                    ResumeThread(handle);
                    s_managedSamples++;
                }
                WindowsInterop.CloseHandle(handle);
            }
        }
    }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();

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

    private static void Library()
    {
        if (NativeLibrary.TryLoad("winmm.dll", out var a)) NativeLibrary.Free(a);
        if (NativeLibrary.TryLoad("dbghelp.dll", out var b)) NativeLibrary.Free(b);
    }

    private static void Pool() => Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(Allocate).ContinueWith(_ => Thread.SpinWait(500)))).Wait();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Deep(int depth) { if (depth == 0) { Allocate(); return 0; } return Deep(depth - 1) + 1; }

    [LibraryImport("kernel32")] private static partial uint SuspendThread(nint thread);
    [LibraryImport("kernel32")] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32")] private static partial int GetThreadContext(nint thread, void* context);
}

static partial class Exits
{
    private static readonly string[] s_ways = ["ExitProcess", "Exit", "return", "FailFast", "TerminateProcess"];

    /// <summary>
    /// ExitProcess ends the other threads first and only then the caller. A caller that the sampler had asked to stop at
    /// that moment would stay stopped, as nobody is left to resume it, if the sampler did not hold the loader lock then
    /// (without it 6 of 3000 processes hung). In an app the profiler ends the sampler before an ordinary exit; here
    /// nothing does.
    /// </summary>
    public static int Run(int all, bool sampler)
    {
        var hung = 0;
        foreach (var way in s_ways)
        {
            // Each of them writes an entry to the event log of Windows, which has room for so many.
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
                        if (!ready || (way is "ExitProcess" or "Exit" or "return" ? child.ExitCode != 7 : child.ExitCode is 0 or 7)) Interlocked.Increment(ref wrong);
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
        var source = new WindowsCpuSource(1_000_000);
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
            case "ExitProcess": ExitProcess(7); break;
            case "Exit": Environment.Exit(7); break;
            case "FailFast": Environment.FailFast("test"); break;
            case "TerminateProcess": Process.GetCurrentProcess().Kill(); break;
        }
        GC.KeepAlive(source);
        return 7;
    }

    [LibraryImport("kernel32")] private static partial void ExitProcess(uint code);
}

/// <summary>
/// Two threads wait and then work for 1.5 ms, again and again. Every look of the sampler that finds one of them at work
/// is counted by the time since that thread woke. Looks at moments that have nothing to do with the app give the same
/// number for every part of the work; a sampler in step with the waits of the app does not.
/// "sleep": the wait is a timer (Thread.Sleep). "event": another thread wakes them, at moments of its own.
/// </summary>
static unsafe class Phase
{
    private const int History = 256, WorkMicros = 1500, BinMicros = 50;
    private sealed class Worker { public uint Tid; public readonly long[] Starts = new long[History]; public long Count; public readonly long[] All = new long[1 << 16]; }

    public static int Run(int seconds, string wait)
    {
        var stop = false;
        var workers = Enumerable.Range(0, 2).Select(_ => new Worker()).ToArray();
        using var signal = new SemaphoreSlim(0);
        var work = Stopwatch.Frequency * WorkMicros / 1_000_000;
        var threads = workers.Select(w => new Thread(() =>
        {
            w.Tid = WindowsInterop.GetCurrentThreadId();
            while (!Volatile.Read(ref stop))
            {
                if (wait == "sleep") Thread.Sleep(5); else signal.Wait();
                var start = Stopwatch.GetTimestamp();
                Volatile.Write(ref w.Starts[w.Count % History], start);
                w.All[w.Count & 0xFFFF] = start;
                Volatile.Write(ref w.Count, w.Count + 1);
                while (Stopwatch.GetTimestamp() - start < work) { }
            }
        }) { IsBackground = true }).ToList();
        if (wait != "sleep")
            threads.Add(new Thread(() =>
            {
                // It spins, so that the moment has nothing to do with the clock of the timers.
                var random = new Random(1);
                while (!Volatile.Read(ref stop))
                {
                    var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * random.Next(3000, 8000) / 1_000_000;
                    while (Stopwatch.GetTimestamp() < until) { }
                    signal.Release(workers.Length);
                }
            }) { IsBackground = true });
        // One thread that always runs: every look has a sample of it, with the moment it was planned for.
        uint beacon = 0;
        threads.Add(new Thread(() => { beacon = WindowsInterop.GetCurrentThreadId(); while (!Volatile.Read(ref stop)) { } }) { IsBackground = true });
        var looks = new List<(long Target, long Wake, long Time)>();
        foreach (var t in threads) t.Start();
        Thread.Sleep(500);

        var bins = new long[WorkMicros / BinMicros];
        var timers = new long[40];
        long spun = 0;
        var kinds = new long[3, 5];
        long outside = 0;
        void Look(NativeRecord* record)
        {
            if (record->Tid == beacon) looks.Add((record->Target, record->Wake, record->Time));
            foreach (var w in workers)
            {
                if (w.Tid != record->Tid) continue;
                long best = 0;
                for (var i = 0; i < History; i++)
                    if (Volatile.Read(ref w.Starts[i]) is var start && start <= record->Time && start > best) best = start;
                var micros = (record->Time - best) * 1_000_000 / Stopwatch.Frequency;
                if (best != 0 && micros < WorkMicros)
                {
                    bins[micros / BinMicros]++;
                    // When did the timer of this look end, against the moment the thread woke?
                    {
                        // Which looks see the first, the second and the third half millisecond of the work?
                        var row = micros < 100 ? -1 : micros < 500 ? 0 : micros < 1000 ? 1 : 2;
                        var since = (record->Wake - best) * 1_000_000 / Stopwatch.Frequency;
                        var spin = (record->Time - record->Wake) * 1_000_000 / Stopwatch.Frequency;
                        var kind = record->Wake == 0 ? 0 : since is >= -100 and < 100 ? 1 : spin < 60 ? 2 : since < 0 ? 3 : 4;
                        if (row >= 0) kinds[row, kind]++;
                    }
                    if (record->Wake == 0) spun++;
                    else if ((record->Wake - best) * 1_000_000 / Stopwatch.Frequency is var timer && timer >= -1000 && timer < 1000) timers[(timer + 1000) / BinMicros]++;
                }
                else outside++;
            }
        }
        NativeSampler statistics;
        using (var source = new WindowsCpuSource(1_000_000) { RecordHook = Look })
        {
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(seconds * 1000);
            source.CloseWindow(Stopwatch.GetTimestamp());
            source.Stop();
            statistics = source.Statistics;
        }
        Volatile.Write(ref stop, true);
        var bursts = workers.Sum(w => Volatile.Read(ref w.Count));
        var mean = bins.Average();
        Console.WriteLine($"{wait}, options {Environment.GetEnvironmentVariable("DPP_OPTIONS") ?? "0"}: {statistics.Ticks} looks, {statistics.Samples} samples, {statistics.Woken} left out as just woken (option 4: late), timer every {statistics.Grid / 10.0:0} us, {bursts} times at work, {outside} samples outside the work");
        Console.WriteLine("microseconds since the thread woke: looks that saw it there, and against the mean (1.00 everywhere: no bias)");
        for (var i = 0; i < bins.Length; i++)
            Console.WriteLine($"  {i * BinMicros,5} {bins[i],7} {bins[i] / mean,6:0.00}  {new string('#', (int)Math.Round(20 * bins[i] / mean))}");
        Console.WriteLine($"the timer of the look ended so long after the thread woke (looks without a timer: {spun})");
        for (var i = 0; i < timers.Length; i++) Console.Write($"{i * BinMicros - 1000}:{timers[i]} ");
        Console.WriteLine();
        // Every look, by the time from the last waking of a worker to the moment it was planned for.
        var starts = workers.SelectMany(w => w.All.Take((int)Math.Min(w.Count, w.All.Length))).Order().ToArray();
        var planned = new long[30]; var done = new long[30]; var late = new long[30]; var lateness = new long[30];
        foreach (var (target, wake, time) in looks)
        {
            if (target == 0) continue;
            foreach (var (moment, counts) in new[] { (target, planned), (time, done) })
            {
                var at = Array.BinarySearch(starts, moment);
                if (at < 0) at = ~at - 1;
                if (at < 0) continue;
                var bin = (moment - starts[at]) * 1_000_000 / Stopwatch.Frequency / 100;
                if (bin >= 30) continue;
                counts[bin]++;
                if (counts == planned && wake > target) { late[bin]++; lateness[bin] += (wake - target) * 1_000_000 / Stopwatch.Frequency; }
            }
        }
        Console.WriteLine($"all {looks.Count} looks by the time since a worker woke, in steps of 100 us: planned / done / of the planned ones late (mean us late)");
        for (var i = 0; i < 30; i++) Console.Write($"{i * 100}:{planned[i]}/{done[i]}/{late[i]}({(late[i] > 0 ? lateness[i] / late[i] : 0)}) ");
        Console.WriteLine();
        Console.WriteLine("looks by part of the work: without a timer / timer ended as the thread woke / look right at the end of the timer / timer ended before the thread woke / after");
        for (var row = 0; row < 3; row++) Console.WriteLine($"part {row}: {kinds[row, 0]} / {kinds[row, 1]} / {kinds[row, 2]} / {kinds[row, 3]} / {kinds[row, 4]}");
        return 0;
    }
}
