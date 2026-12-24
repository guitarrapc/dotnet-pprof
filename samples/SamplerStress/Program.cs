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
//   SamplerStress stress <seconds>   every kind of work that takes locks in the runtime or the OS, while the sampler
//                                    runs: exit code 2 when a worker made no progress for 10 s
//   SamplerStress managed <seconds>  the same with a sampling loop in C#, to see it freeze
var mode = args.Length > 0 ? args[0] : "stress";
var seconds = args.Length > 1 ? int.Parse(args[1]) : 30;
return mode switch
{
    "running" => Checks.Running(),
    "unwind" => Checks.Unwind(),
    "stress" => Stress.Run(seconds, native: true),
    "managed" => Stress.Run(seconds, native: false),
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
                    if (!ok || *(byte*)pc == 0x5C) { skipped++; continue; }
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
            if (different > compared / 100) failed++;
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

    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] private static partial uint* RtlLookupFunctionEntry(ulong pc, out ulong imageBase, void* history);
    [LibraryImport("kernel32")] private static partial void* RtlVirtualUnwind(uint type, ulong image, ulong pc, uint* entry, byte* context, out void* data, out ulong frame, void* pointers);
}

static unsafe partial class Stress
{
    private sealed class Worker { public required string Name; public required Action Step; public long Steps; public long LastSteps; public long LastChange; }

    public static int Run(int seconds, bool native)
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
        var rates = Measure(workers, 5000);

        var end = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
        var recordings = 0;
        var totals = new NativeSampler();
        long walked = 0, incomplete = 0;
        Dictionary<string, double>? under = null;
        while (Stopwatch.GetTimestamp() < end && frozen == "")
        {
            if (native)
            {
                using var source = new WindowsCpuSource(1_000_000) { IncompleteHook = Where };
                source.Start();
                source.OpenWindow(Stopwatch.GetTimestamp());
                // Short recordings and long ones: the start and the stop are part of the test.
                if (recordings % 4 == 3) under = Measure(workers, 10_000); else Thread.Sleep(300);
                frozen = Check(workers);
                source.CloseWindow(Stopwatch.GetTimestamp());
                var set = source.Stop();
                var s = source.Statistics;
                totals.Ticks += s.Ticks; totals.Samples += s.Samples; totals.Lost += s.Lost; totals.Failed += s.Failed; totals.Rescued += s.Rescued;
                totals.OffCpu += s.OffCpu; totals.HeldTotal += s.HeldTotal; totals.HeldMax = Math.Max(totals.HeldMax, s.HeldMax); totals.WaitTotal += s.WaitTotal; totals.WaitMax = Math.Max(totals.WaitMax, s.WaitMax); totals.Busy += s.Busy;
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
        foreach (var (name, rate) in rates) Console.WriteLine($"  {name,-14} {rate,12:0} {under?.GetValueOrDefault(name) ?? 0,12:0}");
        Volatile.Write(ref stop, true);
        foreach (var t in threads) if (!t.Join(10_000)) { Console.WriteLine($"FROZEN at the end: {t.Name}"); Environment.Exit(2); }
        Console.WriteLine($"ok: {recordings} recordings, {threads.Length} workers");
        return 0;

        void Print()
        {
            double micros = 1e6 / Stopwatch.Frequency;
            Console.WriteLine($"{recordings} recordings: {totals.Samples} samples in {totals.Ticks} ticks, lost {totals.Lost}, failed {totals.Failed}, rescued {totals.Rescued}, " +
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
    private static readonly (ulong Start, ulong End, string Name)[] s_modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Select(m => ((ulong)m.BaseAddress, (ulong)m.BaseAddress + (ulong)m.ModuleMemorySize, m.ModuleName)).ToArray();

    private static void Where(ReadOnlySpan<ulong> frames, uint flags, uint bytes)
    {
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
