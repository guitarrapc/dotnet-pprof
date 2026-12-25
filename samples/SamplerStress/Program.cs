using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.MacOS;
using DotNetPprof.Native.Sampling.Windows;

// Checks of the Windows and macOS CPU samplers that a unit test is too short for. On macOS: stress and exit.
//   SamplerStress running            does QueryThreadCycleTime tell a running thread from a waiting one?
//   SamplerStress unwind             X64Unwinder against RtlVirtualUnwind, over the code of the loaded modules
//   SamplerStress walk <seconds>     whole stacks of ordinary .NET work, against the tables that the runtime has for them:
//                                    exit code 3 when more than 0.5 % have a wrong caller or 2 % stop too early
//   SamplerStress stress <seconds> [period in ms, or "runtime": the runtime's sampler, or "none", "ring", "pss", "threads" or "memory", for comparison]
//                                    every kind of work that takes locks in the runtime or the OS, while the sampler
//                                    runs: exit code 2 when a worker made no progress for 10 s (macOS: 40 s)
//   SamplerStress exit <times> ["none"]       the process ends while the sampler runs, in every way there is: exit code 2 when it hangs
//   SamplerStress phase <seconds> [sleep|event|idle] [busy]  how long after a thread woke do the looks of the sampler see it?
//   SamplerStress long <seconds> [none]  one recording while threads start and end: do handles or memory grow in it?
//   SamplerStress managed <seconds>  the same with a sampling loop in C#, to see it freeze
//   SamplerStress none <seconds>     the same work without a sampler: what the runtime does on its own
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
    "running" => Checks.Running(),
    "unwind" => Checks.Unwind(),
    "walk" => Checks.Walk(seconds),
    "stress" => Stress.Run(seconds, native: true, args.Length > 2 ? args[2] : "1"),
    "exit" => Exits.Run(seconds, sampler: args is not [.., "none"]),
    "exit-child" => Exits.Child(args[1], sampler: args is not [.., "none"]),
    "managed" => Stress.Run(seconds, native: false),
    "none" => Stress.Run(seconds, native: false, "none"),
    "long" => Long.Run(seconds, sampler: args is not [.., "none"]),
    "phase" => Phase.Run(seconds, args.Length > 2 ? args[2] : "sleep", args is [.., "busy"]),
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
    private /// <summary>
/// DPP_JIT_LOG=1: which methods the runtime compiles after the first 20 s, and in which tier, without the dynamic methods
/// of the workload: what is compiled when the runtime begins to put code at new addresses? At most 1500 lines.
/// </summary>
sealed class CompiledLog : System.Diagnostics.Tracing.EventListener
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private int _lines;

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        // JIT (0x10) and Compilation (0x1000000000): MethodLoadVerbose, and the background work of tiered compilation.
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1000000010);
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        var seconds = Stopwatch.GetElapsedTime(_start).TotalSeconds;
        if (seconds < 20 || e.EventName is null || e.Payload is null || e.PayloadNames is null) return;
        object? Field(string name) => e.PayloadNames.IndexOf(name) is var i and >= 0 ? e.Payload[i] : null;
        string line;
        if (e.EventName.StartsWith("MethodLoadVerbose", StringComparison.Ordinal))
        {
            var type = Field("MethodNamespace") as string ?? "";
            if (type == "dynamicClass" || type.StartsWith("Stress", StringComparison.Ordinal)) return; // the workload's own
            // Bits 7 to 9 of the flags: 1 not optimized, 2 optimized, 3 quick (tier 0), 4 tier 1, 5 tier 1 on-stack replacement.
            var tier = Convert.ToUInt32(Field("MethodFlags") ?? 0u) >> 7 & 7;
            line = $"tier {tier switch { 1 => "minopt", 2 => "optimized", 3 => "0", 4 => "1", 5 => "1-osr", _ => tier.ToString() }} {type}.{Field("MethodName")}";
        }
        else if (e.EventName.StartsWith("TieredCompilation", StringComparison.Ordinal))
            line = $"{e.EventName} {string.Join(' ', e.PayloadNames.Zip(e.Payload, (n, v) => $"{n}={v}"))}";
        else return;
        if (Interlocked.Increment(ref _lines) <= 1500) Console.WriteLine($"compiled at {seconds:0.0} s: {line}");
    }
}

/// <summary>Stops threads and lets them go on, from native code (native/heap_walk.c), as the sampler does and nothing else.</summary>
static unsafe class Suspender
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Native { public nint* Threads; public ulong* Cycles; public uint Count, Period, What; public volatile uint Stop, Done; public ulong Stopped; public nint LockLoader, UnlockLoader; }
    [DllImport("dpp_heap_walk")] private static extern int dpp_suspend(Native* suspender);
    private static Native* s_native;
    private static nint[]? s_handles;
    private static ulong s_stopped;
    private static int s_times;
    public static string Told => s_times == 0 ? "" : $", {s_stopped} stops of {s_handles!.Length} threads in {s_times} stretches";

    public static void Begin(List<Worker> workers, int what)
    {
        if (s_handles is null)
        {
            // The threads that there are now, once: the workers, and what the runtime and the thread pool have.
            var only = Environment.GetEnvironmentVariable("DPP_SUSPEND_ONLY");
            var own = WindowsInterop.GetCurrentThreadId();
            var kinds = workers.Where(w => w.Tid != 0).ToDictionary(w => w.Tid, w => w.Name);
            var ids = new List<uint>();
            using var process = Process.GetCurrentProcess();
            foreach (ProcessThread t in process.Threads)
            {
                var id = (uint)t.Id;
                var kind = kinds.GetValueOrDefault(id, "runtime");
                if (id != own && (string.IsNullOrEmpty(only) || only == kind)) ids.Add(id);
                t.Dispose();
            }
            s_handles = ids.Select(id => WindowsInterop.OpenThread(WindowsInterop.ThreadSuspendResume | WindowsInterop.ThreadGetContext | WindowsInterop.ThreadQueryLimitedInformation, 0, id)).Where(h => h != 0).ToArray();
            Console.WriteLine($"threads are stopped ({what}: 1 only that, 2 with their registers read, 3 and under the loader lock): {s_handles.Length} threads{(string.IsNullOrEmpty(only) ? "" : " of " + only)}");
        }
        var ntdll = NativeLibrary.Load("ntdll.dll");
        s_native = (Native*)NativeMemory.AllocZeroed((nuint)sizeof(Native));
        s_native->Threads = (nint*)NativeMemory.AllocZeroed((nuint)s_handles.Length, 8);
        s_native->Cycles = (ulong*)NativeMemory.AllocZeroed((nuint)s_handles.Length, 8);
        for (var i = 0; i < s_handles.Length; i++) s_native->Threads[i] = s_handles[i];
        s_native->Count = (uint)s_handles.Length;
        s_native->Period = uint.TryParse(Environment.GetEnvironmentVariable("DPP_SUSPEND_PERIOD"), out var period) && period > 0 ? period : 5;
        s_native->What = (uint)what;
        s_native->LockLoader = NativeLibrary.GetExport(ntdll, "LdrLockLoaderLock");
        s_native->UnlockLoader = NativeLibrary.GetExport(ntdll, "LdrUnlockLoaderLock");
        if (dpp_suspend(s_native) == 0) { s_native->Done = 1; Console.WriteLine("threads are not stopped: the thread for it did not start"); }
    }

    public static void End()
    {
        if (s_native == null) return;
        s_native->Stop = 1;
        while (s_native->Done == 0) Thread.Sleep(1);
        s_stopped += s_native->Stopped;
        s_times++;
        NativeMemory.Free(s_native->Threads);
        NativeMemory.Free(s_native->Cycles);
        NativeMemory.Free(s_native);
        s_native = null;
    }
}

/// <summary>
/// Who allocates the blocks of one size (DPP_TRACE_SIZE, in bytes) in the native heaps: every module's import of
/// RtlAllocateHeap is led through native/heap_walk.c, which keeps the callers. Only for looking into a leak.
/// </summary>
static unsafe class AllocationTrace
{
    public static uint Size;
    private static nint* s_table;
    [DllImport("dpp_heap_walk")] private static extern nint* dpp_trace(nint allocate, ulong size);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi, BestFitMapping = false)] private static extern nint GetProcAddress(nint module, string name);
    [DllImport("kernel32")] private static extern int VirtualProtect(void* address, nuint size, uint protection, out uint before);

    public static void Begin()
    {
        if (!OperatingSystem.IsWindows() || !uint.TryParse(Environment.GetEnvironmentVariable("DPP_TRACE_SIZE"), out var size) || size == 0) return;
        var walk = NativeLibrary.Load("dpp_heap_walk", typeof(AllocationTrace).Assembly, null);
        var to = NativeLibrary.GetExport(walk, "dpp_allocate");
        var allocate = GetProcAddress(GetModuleHandleW("ntdll.dll"), "RtlAllocateHeap");
        if (allocate == 0) return;
        s_table = dpp_trace(allocate, size);
        var written = 0;
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
        {
            var from = (byte*)module.BaseAddress;
            if ((nint)from == walk || module.ModuleName.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase)) continue;
            var pe = from + *(int*)(from + 0x3C);
            if (*(ushort*)(pe + 24) != 0x20B) continue; // PE32+
            var imports = *(uint*)(pe + 24 + 120);
            if (imports == 0) continue;
            // An import descriptor: 20 bytes, the name at 12, the table of addresses at 16; the last one is empty.
            for (var d = from + imports; *(uint*)(d + 12) != 0; d += 20)
                for (var slot = (nint*)(from + *(uint*)(d + 16)); *slot != 0; slot++)
                {
                    if (*slot != allocate || VirtualProtect(slot, 8, 4, out var before) == 0) continue;
                    *slot = to;
                    VirtualProtect(slot, 8, before, out _);
                    written++;
                }
        }
        Size = size;
        Console.WriteLine($"allocations of {size} bytes are traced: {written} imports of RtlAllocateHeap lead through the trace");
    }

    /// <summary>The return addresses kept for the block, innermost first; null when another block took its place in the table.</summary>
    public static ulong[]? Callers(ulong block)
    {
        var entry = s_table + (nint)((block >> 4) * 0x9E3779B97F4A7C15ul >> (64 - 17)) * 12;
        if ((ulong)entry[0] != block) return null;
        var callers = new List<ulong>();
        for (var i = 1; i < 12 && entry[i] != 0; i++) callers.Add((ulong)entry[i]);
        return callers.ToArray();
    }
}

sealed class Worker { public required string Name; public required Action Step; public long Steps; public long LastSteps; public long LastChange; public uint Tid; }

    // A worker without a step for 10 s: does it stand still because something left it suspended, and does it go on later?
    private static void Diagnose(List<Worker> workers, string sampler)
    {
        var still = workers.Where(w => w.LastChange != 0 && Stopwatch.GetElapsedTime(w.LastChange).TotalSeconds > 10).ToList();
        if (still.Count == 0) return;
        Console.WriteLine($"DIAGNOSE ({sampler}): {still.Count} of {workers.Count} workers without a step for 10 s: {string.Join(' ', still.GroupBy(w => w.Name).Select(g => $"{g.Key}:{g.Count()}"))}");
        var at = workers.ToDictionary(w => w, w => Interlocked.Read(ref w.Steps));
        for (var round = 0; round < 3; round++)
        {
            if (round > 0) Console.WriteLine($"DIAGNOSE round {round}: moved in the last 3 s, by kind: {string.Join(' ', workers.GroupBy(w => w.Name).Select(g => $"{g.Key}:{g.Count(w => Interlocked.Read(ref w.Steps) != at[w])}/{g.Count()}"))}");
            foreach (var w in workers) at[w] = Interlocked.Read(ref w.Steps);
            foreach (var w in still.Take(12))
            {
                var handle = WindowsInterop.OpenThread(0x0002 | 0x0040 | 0x0800, 0, w.Tid); // suspend/resume, query
                var count = handle == 0 ? uint.MaxValue : SuspendThread(handle);
                if (handle != 0 && count != uint.MaxValue) ResumeThread(handle);
                WindowsInterop.QueryThreadCycleTime(handle, out var cycles);
                Console.WriteLine($"DIAGNOSE round {round}: {w.Name} tid {w.Tid} steps {Interlocked.Read(ref w.Steps)} suspended {count} times before this, cycles {cycles}");
                if (handle != 0) WindowsInterop.CloseHandle(handle);
            }
            Thread.Sleep(3000);
        }
    }

    public static int Run(int seconds, bool native, string sampler = "1")
    {
        AllocationTrace.Begin();
        using var compiled = Environment.GetEnvironmentVariable("DPP_JIT_LOG") == "1" ? new CompiledLog() : null;
        var workers = new List<Worker>();
        // DPP_WORKERS_WITHOUT: kinds of workers that are left out, as "jit,assembly" for an app that makes no code at run time.
        var left = (Environment.GetEnvironmentVariable("DPP_WORKERS_WITHOUT") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (left.Length > 0) Console.WriteLine($"without the workers: {string.Join(' ', left)}");
        void Add(string name, int count, Action step) { for (var i = 0; i < count && !left.Contains(name); i++) workers.Add(new Worker { Name = name, Step = step }); }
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
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("DEEP") == "1") Add("deep", 2, () => Deep(2000));

        var stop = false;
        var threads = workers.Select(w => new Thread(() => { if (OperatingSystem.IsWindows()) w.Tid = WindowsInterop.GetCurrentThreadId(); while (!Volatile.Read(ref stop)) { w.Step(); Interlocked.Increment(ref w.Steps); } }, 4 << 20) { IsBackground = true, Name = "w " + w.Name }).ToArray();
        var frozen = "";
        // The watch must not need the runtime: it is a managed thread too, so the caller of this program has a time limit.
        foreach (var t in threads) t.Start();
        Thread.Sleep(500);

        var end = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
        var recordings = 0;
        ulong heldMost = 0, rescued = 0;
        var totals = new NativeSampler();
        long walked = 0, incomplete = 0;
        // Stretches with the sampler and without, in turn: the work of a crowded machine goes up and down.
        List<Dictionary<string, double>> under = [], rates = [];
        while (Stopwatch.GetTimestamp() < end && frozen == "")
        {
            if (sampler == "none")
            {
                Thread.Sleep(1000);
                frozen = Check(workers);
            }
            else if (native && OperatingSystem.IsMacOS() && sampler != "runtime")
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
            else if (native)
            {
                if (recordings % 2 == 1) rates.Add(Measure(workers, 2_000));
                if (sampler is "none" or "ring" or "pss" or "pss-slow" or "toolhelp" or "next" or "threads" or "memory" or "arrays" or "late" or "suspend1" or "suspend2" or "suspend3")
                {
                    // No sampler, but one of the things that it does besides stopping threads, for the same stretch:
                    // "ring": 16 MB of memory that come and go, as its buffer does (thought to move where the runtime puts its code: it does not);
                    // "pss": a snapshot of the threads of the process every 20 ms, from a thread of the highest priority
                    // ("pss-slow": every second; "toolhelp", "next": every 20 ms, with other ways to list the threads);
                    // "threads": three threads of the highest priority that begin and end;
                    // "memory": its table of threads, 8192 slots of 48 bytes, from the native heap;
                    // "suspend1": threads that have run are stopped and let go on, by a native thread, every DPP_SUSPEND_PERIOD
                    // ms (5); "suspend2": with GetThreadContext in between; "suspend3": and under the loader lock, as the
                    // sampler does. DPP_SUSPEND_ONLY: only the workers of that kind, or "runtime": only threads that are no workers.
                    var windows = OperatingSystem.IsWindows();
                    if (sampler.StartsWith("suspend") && windows) Suspender.Begin(workers, sampler[^1] - '0');
                    var ring = sampler == "ring" && windows ? WindowsInterop.VirtualAlloc(null, 16 << 20, WindowsInterop.MemReserve | WindowsInterop.MemCommit, WindowsInterop.PageReadWrite) : null;
                    var slots = sampler == "memory" ? NativeMemory.AllocZeroed(8192, 48) : null;
                    // "arrays": a byte[] of the size of the table of functions of every module, as the sampler has for the
                    // modules that it finds in stacks, anew with every recording.
                    var arrays = sampler == "arrays" && windows ? Tables() : null;
                    // "late": code of the class library that has not run before runs from the 20th stretch on, often
                    // enough to be compiled a second time: what the walk of the stacks is to the runtime, without a sampler.
                    if (sampler == "late" && recordings >= 20) for (var i = 0; i < 40; i++) s_late += Late(recordings * 40 + i);
                    var over = false;
                    var also = new List<Thread>();
                    for (var i = 0; i < (sampler == "threads" ? 3 : sampler is "pss" or "pss-slow" or "toolhelp" or "next" && windows ? 1 : 0); i++)
                    {
                        var thread = new Thread(() => { while (!Volatile.Read(ref over))
                            {
                                s_snapshots += sampler switch { "pss" or "pss-slow" => Snapshot(), "toolhelp" => Toolhelp(), "next" => Next(), _ => 0 };
                                for (var wait = sampler == "pss-slow" ? 50 : 1; wait > 0 && !Volatile.Read(ref over); wait--) Thread.Sleep(20);
                            }
                        }) { IsBackground = true, Priority = ThreadPriority.Highest };
                        thread.Start();
                        also.Add(thread);
                    }
                    if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                    Volatile.Write(ref over, true);
                    foreach (var thread in also) thread.Join();
                    if (ring != null) WindowsInterop.VirtualFree(ring, 0, WindowsInterop.MemRelease);
                    NativeMemory.Free(slots);
                    GC.KeepAlive(arrays);
                    Suspender.End();
                    frozen = Check(workers);
                    if (frozen != "") Diagnose(workers, sampler);
                    recordings++;
                    if (recordings % 16 == 0) Console.WriteLine($"{recordings} stretches: {Memory()}");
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
                var began = Stopwatch.GetTimestamp();
                source.Start();
                if (Stopwatch.GetElapsedTime(began).TotalSeconds > 2) Console.WriteLine($"DIAGNOSE: the start of recording {recordings} took {Stopwatch.GetElapsedTime(began).TotalSeconds:0.0} s");
                source.OpenWindow(Stopwatch.GetTimestamp());
                // Short recordings and long ones: the start and the stop are part of the test.
                if (recordings % 2 == 1) under.Add(Measure(workers, 2_000)); else Thread.Sleep(300);
                frozen = Check(workers);
                if (frozen != "") { var now = source.Statistics; Console.WriteLine($"DIAGNOSE: this recording: {now.Ticks} ticks, {now.Samples} samples, failed {now.Failed}, rescued {now.Rescued}"); Diagnose(workers, sampler); }
                source.CloseWindow(Stopwatch.GetTimestamp());
                began = Stopwatch.GetTimestamp();
                var set = source.Stop();
                if (Stopwatch.GetElapsedTime(began).TotalSeconds > 2) Console.WriteLine($"DIAGNOSE: the stop of recording {recordings} took {Stopwatch.GetElapsedTime(began).TotalSeconds:0.0} s");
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
        // A thread that the sampler holds for long is the harm that this run looks for (0.7 s before the watching thread).
        if (heldMost > 100_000_000) { Console.WriteLine($"HELD: the sampler stopped a thread for {heldMost / 1e6:0} ms"); return 2; }
        Console.WriteLine($"at the end: {Memory()}");
        Console.WriteLine($"ok: {recordings} recordings, {threads.Length} workers{(s_snapshots > 0 ? $", {s_snapshots} threads listed in snapshots" : "")}{Suspender.Told}{(s_late != 0 ? $", late code ran ({s_late})" : "")}{(s_tableBytes > 0 ? $", arrays of {s_tableBytes / 1024} KB in each stretch" : "")}" +
            (OperatingSystem.IsMacOS() && sampler != "none" ? $"; the longest time that a worker stood still: {s_longest.Seconds:0.0} s ({s_longest.Name}); the sampler stopped a thread for {heldMost / 1e3:0} us at most, {rescued} resumed by the watcher" : ""));
        // A look at what is in the native heaps, after the verdict. The walk and the end of a process that stands still
        // are native code (native/heap_walk.c says why): the exit code 3 means that the process was ended.
        if (!OperatingSystem.IsWindows()) return 0;
        Console.WriteLine("blocks: walking the native heaps; if nothing follows, the process stood still and was ended with the exit code 3");
        Console.Out.Flush();
        if (dpp_end_after(120_000, 3) == 0) { Console.WriteLine("blocks: not walked, the thread that ends the process did not start"); return 0; }
        Console.WriteLine($"at the end: {Blocks()}");
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine($"after two full GCs with their finalizers: {Memory()}");
        Console.WriteLine($"after two full GCs with their finalizers: {Blocks()}");
        return 0;

        void Print()
        {
            double micros = 1e6 / Stopwatch.Frequency;
            Console.WriteLine($"{recordings} recordings: {totals.Samples} samples in {totals.Ticks} ticks, lost {totals.Lost}, woken {totals.Woken}, failed {totals.Failed}, rescued {totals.Rescued}, " +
                $"stopped for {totals.HeldTotal * micros / Math.Max(1, totals.Samples):0.0} us on average, {totals.HeldMax * micros:0} us at most, after a wait of {totals.WaitTotal * micros / Math.Max(1, totals.Samples):0.0} us, {totals.WaitMax * micros:0} at most; " +
                $"loop {totals.Busy * micros / Math.Max(1, totals.Ticks):0} us a tick; {100.0 * incomplete / Math.Max(1, walked):0.00} % of the stacks not to the root; {GC.CollectionCount(0)} GCs");
            if (recordings % 16 == 0) Console.WriteLine($"{recordings} recordings: {Memory()}");
        }

        // Does memory grow, and whose is it: the GC's, or native memory?
        [DllImport("kernel32")] static extern uint GetProcessHeaps(uint count, nint* heaps);
        [DllImport("kernel32")] static extern int HeapSummary(nint heap, uint flags, HeapSummaryData* summary);

        // What the private memory is, by the kind of its pages: code that was made at run time, the stacks and heaps
        // (the GC's among them), the changed pages of images, and what is mapped.
        static string Regions()
        {
            if (!OperatingSystem.IsWindows()) return "";
            double code = 0, data = 0, image = 0, mapped = 0, reserved = 0;
            int codeRegions = 0, dataRegions = 0;
            var now32 = new HashSet<ulong>();
            MemoryInformation info;
            for (ulong at = 0x10000; WindowsInterop.VirtualQuery((void*)at, &info, (nuint)sizeof(MemoryInformation)) != 0; at = info.Base + info.Size)
            {
                if (info.State == 0x2000 && info.Type == 0x20000) reserved += info.Size;
                if (info.State != 0x1000) continue;
                var executable = (info.Protect & 0xF0) != 0;
                // Where code is: the runtime keeps a table by address for it, with a node of 2048 bytes for every
                // 32 MB, 8 GB and 2 TB of addresses that ever held code, and never frees one.
                if (executable && info.Type != 0x1000000)
                    for (var a = info.Base; a < info.Base + info.Size; a += 1 << 17) { now32.Add(a >> 25); s_code32.Add(a >> 25); s_code8.Add(a >> 33); s_code2.Add(a >> 41); }
                if (info.Type == 0x20000 && executable) { code += info.Size; codeRegions++; }
                else if (info.Type == 0x20000) { data += info.Size; dataRegions++; }
                else if (info.Type == 0x1000000) { if ((info.Protect & 0xCC) == 0x04 || (info.Protect & 0xCC) == 0x40) image += info.Size; }
                else mapped += info.Size;
            }
            // The native heaps of the process: what is allocated in them, and what they have committed for it.
            var heaps = "";
            try
            {
                var handles = stackalloc nint[256];
                var count = (int)Math.Min(GetProcessHeaps(256, handles), 256);
                nuint allocated = 0, committed = 0, most = 0;
                for (var i = 0; i < count; i++)
                {
                    var summary = new HeapSummaryData { Size = (uint)sizeof(HeapSummaryData) };
                    if (HeapSummary(handles[i], 0, &summary) == 0) continue;
                    allocated += summary.Allocated;
                    committed += summary.Committed;
                    most = Math.Max(most, summary.Committed);
                }
                heaps = $"; {count} native heaps: allocated {allocated / 1048576.0:0.0} MB, committed {committed / 1048576.0:0.0} MB (the largest {most / 1048576.0:0.0})";
            }
            catch (EntryPointNotFoundException) { }
            double mb = 1024 * 1024;
            heaps += $"; code outside of images is in {now32.Count} areas of 32 MB now, seen so far in {s_code32.Count} of 32 MB, {s_code8.Count} of 8 GB, {s_code2.Count} of 2 TB";
            return heaps.TrimStart(';', ' ') + (heaps.Length > 0 ? "; " : "") + $"pages: private code {code / mb:0.0} MB in {codeRegions}, private data {data / mb:0.0} MB in {dataRegions}, images written to {image / mb:0.0} MB, mapped {mapped / mb:0.0} MB, private reserved {reserved / mb:0} MB; " +
                $"{System.Runtime.JitInfo.GetCompiledMethodCount()} methods compiled, {System.Runtime.JitInfo.GetCompiledILBytes() / 1024} KB of IL, {AppDomain.CurrentDomain.GetAssemblies().Length} assemblies, {Process.GetCurrentProcess().Threads.Count} threads";
        }

        // Where the private memory is, by the allocation that it is in: the reservations of the GC (some hundred GB,
        // of which it commits what it uses), the stacks of the threads (an allocation with a guard page), and the rest
        // (the native heaps, and what the runtime and others allocate directly). Of the rest, those that grew most
        // since the first line.
        static string Places()
        {
            if (!OperatingSystem.IsWindows()) return "";
            var all = new Dictionary<ulong, (double Committed, double Size, bool Guard)>();
            MemoryInformation info;
            for (ulong at = 0x10000; WindowsInterop.VirtualQuery((void*)at, &info, (nuint)sizeof(MemoryInformation)) != 0; at = info.Base + info.Size)
            {
                if (info.State == 0x10000 || info.Type != 0x20000) continue;
                all.TryGetValue(info.AllocationBase, out var a);
                all[info.AllocationBase] = (a.Committed + (info.State == 0x1000 ? info.Size : 0), a.Size + info.Size, a.Guard || (info.State == 0x1000 && (info.Protect & 0x100) != 0));
            }
            var heaps = new HashSet<ulong>();
            var handles = stackalloc nint[256];
            for (int i = 0, count = (int)Math.Min(GetProcessHeaps(256, handles), 256); i < count; i++) heaps.Add((ulong)handles[i]);
            const double Mb = 1024 * 1024, Large = 1024 * Mb;
            var gc = all.Where(a => a.Value.Size >= Large).ToList();
            var stacks = all.Where(a => a.Value.Size < Large && a.Value.Guard).ToList();
            var rest = all.Where(a => a.Value.Size < Large && !a.Value.Guard).ToDictionary(a => a.Key, a => a.Value);
            var first = s_first ??= rest.ToDictionary(a => a.Key, a => a.Value.Committed);
            var added = rest.Where(a => !first.ContainsKey(a.Key)).ToList();
            var grown = rest.Select(a => (a.Key, a.Value, Before: first.GetValueOrDefault(a.Key))).OrderByDescending(a => a.Value.Committed - a.Before).Take(6)
                .Select(a => $"{a.Key:x}{(heaps.Contains(a.Key) ? " (a heap)" : "")} of {a.Value.Size / Mb:0.0} MB: {a.Before / Mb:0.0} to {a.Value.Committed / Mb:0.0}");
            var gone = first.Where(a => !rest.ContainsKey(a.Key)).Sum(a => a.Value);
            var methods = (long)System.Runtime.JitInfo.GetCompiledMethodCount();
            var now = Environment.TickCount64;
            var rate = s_methodsAt == 0 ? 0 : (methods - s_methods) * 1000.0 / Math.Max(1, now - s_methodsAt);
            (s_methods, s_methodsAt) = (methods, now);
            return $"places: {gc.Count} reservations of 1 GB or more (the GC's) with {gc.Sum(a => a.Value.Committed) / Mb:0.0} MB committed ({string.Join(", ", gc.Select(a => $"{a.Value.Size / Large:0} GB: {a.Value.Committed / Mb:0.0}"))}); " +
                $"{stacks.Count} stacks with {stacks.Sum(a => a.Value.Committed) / Mb:0.0} MB committed; {rest.Count} other allocations with {rest.Sum(a => a.Value.Committed) / Mb:0.0} MB committed, " +
                $"{added.Count} of them new since the first line with {added.Sum(a => a.Value.Committed) / Mb:0.0} MB (the largest {(added.Count > 0 ? added.Max(a => a.Value.Committed) : 0) / Mb:0.0}), and {gone / Mb:0.0} MB of the first line's are gone; " +
                $"grown most: {string.Join("; ", grown)}; {rate:0} methods compiled a second since the last line; " +
                $"{GC.GetGCMemoryInfo().FinalizationPendingCount} objects wait for their finalizer; threads that are suspended: {Suspended()}";
        }

        [DllImport("dpp_heap_walk")] static extern uint dpp_heap_walk(uint* sizes, ulong* addresses, uint capacity);
        [DllImport("dpp_heap_walk")] static extern int dpp_end_after(uint milliseconds, uint code);

        // What is allocated in the native heaps, by the size of the blocks, and against the first time this was asked:
        // blocks that are never freed show as a size whose count goes up. Some bytes of one such block say what it is.
        static string Blocks()
        {
            if (!OperatingSystem.IsWindows()) return "";
            const int Most = 8_000_000;
            var seen = new uint[Most];
            var at = new ulong[Most];
            int blocks;
            fixed (uint* sizesTo = seen)
            fixed (ulong* atTo = at)
                blocks = (int)Math.Min(dpp_heap_walk(sizesTo, atTo, Most), Most);
            var sizes = new Dictionary<uint, (long Count, ulong Example)>();
            for (var i = 0; i < blocks; i++)
            {
                ref var size = ref CollectionsMarshal.GetValueRefOrAddDefault(sizes, seen[i], out _);
                size = (size.Count + 1, at[i]);
            }
            // The first time: against nothing, so the sizes that hold the most are listed.
            var first = s_blocks ?? [];
            s_blocks ??= sizes.ToDictionary(x => x.Key, x => x.Value.Count);
            var grown = sizes.Select(x => (Size: x.Key, x.Value.Count, More: x.Value.Count - first.GetValueOrDefault(x.Key), x.Value.Example))
                .OrderByDescending(x => x.More * x.Size).Take(10).ToList();
            var text = new System.Text.StringBuilder($"blocks in use: {blocks}, {sizes.Sum(x => x.Key * (double)x.Value.Count) / 1048576:0.0} MB; grown most since the first time (size: count now, more than then, MB more): ");
            foreach (var g in grown) text.Append($"{g.Size}: {g.Count}, +{g.More}, {g.More * (double)g.Size / 1048576:0.00}; ");
            // What the blocks of the three sizes that grew most hold: of 10 blocks each, the 8 byte words that are not 0,
            // as offset=value, and for a value that points into a module, its name and the offset there (a table of
            // functions tells whose the block is). A block may be freed by now: it is read as memory that may be gone.
            using var process = Process.GetCurrentProcess();
            var modules = new List<(ulong From, ulong To, string Name)>();
            foreach (ProcessModule m in process.Modules) modules.Add(((ulong)m.BaseAddress, (ulong)m.BaseAddress + (ulong)m.ModuleMemorySize, m.ModuleName));
            if (AllocationTrace.Size != 0)
            {
                // Who allocated the blocks of the traced size that are still there, by the callers they share.
                var stacks = new Dictionary<string, int>();
                var unknown = 0;
                for (var i = 0; i < blocks; i++)
                {
                    if (seen[i] != AllocationTrace.Size) continue;
                    if (AllocationTrace.Callers(at[i]) is not { } callers) { unknown++; continue; }
                    var stack = string.Join(" < ", callers.Select(c => modules.FirstOrDefault(m => c >= m.From && c < m.To) is { Name: { } name } m ? $"{name}+{c - m.From:x}" : $"{c:x}"));
                    stacks[stack] = stacks.GetValueOrDefault(stack) + 1;
                }
                text.Append($"\n  blocks of {AllocationTrace.Size} by who allocated them ({unknown} are not in the table):");
                foreach (var (stack, count) in stacks.OrderByDescending(x => x.Value).Take(12)) text.Append($"\n  {count} from {stack}");
            }
            foreach (var g in grown.Take(3))
            {
                var shown = 0;
                for (var i = blocks - 1; i >= 0 && shown < 10; i--)
                {
                    if (seen[i] != g.Size) continue;
                    var words = new ulong[Math.Min(g.Size, 4096u) / 8];
                    if (words.Length == 0) break;
                    fixed (ulong* to = words)
                        if (ReadProcessMemory(GetCurrentProcess(), (void*)at[i], to, (nuint)(words.Length * 8), out _) == 0) continue;
                    shown++;
                    text.Append($"\n  a block of {g.Size} at {at[i]:x}:");
                    var listed = 0;
                    for (var w = 0; w < words.Length && listed < 48; w++)
                    {
                        if (words[w] == 0) continue;
                        listed++;
                        var module = modules.FirstOrDefault(m => words[w] >= m.From && words[w] < m.To);
                        text.Append(module.Name is null ? $" {w * 8}={words[w]:x}" : $" {w * 8}={module.Name}+{words[w] - module.From:x}");
                    }
                    text.Append($" ({words.Count(x => x != 0)} of {words.Length} words are not 0)");
                }
            }
            return text.ToString();
        }

        // A thread that someone suspended and did not resume waits with this reason, for as long as it lasts.
        static string Suspended()
        {
            using var process = Process.GetCurrentProcess();
            var ids = new List<int>();
            foreach (ProcessThread t in process.Threads)
            {
                try { if (t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended) ids.Add(t.Id); } catch (InvalidOperationException) { }
                t.Dispose();
            }
            return ids.Count == 0 ? "none" : string.Join(" ", ids);
        }

        static string Memory()
        {
            using var process = Process.GetCurrentProcess();
            var gc = GC.GetGCMemoryInfo();
            double mb = 1024 * 1024;
            return $"memory after {Environment.TickCount64 / 1000 % 100000} s: private {process.PrivateMemorySize64 / mb:0.0} MB, of the GC {gc.TotalCommittedBytes / mb:0.0} MB (in use {GC.GetTotalMemory(false) / mb:0.0}), other {(process.PrivateMemorySize64 - gc.TotalCommittedBytes) / mb:0.0} MB, handles {process.HandleCount}; {Regions()}; {Places()}";
        }
    }

    private static Dictionary<uint, long>? s_blocks;
    private static long s_snapshots;

    [DllImport("kernel32")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32")] private static extern int Thread32First(nint snapshot, uint* entry);
    [DllImport("kernel32")] private static extern int Thread32Next(nint snapshot, uint* entry);
    [DllImport("kernel32")] private static extern int CloseHandle(nint handle);
    [DllImport("ntdll")] private static extern int NtGetNextThread(nint process, nint thread, uint access, uint attributes, uint flags, out nint next);

    private static long s_tableBytes, s_late;

    /// <summary>Ordinary code of the class library, none of which makes code at run time (no compiled Regex, no serializer, no expression tree).</summary>
    private static long Late(int i)
    {
        long sum = 0;
        var words = Enumerable.Range(i, 50).Select(x => (x * 2654435761u).ToString("x8", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        sum += words.OrderByDescending(w => w, StringComparer.Ordinal).GroupBy(w => w[0]).Select(g => g.Count()).Where(c => c > 1).Sum();
        sum += new System.Text.RegularExpressions.Regex(@"([0-9]+)[a-f]{2,}(?<tail>\d*)$").Matches(string.Join(' ', words)).Count;
        sum += (long)(System.Numerics.BigInteger.ModPow(i + 12345, 65537, System.Numerics.BigInteger.Pow(2, 127) - 1) % 1000);
        var xml = new System.Xml.Linq.XElement("r", words.Take(10).Select(w => new System.Xml.Linq.XElement("w", new System.Xml.Linq.XAttribute("v", w))));
        sum += System.Xml.Linq.XElement.Parse(xml.ToString()).Descendants("w").Count();
        sum += new Uri($"https://example.com:8443/a/{i}/b?x={words[0]}#f").Segments.Length + System.Net.IPAddress.Parse($"10.{i % 250}.2.3").GetAddressBytes()[1];
        sum += DateTime.Parse("2026-12-25T10:20:30Z", System.Globalization.CultureInfo.InvariantCulture).AddDays(i).ToString("R", System.Globalization.CultureInfo.GetCultureInfo("fr-FR")).Length;
        sum += (long)(decimal.Round(1234.5678m * i / 7m, 3) % 10) + string.Format(System.Globalization.CultureInfo.GetCultureInfo("de-DE"), "{0:N2} {1:P1} {2:E3}", i * 1.5, 0.123, 1e9).Length;
        using (var buffer = new MemoryStream())
        {
            using (var deflate = new System.IO.Compression.DeflateStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) deflate.Write(System.Text.Encoding.UTF8.GetBytes(string.Concat(words)));
            sum += buffer.Length;
        }
        var set = System.Collections.Immutable.ImmutableSortedDictionary.CreateRange(words.Distinct().Select((w, n) => KeyValuePair.Create(w, n)));
        sum += set.Remove(words[0]).Count + new System.Collections.Concurrent.ConcurrentDictionary<string, int>(set).Count + string.Join(',', new SortedSet<string>(words).Reverse()).Normalize(System.Text.NormalizationForm.FormKD).Length;
        return sum;
    }

    /// <summary>An array of the size of the table of functions (the exception directory) of every module of the process.</summary>
    private static List<byte[]> Tables()
    {
        // The sizes are read once (the list of the modules can fail while modules come and go, and is work of its own).
        if (s_tableSizes is null)
        {
            var sizes = new List<int>();
            try
            {
                using var process = Process.GetCurrentProcess();
                foreach (ProcessModule module in process.Modules)
                {
                    var from = (byte*)module.BaseAddress;
                    var pe = from + *(int*)(from + 0x3C);
                    var bytes = *(ushort*)(pe + 24) == 0x20B ? *(uint*)(pe + 24 + 112 + 3 * 8 + 4) : 0;
                    if (bytes is > 0 and < 64 << 20) sizes.Add((int)bytes);
                }
            }
            catch (System.ComponentModel.Win32Exception) { return []; } // the next stretch tries again
            s_tableSizes = sizes;
            s_tableBytes = sizes.Sum(x => (long)x);
        }
        return s_tableSizes.Select(size => new byte[size]).ToList();
    }
    private static List<int>? s_tableSizes;

    /// <summary>Another way to list the threads: the snapshot of the tool help functions, which holds the threads of every process.</summary>
    private static int Toolhelp()
    {
        var snapshot = CreateToolhelp32Snapshot(4, 0); // TH32CS_SNAPTHREAD
        if (snapshot == -1) return 0;
        var entry = stackalloc uint[7]; // THREADENTRY32: size, usage, thread id, process id, ...
        entry[0] = 28;
        var threads = 0;
        for (var more = Thread32First(snapshot, entry); more != 0; more = Thread32Next(snapshot, entry)) if (entry[3] == (uint)Environment.ProcessId) threads++;
        CloseHandle(snapshot);
        return threads;
    }

    /// <summary>Another way to list the threads: NtGetNextThread of ntdll.dll, from one thread of this process to the next (not documented by Microsoft).</summary>
    private static int Next()
    {
        var threads = 0;
        nint thread = 0;
        while (NtGetNextThread(WindowsInterop.GetCurrentProcess(), thread, 0x0800, 0, 0, out var next) >= 0) // THREAD_QUERY_LIMITED_INFORMATION
        {
            if (thread != 0) CloseHandle(thread);
            thread = next;
            threads++;
        }
        if (thread != 0) CloseHandle(thread);
        return threads;
    }

    /// <summary>What the sampler does to list the threads: a snapshot of this process, walked and freed. Returns the threads seen.</summary>
    private static int Snapshot()
    {
        using var process = Process.GetCurrentProcess();
        if (WindowsInterop.PssCaptureSnapshot(process.Handle, WindowsInterop.PssCaptureThreads, 0, out var snapshot) != 0) return 0;
        var threads = 0;
        if (WindowsInterop.PssWalkMarkerCreate(0, out var marker) == 0)
        {
            var entry = stackalloc byte[WindowsInterop.PssThreadEntrySize];
            while (WindowsInterop.PssWalkSnapshot(snapshot, WindowsInterop.PssWalkThreads, marker, entry, WindowsInterop.PssThreadEntrySize) == 0) threads++;
            WindowsInterop.PssWalkMarkerFree(marker);
        }
        WindowsInterop.PssFreeSnapshot(WindowsInterop.GetCurrentProcess(), snapshot);
        return threads;
    }
    private static readonly HashSet<ulong> s_code32 = [], s_code8 = [], s_code2 = [];
    [DllImport("kernel32")] private static extern int ReadProcessMemory(nint process, void* address, void* buffer, nuint size, out nuint read);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    private static Dictionary<ulong, double>? s_first;
    private static long s_methods, s_methodsAt;

    private static Dictionary<string, double> Measure(List<Worker> workers, int milliseconds)
    {
        var before = workers.Select(w => Interlocked.Read(ref w.Steps)).ToArray();
        var clock = Stopwatch.StartNew();
        Thread.Sleep(milliseconds);
        return workers.Select((w, i) => (w.Name, Rate: (Interlocked.Read(ref w.Steps) - before[i]) / clock.Elapsed.TotalSeconds)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Sum(x => x.Rate));
    }

    // Locks are not fair: with 220 threads on the 3 or 4 virtual cores of a Mac runner, a thread can wait for its turn for
    // more than 10 s, also without a sampler.
    private static readonly int s_patience = OperatingSystem.IsMacOS() ? 40 : 10;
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
            // Not one step in 10 s (40 s on a Mac, see s_patience), and in 30 times what a step of this worker takes on this
            // machine: with 50 times as many threads as cores, a worker that starts threads took 16 s for a step on a
            // runner, with or without a sampler.
            else if (Stopwatch.GetElapsedTime(w.LastChange).TotalSeconds is var still)
            {
                if (still > s_longest.Seconds) s_longest = (still, w.Name);
                if (frozen == "" && still > s_patience &&
                    still > 30 * Stopwatch.GetElapsedTime(s_firstCheck, now).TotalSeconds / Math.Max(1, steps)) frozen = w.Name;
            }
        }
        if (s_firstCheck == 0) s_firstCheck = now;
        var gap = s_lastCheck == 0 ? 0 : Stopwatch.GetElapsedTime(s_lastCheck, now).TotalSeconds;
        if (frozen != "" || gap > 10) Console.WriteLine($"DIAGNOSE: {gap:0.0} s since the last check, {moved} of {workers.Count} workers have moved since then; frozen: '{frozen}'");
        s_lastCheck = now;
        return frozen;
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

    private static readonly string[] s_macLibraries = ["/usr/lib/libz.dylib", "/usr/lib/libsqlite3.dylib", "/usr/lib/libbz2.dylib", "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics"];

    private static void Library()
    {
        if (OperatingSystem.IsMacOS()) { NativeLibrary.Free(NativeLibrary.Load(s_macLibraries[Random.Shared.Next(s_macLibraries.Length)])); return; }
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
    private static readonly string[] s_ways = OperatingSystem.IsMacOS() ? ["_exit", "exec", "Exit", "return", "FailFast", "Kill"]
        : ["ExitProcess", "Exit", "return", "FailFast", "TerminateProcess"];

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
                        if (!ready || (way is "ExitProcess" or "_exit" or "Exit" or "return" ? child.ExitCode != 7 : way == "exec" ? child.ExitCode != 1 : child.ExitCode is 0 or 7)) Interlocked.Increment(ref wrong);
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
        ISampleSource source = OperatingSystem.IsMacOS() ? new MacCpuSource(1_000_000) : new WindowsCpuSource(1_000_000);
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
            case "_exit": _exit(7); break;
            case "exec": Execute("/usr/bin/false"); break;
            case "Exit": Environment.Exit(7); break;
            case "FailFast": Environment.FailFast("test"); break;
            case "TerminateProcess" or "Kill": Process.GetCurrentProcess().Kill(); break;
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

    [LibraryImport("kernel32")] private static partial void ExitProcess(uint code);
    [LibraryImport("libSystem")] private static partial void _exit(int code);
    [LibraryImport("libSystem")] private static unsafe partial int execve(nint path, nint* arguments, nint* environment);
}

/// <summary>
/// Two threads wait and then work for 1.5 ms, again and again. Every look of the sampler that finds one of them at work
/// is counted by the time since that thread woke. Looks at moments that have nothing to do with the app give the same
/// number for every part of the work; a sampler in step with the waits of the app does not.
/// "sleep": the wait is a timer (Thread.Sleep). "event": another thread wakes them, at moments of its own.
/// "idle": they wait for a second, so the app does next to nothing: what does the sampler cost then?
/// "busy" as a fourth argument: every core has a thread that never waits.
/// </summary>
static unsafe class Phase
{
    private const int History = 256, WorkMicros = 1500, BinMicros = 50;
    private sealed class Worker { public uint Tid; public readonly long[] Starts = new long[History]; public long Count; }

    public static int Run(int seconds, string wait, bool busy)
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
                if (wait == "sleep") Thread.Sleep(5); else if (wait == "idle") Thread.Sleep(1000); else signal.Wait();
                var start = Stopwatch.GetTimestamp();
                Volatile.Write(ref w.Starts[w.Count % History], start);
                Volatile.Write(ref w.Count, w.Count + 1);
                while (Stopwatch.GetTimestamp() - start < work) { }
            }
        }) { IsBackground = true }).ToList();
        if (wait == "event")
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
        if (busy)
            for (var i = 0; i < Environment.ProcessorCount; i++) threads.Add(new Thread(() => { while (!Volatile.Read(ref stop)) { } }) { IsBackground = true });
        foreach (var t in threads) t.Start();
        Thread.Sleep(500);

        var bins = new long[WorkMicros / BinMicros];
        long outside = 0;
        void Look(NativeRecord* record)
        {
            foreach (var w in workers)
            {
                if (w.Tid != record->Tid) continue;
                long best = 0;
                for (var i = 0; i < History; i++)
                    if (Volatile.Read(ref w.Starts[i]) is var start && start <= record->Time && start > best) best = start;
                var micros = (record->Time - best) * 1_000_000 / Stopwatch.Frequency;
                if (best != 0 && micros < WorkMicros) bins[micros / BinMicros]++; else outside++;
            }
        }
        NativeSampler statistics;
        string? note;
        var cpu = Environment.CpuUsage.TotalTime;
        using (var source = new WindowsCpuSource(1_000_000) { RecordHook = Look })
        {
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(seconds * 1000);
            source.CloseWindow(Stopwatch.GetTimestamp());
            note = source.Stop().Notes.Find(n => n.Kind == DotNetPprof.QualityIssueKind.StartsAtClockTicks)?.Message;
            statistics = source.Statistics;
        }
        cpu = Environment.CpuUsage.TotalTime - cpu;
        Volatile.Write(ref stop, true);
        var bursts = workers.Sum(w => Volatile.Read(ref w.Count));
        // The first 100 us are not counted: a thread is seen only some ten microseconds after it has started.
        var mean = bins.Skip(2).Average();
        Console.WriteLine($"{wait}{(busy ? ", every core busy" : "")}: {statistics.Ticks} looks, {statistics.Samples} samples, " +
            $"{statistics.Woken} left out as just woken, {bursts} times at work, {outside} samples outside the work; the process used {cpu.TotalMilliseconds:0} ms of CPU time in {seconds} s");
        Console.WriteLine("microseconds since the thread woke: looks that saw it there, and against the mean (1.00 everywhere: no bias)");
        for (var i = 0; i < bins.Length; i++)
            Console.WriteLine($"  {i * BinMicros,5} {bins[i],7} {bins[i] / mean,6:0.00}  {new string('#', (int)Math.Round(20 * bins[i] / mean))}");
        double Part(int from, int to) => bins.Skip(from / BinMicros).Take((to - from) / BinMicros).Sum() / (double)((to - from) / BinMicros) / mean;
        Console.WriteLine($"by parts: 100 to 500 us {Part(100, 500):0.00}, 500 to 1000 us {Part(500, 1000):0.00}, 1000 to 1500 us {Part(1000, 1500):0.00}");
        Console.WriteLine($"note: {(note is null ? "none" : note[..note.IndexOf('(')])}");
        return 0;
    }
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

struct HeapSummaryData { public uint Size; public nuint Allocated, Committed, Reserved, MaxReserve; }

