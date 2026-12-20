using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof;

/// <summary>
/// The event profile against the kernel's own count: each thread counts the same event for itself with a counting
/// perf event (no sampling, read at the end), and page faults also with getrusage. The profile's value for the
/// thread should match.
///
///   ProfileCheck &lt;out-dir&gt; --event &lt;name&gt; [--period N]
/// </summary>
static unsafe class EventCheck
{
    public static void Run(string dir, string[] args)
    {
        var name = args[Array.IndexOf(args, "--event") + 1];
        var period = args.Contains("--period") ? long.Parse(args[Array.IndexOf(args, "--period") + 1]) : 0;
        var results = new List<string>();
        var faults = name.Contains("fault", StringComparison.Ordinal);
        var work = faults
            ? new (string Name, Action Body)[] { ("faults", () => Workload.TouchPages(256 << 20)) }
            : name.Contains("branch", StringComparison.Ordinal)
                ? [("branchy", () => Workload.Branchy(200_000_000)), ("spin", () => Workload.Spin(500))]
                : [("chase", () => Workload.Chase(64 << 20, 30_000_000)), ("spin", () => Workload.Spin(500))];
        // The whole thread is compared (a sample whose stack the frame-pointer walk cannot follow still counts), so
        // its code is compiled before the profile: JIT compilation in the threads adds events too. A first round with
        // empty bodies goes through the same code.
        Workload.TouchPages(16 * 4096);
        Workload.Chase(16, 16);
        Workload.Branchy(16);
        Workload.Spin(0);
        RunThreads(name, work.Select(w => (w.Name, (Action)(() => { }))).ToArray(), []);
        var path = Path.Combine(dir, "event.pb.gz");
        using (Pprof.Start(new() { Event = new EventProfile { Name = name, Path = path, Period = period } }))
        {
            Thread.Sleep(100);
            RunThreads(name, work, results);
        }
        File.WriteAllLines(Path.Combine(dir, "expected.txt"), results.Order());
        foreach (var r in results.Order()) Console.WriteLine(r);
    }

    // Each thread counts the event for itself from its first instruction of managed code to its last.
    private static void RunThreads(string name, (string Name, Action Body)[] work, List<string> results)
    {
        var threads = work.Select(w => new Thread(state => CountedThread(name, ((string, Action))state!, results)) { Name = w.Name }).ToList();
        for (var i = 0; i < threads.Count; i++) threads[i].Start(work[i]);
        threads.ForEach(t => t.Join());
    }

    private static void CountedThread(string name, (string Name, Action Body) w, List<string> results)
    {
        var counter = new Counter(name);
        var faults0 = MinorFaults();
        counter.Reset();
        w.Body();
        var count = counter.Read();
        var faults1 = MinorFaults();
        counter.Dispose();
        lock (results) results.Add($"{w.Name} count={count} kernel={(counter.Kernel ? 1 : 0)} minflt={faults1 - faults0}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RUsage
    {
        public long UtimeSec, UtimeUsec, StimeSec, StimeUsec, MaxRss, IxRss, IdRss, IsRss, MinFlt, MajFlt;
        public long NSwap, InBlock, OuBlock, MsgSnd, MsgRcv, NSignals, NvCsw, NivCsw;
    }

    [DllImport("libc", SetLastError = true)] private static extern int getrusage(int who, RUsage* usage);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, void* attr, int pid, int cpu, int group, ulong flags);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, void* buffer, nint count);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, ulong request, ulong arg);
    [DllImport("libc")] private static extern int close(int fd);

    private static long MinorFaults()
    {
        RUsage u;
        return getrusage(1, &u) == 0 ? u.MinFlt : -1; // RUSAGE_THREAD
    }

    /// <summary>A counting perf event of the calling thread (one per PMU on a hybrid CPU), user space and, where allowed, the kernel.</summary>
    private sealed class Counter : IDisposable
    {
        private readonly List<int> _fds = [];
        public bool Kernel { get; private set; } = true;

        public Counter(string name)
        {
            var (type, config) = Decode(name);
            var pmus = type is 0 or 3 or 4 ? HybridTypes() : null;
            foreach (var pmu in pmus ?? [uint.MaxValue])
            {
                var t = type == 4 && pmu != uint.MaxValue ? pmu : type;
                var c = type is 0 or 3 && pmu != uint.MaxValue ? config | (ulong)pmu << 32 : config;
                var fd = Open(t, c);
                if (fd < 0) throw new InvalidOperationException($"counting {name} failed (errno {Marshal.GetLastPInvokeError()})");
                _fds.Add(fd);
            }
        }

        private int Open(uint type, ulong config)
        {
            var attr = stackalloc byte[112];
            new Span<byte>(attr, 112).Clear();
            *(uint*)attr = type;
            *(uint*)(attr + 4) = 112;
            *(ulong*)(attr + 8) = config;
            *(ulong*)(attr + 40) = (1UL << 6) | (Kernel ? 0 : 1UL << 5); // exclude_hv, exclude_kernel
            var nr = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 241 : 298;
            var fd = (int)syscall(nr, attr, 0, -1, -1, 8);
            if (fd < 0 && Kernel && Marshal.GetLastPInvokeError() is 1 or 13)
            {
                Kernel = false;
                return Open(type, config);
            }
            return fd;
        }

        public void Reset()
        {
            foreach (var fd in _fds) ioctl(fd, 0x2403, 0); // PERF_EVENT_IOC_RESET
        }

        public long Read()
        {
            long total = 0;
            foreach (var fd in _fds)
            {
                long value;
                if (read(fd, &value, 8) == 8) total += value;
            }
            return total;
        }

        public void Dispose() => _fds.ForEach(fd => close(fd));
    }

    private static (uint Type, ulong Config) Decode(string name) => name switch
    {
        "cycles" => (0, 0), "instructions" => (0, 1), "cache-references" => (0, 2), "cache-misses" => (0, 3),
        "branch-instructions" => (0, 4), "branch-misses" => (0, 5), "ref-cycles" => (0, 9),
        "page-faults" => (1, 2), "minor-faults" => (1, 5),
        "L1-dcache-loads" => (3, 0), "L1-dcache-load-misses" => (3, 0 | 1 << 16),
        "LLC-loads" => (3, 2), "LLC-load-misses" => (3, 2 | 1 << 16),
        "dTLB-loads" => (3, 3), "dTLB-load-misses" => (3, 3 | 1 << 16),
        _ when name.StartsWith('r') => (4, Convert.ToUInt64(name[1..], 16)),
        _ => throw new ArgumentException($"EventCheck does not know {name}"),
    };

    private static List<uint>? HybridTypes()
    {
        const string devices = "/sys/bus/event_source/devices";
        if (Directory.Exists(Path.Combine(devices, "cpu")) || !Directory.Exists(devices)) return null;
        var types = Directory.EnumerateDirectories(devices, "cpu_*")
            .Where(d => File.Exists(Path.Combine(d, "type")) && File.Exists(Path.Combine(d, "cpus")))
            .Select(d => uint.Parse(File.ReadAllText(Path.Combine(d, "type")).Trim())).ToList();
        return types.Count > 0 ? types : null;
    }
}

static class Workload
{
    // Writes one byte per page of fresh memory: a minor page fault each.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static unsafe void TouchPages(long bytes)
    {
        var p = (byte*)NativeMemory.AlignedAlloc((nuint)bytes, 4096);
        try
        {
            for (long o = 0; o < bytes; o += 4096) p[o] = 1;
        }
        finally { NativeMemory.AlignedFree(p); }
    }

    // A random walk through a large array: a cache miss and often a TLB miss at every step.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Chase(int length, int steps)
    {
        var next = new int[length];
        for (var i = 0; i < length; i++) next[i] = i;
        var random = new Random(1);
        for (var i = length - 1; i > 0; i--) // Sattolo: one cycle through every element
        {
            var j = random.Next(i);
            (next[i], next[j]) = (next[j], next[i]);
        }
        var at = 0;
        for (var s = 0; s < steps; s++) at = next[at];
        return at;
    }

    // A branch on random bits: the predictor misses about half of them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Branchy(int iterations)
    {
        ulong state = 88172645463325252UL;
        long taken = 0;
        for (var i = 0; i < iterations; i++)
        {
            state ^= state << 13; state ^= state >> 7; state ^= state << 17; // xorshift64
            if ((state & 1) != 0) taken += i; else taken -= 3;
        }
        return taken;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Spin(int milliseconds)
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
