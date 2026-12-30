using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Windows;

// Checks of the Windows CPU sampler that a unit test is too short for (x64). samples/SamplerStress is the same for macOS.
//   WindowsSamplerStress unwind             X64Unwinder against RtlVirtualUnwind, over the code of the loaded modules
//   WindowsSamplerStress walk <seconds>     whole stacks of ordinary .NET work, against the tables that the runtime has for them:
//                                           exit code 3 when more than 0.5 % have a wrong caller or stop too early
//   WindowsSamplerStress stress <seconds> [os|runtime|none]
//                                           every kind of work that takes locks in the runtime or the OS, while the sampler
//                                           (or the runtime's, or nothing) records: exit code 2 when a worker made no
//                                           progress for 10 s. Every 30 s it says what memory the process has.
//   WindowsSamplerStress exit <times>       the process ends while the sampler runs, in every way there is: exit code 2 when it hangs
//   WindowsSamplerStress long <seconds>     one recording while threads start and end: does the sampler keep anything of them?
if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) { Console.WriteLine("Windows x64 only"); return 1; }
var mode = args.Length > 0 ? args[0] : "stress";
// An exception that nobody handles ends the process here, with what it was: the runtime would write it to the event log of Windows.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Console.WriteLine($"UNHANDLED: {e.ExceptionObject}");
    Console.Out.Flush();
    Process.GetCurrentProcess().Kill();
};
var seconds = args.Length > 1 && int.TryParse(args[1], out var number) ? number : 30;
return mode switch
{
    "unwind" => Checks.Unwind(),
    "walk" => Checks.Walk(seconds),
    "stress" => Stress.Run(seconds, args.Length > 2 ? args[2] : "os"),
    "exit" => Exits.Run(seconds, sampler: args is not [.., "none"]),
    "exit-child" => Exits.Child(args[1], sampler: args is not [.., "none"]),
    "long" => Long.Run(seconds, sampler: args is not [.., "none"]),
    _ => 1,
};

static unsafe partial class Checks
{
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

    private static readonly System.Text.RegularExpressions.Regex s_line = new(@"^(\S+) (\w+) (\w+) (\w+) (\S+) (\d+)ms$");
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
            // A regex (a large method with jump tables) and string methods that use stackalloc.
            () => { var m = s_line.Match("2026-12-30T10:00:00 INFO user12 GET /api/item/77?q=123456 45ms"); GC.KeepAlive(m.Groups[5].Value.ToLower().Split('?')[0].Replace("/api/", "/") + m.Groups[3].Value.Trim()); },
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
            // What the tables say the caller is, and the code before it: is it a call that the walk does not know?
            var before = new byte[16];
            var caller = registers[16];
            var read = caller > 16 && WindowsInterop.TryRead(caller - 16, before);
            var callerTable = caller == 0 ? null : RtlLookupFunctionEntry(caller - 1, out var callerImage, null);
            if (examples[key] is 1 or 50 && dumps.Count < 60 && table != null)
                dumps.Add((key, $"DUMP {key} at {at:x} method {its + table[0]:x} rsp {registers[4]:x} rbp {registers[5]:x} [{unwinder.Explain(n <= 1 ? at : at - 1)}] caller {caller:x} ({(callerTable == null ? "no table" : "table")}, {(read ? Convert.ToHexString(before) : "unreadable")}) {Convert.ToHexString(new ReadOnlySpan<byte>((void*)(its + table[0]), (int)Math.Min(table[1] - table[0], 9000)))}"));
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
        // Measured (a desktop PC): 0.02 to 0.03 % together.
        return all < 1000 || different > all / 200 || longer > all / 200 ? 3 : 0;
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

    public static int Run(int seconds, string sampler)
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
        // The watch must not need the runtime: it is a managed thread too, so the caller of this program has a time limit.
        foreach (var t in threads) t.Start();
        Thread.Sleep(500);

        var clock = Stopwatch.StartNew();
        var frozen = "";
        int recordings = 0;
        long samples = 0, said = 0;
        // Stretches with the sampler and without, in turn: the work of a crowded machine goes up and down.
        List<Dictionary<string, double>> under = [], rates = [];
        while (clock.Elapsed.TotalSeconds < seconds && frozen == "")
        {
            if (recordings % 2 == 1) rates.Add(Measure(workers, 2_000));
            // Short recordings and long ones: the start and the stop are part of the test.
            void Stretch() { if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300); }
            if (sampler == "os")
            {
                using var source = new WindowsCpuSource(1_000_000);
                source.Start();
                source.OpenWindow(Stopwatch.GetTimestamp());
                Stretch();
                source.CloseWindow(Stopwatch.GetTimestamp());
                samples += source.Stop().Samples;
            }
            else if (sampler == "runtime")
            {
                using (DotNetPprof.Pprof.Start(new() { Cpu = Path.Combine(Path.GetTempPath(), $"stress-{Environment.ProcessId}.pb.gz"), CpuSampler = DotNetPprof.CpuSampler.Runtime })) Stretch();
            }
            else Stretch();
            frozen = Check(workers);
            recordings++;
            if (clock.Elapsed.TotalSeconds < said) continue;
            said += 30;
            Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0} s: {recordings} recordings, {samples} samples; {Memory()}");
        }
        if (frozen != "") { Console.WriteLine("FROZEN: " + frozen); Environment.Exit(2); }
        Console.WriteLine("steps a second without and with the sampler:");
        foreach (var name in workers.Select(w => w.Name).Distinct())
        {
            double without = rates.Select(r => r[name]).DefaultIfEmpty().Average(), with = under.Select(r => r[name]).DefaultIfEmpty().Average();
            Console.WriteLine($"  {name,-14} {without,12:0} {with,12:0} {with / without,8:0.00}");
        }
        Volatile.Write(ref stop, true);
        foreach (var t in threads) if (!t.Join(10_000)) { Console.WriteLine($"FROZEN at the end: {t.Name}"); Environment.Exit(2); }
        Console.WriteLine($"ok: {recordings} recordings, {threads.Length} workers; {Memory()}");
        return 0;
    }

    // Does memory grow, and whose is it: the GC's, or native? And where the runtime has put its code so far: it keeps a
    // table by address, with a node of 2 KB for every 32 MB that ever held code, and never frees one.
    private static readonly HashSet<ulong> s_code = [];
    private static long s_methods, s_methodsAt;
    private static string Memory()
    {
        using var process = Process.GetCurrentProcess();
        const double Mb = 1 << 20;
        MemoryInformation info;
        for (ulong at = 0x10000; WindowsInterop.VirtualQuery((void*)at, &info, (nuint)sizeof(MemoryInformation)) != 0; at = info.Base + info.Size)
            if (info.State == WindowsInterop.MemCommit && (info.Protect & 0xF0) != 0 && info.Type != 0x1000000)
                for (var a = info.Base >> 25; a <= (info.Base + info.Size - 1) >> 25; a++) s_code.Add(a);
        nuint heaps = 0;
        var handles = stackalloc nint[256];
        for (int i = 0, count = (int)Math.Min(GetProcessHeaps(256, handles), 256); i < count; i++)
        {
            var summary = new HeapSummaryData { Size = (uint)sizeof(HeapSummaryData) };
            if (HeapSummary(handles[i], 0, &summary) != 0) heaps += summary.Allocated;
        }
        long methods = System.Runtime.JitInfo.GetCompiledMethodCount(), now = Environment.TickCount64;
        var rate = s_methodsAt == 0 ? 0 : (methods - s_methods) * 1000 / Math.Max(1, now - s_methodsAt);
        (s_methods, s_methodsAt) = (methods, now);
        return $"private {process.PrivateMemorySize64 / Mb:0.0} MB, GC {GC.GetGCMemoryInfo().TotalCommittedBytes / Mb:0.0} MB, native heaps {heaps / Mb:0.0} MB, handles {process.HandleCount}, " +
            $"code in {s_code.Count} areas of 32 MB so far, {rate} methods compiled a second";
    }

    [StructLayout(LayoutKind.Sequential)] private struct HeapSummaryData { public uint Size; public nuint Allocated, Committed, Reserved, MaxReserve; }
    [LibraryImport("kernel32")] private static partial uint GetProcessHeaps(uint count, nint* heaps);
    [LibraryImport("kernel32")] private static partial int HeapSummary(nint heap, uint flags, HeapSummaryData* summary);

    private static Dictionary<string, double> Measure(List<Worker> workers, int milliseconds)
    {
        var before = workers.Select(w => Interlocked.Read(ref w.Steps)).ToArray();
        var clock = Stopwatch.StartNew();
        Thread.Sleep(milliseconds);
        return workers.Select((w, i) => (w.Name, Rate: (Interlocked.Read(ref w.Steps) - before[i]) / clock.Elapsed.TotalSeconds)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Sum(x => x.Rate));
    }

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
            // Not one step in 10 s, and in 30 times what a step of this worker takes on this machine: with 50 times as many
            // threads as cores, a worker that starts threads took 16 s for a step on a runner, with or without a sampler.
            else if (frozen == "" && Stopwatch.GetElapsedTime(w.LastChange).TotalSeconds is var still && still > 10 &&
                still > 30 * Stopwatch.GetElapsedTime(s_firstCheck, now).TotalSeconds / Math.Max(1, steps)) frozen = w.Name;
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

    private static void Library()
    {
        if (NativeLibrary.TryLoad("winmm.dll", out var a)) NativeLibrary.Free(a);
        if (NativeLibrary.TryLoad("dbghelp.dll", out var b)) NativeLibrary.Free(b);
    }

    private static void Pool() => Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(Allocate).ContinueWith(_ => Thread.SpinWait(500)))).Wait();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Deep(int depth) { if (depth == 0) { Allocate(); return 0; } return Deep(depth - 1) + 1; }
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
/// One long recording of an app whose threads come and go, as those of a thread pool do. The sampler keeps a handle and
/// some state for every thread: what it keeps must not grow with the threads that have ended.
/// </summary>
static unsafe class Long
{
    public static int Run(int seconds, bool sampler)
    {
        var stop = false;
        long started = 0;
        var starters = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => { Thread.SpinWait(200_000); Thread.Sleep(30); })).ToArray();
                foreach (var t in threads) t.Start();
                foreach (var t in threads) t.Join();
                Interlocked.Add(ref started, threads.Length);
            }
        }) { IsBackground = true }).ToArray();
        foreach (var t in starters) t.Start();
        Thread.Sleep(2000);
        using var source = sampler ? new WindowsCpuSource(1_000_000) : null;
        source?.Start();
        source?.OpenWindow(Stopwatch.GetTimestamp());
        var lines = new List<(double Seconds, int Handles, double Private)>();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(Math.Max(1000, seconds * 1000 / 12));
            // A Thread object of .NET holds a handle until it is finalized: those are not the sampler's.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var process = Process.GetCurrentProcess();
            lines.Add((clock.Elapsed.TotalSeconds, process.HandleCount, process.PrivateMemorySize64 / 1048576.0));
            Console.WriteLine($"{(sampler ? "recording" : "no sampler")}, after {lines[^1].Seconds,5:0} s: {Interlocked.Read(ref started),7} threads have ended, handles {lines[^1].Handles}, private {lines[^1].Private:0.0} MB, GC heap {GC.GetTotalMemory(false) / 1048576.0:0.0} MB, the sampler holds {source?.Held}");
        }
        // The handles of the process say little: the runtime closes those of its own ended threads when it likes.
        var held = source?.Held ?? default;
        source?.CloseWindow(Stopwatch.GetTimestamp());
        var samples = source?.Stop().Samples;
        Volatile.Write(ref stop, true);
        foreach (var t in starters) t.Join();
        // From the first quarter on: the pool of the runtime and the like settle first.
        var from = lines[lines.Count / 4];
        var grown = lines[^1].Handles - from.Handles;
        Console.WriteLine($"{samples} samples; handles grew by {grown} from {from.Seconds:0} s to the end, private memory by {lines[^1].Private - from.Private:0.0} MB");
        if (held.Listed + held.Retiring <= 200) return 0;
        Console.WriteLine($"WRONG: the sampler holds the handles of {held.Listed} + {held.Retiring} threads, of which some 20 are alive");
        return 3;
    }
}
