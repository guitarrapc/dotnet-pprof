using System.Diagnostics;
using System.Runtime.CompilerServices;
using DotNetPprof;

// A workload whose time split is known, to check what the profiles say against what the kernel measured.
// Each thread records its own CPU time (/proc/thread-self/stat: utime + stime, the kernel's accounting)
// and its elapsed time; the profiles are written next to it, and expected.txt has the reference numbers.
//
//   ProfileCheck <out-dir> [--runtime-cpu] [--cpu-only] [--no-block]   (block needs kernel.perf_event_paranoid 1 or lower)
//   ProfileCheck <out-dir> --event <perf event> [--period N]          (the event profile against a counting perf event: EventCheck.cs)
var dir = args.Length > 0 ? args[0] : "out";
Directory.CreateDirectory(dir);
if (args.Contains("--event"))
{
    EventCheck.Run(dir, args);
    return;
}
var runtimeCpu = args.Contains("--runtime-cpu");
var cpuOnly = args.Contains("--cpu-only");

var results = new List<string>();
using (Pprof.Start(new()
{
    Cpu = Path.Combine(dir, "cpu.pb.gz"),
    Wall = cpuOnly ? null : Path.Combine(dir, "wall.pb.gz"),
    Block = cpuOnly || args.Contains("--no-block") ? null : Path.Combine(dir, "block.pb.gz"),
    CpuSampler = runtimeCpu ? CpuSampler.Runtime : CpuSampler.Auto,
}))
{
    var gate = new Lock();
    using var holding = new ManualResetEventSlim();
    var threads = new (string Name, Action Body)[]
    {
        ("spin1000", () => Check.Spin1000()),
        ("spin500", () => Check.Spin500()),
        ("sleep1000", () => Check.Sleep1000()),
        // System calls: about half of its CPU time is in the kernel, which the cpu profile counts too.
        ("syscalls", () => Check.Syscalls()),
        // holder takes the lock and spins in it for 600 ms; waiter blocks on it for those 600 ms.
        ("holder", () => Check.HoldLock(gate, holding)),
        ("waiter", () => { holding.Wait(); Check.WaitLock(gate); }),
    };
    var list = threads.Select(t => new Thread(() =>
    {
        var (user0, system0) = ThreadCpu.Milliseconds();
        var sw = Stopwatch.StartNew();
        t.Body();
        var (user1, system1) = ThreadCpu.Milliseconds();
        lock (results) results.Add($"{t.Name} user_ms={user1 - user0} system_ms={system1 - system0} cpu_ms={user1 - user0 + system1 - system0} elapsed_ms={sw.ElapsedMilliseconds}");
    }) { Name = t.Name }).ToList();
    Thread.Sleep(100); // let the profiler settle before the threads start
    list.ForEach(t => t.Start());
    list.ForEach(t => t.Join());
}
File.WriteAllLines(Path.Combine(dir, "expected.txt"), results.Order());
foreach (var r in results.Order()) Console.WriteLine(r);

static class Check
{
    [MethodImpl(MethodImplOptions.NoInlining)] public static long Spin1000() => Spin(1000);
    [MethodImpl(MethodImplOptions.NoInlining)] public static long Spin500() => Spin(500);
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Sleep1000() => Thread.Sleep(1000);

    // One-byte writes to /dev/null for a second, each a system call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Syscalls()
    {
        using var devNull = new FileStream("/dev/null", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
        var end = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        var one = new byte[1];
        while (Stopwatch.GetTimestamp() < end)
            for (var i = 0; i < 1000; i++) devNull.Write(one);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long HoldLock(Lock gate, ManualResetEventSlim holding)
    {
        lock (gate)
        {
            holding.Set();
            return Spin(600);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WaitLock(Lock gate)
    {
        lock (gate) { }
    }

    // Pure computation; the clock is read only every 100k iterations.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Spin(int milliseconds)
    {
        var end = Stopwatch.GetTimestamp() + milliseconds * Stopwatch.Frequency / 1000;
        long x = 1;
        while (true)
        {
            for (var i = 0; i < 100_000; i++) x = x * 6364136223846793005 + 1442695040888963407;
            if (Stopwatch.GetTimestamp() >= end) return x;
        }
    }
}

static class ThreadCpu
{
    // utime and stime of the calling thread, in clock ticks (USER_HZ = 100 on Linux): 10 ms resolution.
    public static (long User, long System) Milliseconds()
    {
        if (!OperatingSystem.IsLinux()) return (0, 0);
        var stat = File.ReadAllText("/proc/thread-self/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return (long.Parse(fields[11]) * 10, long.Parse(fields[12]) * 10); // fields 14 and 15 of stat
    }
}
