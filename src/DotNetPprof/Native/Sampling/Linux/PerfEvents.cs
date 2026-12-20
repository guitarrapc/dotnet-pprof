namespace DotNetPprof.Native.Sampling.Linux;

/// <summary>
/// An event of the CPU or the kernel to sample, by the names <c>perf list</c> uses: every <see cref="Period"/>
/// occurrences of it in a thread, the kernel takes the thread's stack.
/// </summary>
/// <param name="Name">The name, as given (<c>cycles</c>, <c>dTLB-load-misses</c>, <c>r01c4</c>).</param>
/// <param name="Type">perf_event_attr.type: PERF_TYPE_HARDWARE, SOFTWARE, HW_CACHE or RAW.</param>
/// <param name="Config">perf_event_attr.config, without the PMU type of a hybrid CPU.</param>
/// <param name="Period">Occurrences between two samples of a thread.</param>
internal sealed record PerfEventSpec(string Name, uint Type, ulong Config, long Period)
{
    public const uint Hardware = 0, Software = 1, HardwareCache = 3, Raw = 4;

    /// <summary>A hardware event: it needs a PMU, which many VMs and containers do not have.</summary>
    public bool NeedsPmu => Type is Hardware or HardwareCache or Raw;
}

/// <summary>The event names <see cref="PprofOptions.Event"/> takes, and the PMUs of the machine.</summary>
internal static class PerfEvents
{
    // include/uapi/linux/perf_event.h: perf_hw_id, perf_sw_ids, perf_hw_cache_id / _op_id / _op_result_id.
    private static readonly Dictionary<string, (uint Type, ulong Config)> Named = new(StringComparer.Ordinal)
    {
        ["cycles"] = (PerfEventSpec.Hardware, 0), ["cpu-cycles"] = (PerfEventSpec.Hardware, 0),
        ["instructions"] = (PerfEventSpec.Hardware, 1),
        ["cache-references"] = (PerfEventSpec.Hardware, 2),
        ["cache-misses"] = (PerfEventSpec.Hardware, 3),
        ["branch-instructions"] = (PerfEventSpec.Hardware, 4), ["branches"] = (PerfEventSpec.Hardware, 4),
        ["branch-misses"] = (PerfEventSpec.Hardware, 5),
        ["bus-cycles"] = (PerfEventSpec.Hardware, 6),
        ["stalled-cycles-frontend"] = (PerfEventSpec.Hardware, 7),
        ["stalled-cycles-backend"] = (PerfEventSpec.Hardware, 8),
        ["ref-cycles"] = (PerfEventSpec.Hardware, 9),
        ["page-faults"] = (PerfEventSpec.Software, 2), ["faults"] = (PerfEventSpec.Software, 2),
        ["cpu-migrations"] = (PerfEventSpec.Software, 4), ["migrations"] = (PerfEventSpec.Software, 4),
        ["minor-faults"] = (PerfEventSpec.Software, 5),
        ["major-faults"] = (PerfEventSpec.Software, 6),
        ["alignment-faults"] = (PerfEventSpec.Software, 7),
        ["emulation-faults"] = (PerfEventSpec.Software, 8),
    };

    private static readonly (string Name, ulong Id)[] Caches =
        [("L1-dcache", 0), ("L1-icache", 1), ("LLC", 2), ("dTLB", 3), ("iTLB", 4), ("branch", 5), ("node", 6)];
    private static readonly (string Name, ulong Id)[] Ops = [("load", 0), ("store", 1), ("prefetch", 2)];

    /// <summary>The names, for the error message.</summary>
    public static IEnumerable<string> Names =>
        Named.Keys.Concat(from c in Caches from o in Ops from r in new[] { "s", "-misses" } select $"{c.Name}-{o.Name}{r}").Append("r<hex>");

    /// <summary>The event of a name, with the default period for it when <paramref name="period"/> is 0.</summary>
    public static PerfEventSpec Parse(string name, long period)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (period < 0) throw new ArgumentOutOfRangeException(nameof(period), period, "The period is a count of events, 1 or more (0: the default).");
        uint type;
        ulong config;
        if (Named.TryGetValue(name, out var named)) (type, config) = named;
        else if (TryCache(name, out config)) type = PerfEventSpec.HardwareCache;
        else if (name.Length > 1 && name[0] == 'r' && ulong.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out config))
            type = PerfEventSpec.Raw;
        else
            throw new ArgumentException($"Unknown perf event \"{name}\". Known: {string.Join(", ", Names)}.", nameof(name));
        return new PerfEventSpec(name, type, config, period > 0 ? period : DefaultPeriod(type, config, OperatingSystem.IsLinux() ? MaxSampleRate() : 0));
    }

    // "dTLB-load-misses" = dTLB | load << 8 | miss << 16; "LLC-loads" = LLC | load << 8 | access << 16.
    private static bool TryCache(string name, out ulong config)
    {
        config = 0;
        foreach (var (cache, id) in Caches)
        {
            if (!name.StartsWith(cache + "-", StringComparison.Ordinal)) continue;
            var rest = name[(cache.Length + 1)..];
            foreach (var (op, opId) in Ops)
            {
                if (rest == op + "s") { config = id | opId << 8; return true; }
                if (rest == op + "-misses") { config = id | opId << 8 | 1UL << 16; return true; }
            }
        }
        return false;
    }

    /// <summary>
    /// The default period: about a sample per millisecond of a busy thread for the frequent events, more often for
    /// the rare ones, and never more samples per second than a quarter of what the kernel allows
    /// (<c>kernel.perf_event_max_sample_rate</c>, per CPU): above it the kernel throttles the event and samples are
    /// missing. That limit is 100000 by default, but the kernel lowers it when sampling interrupts take long (on
    /// WSL2 it was 1750), so the busiest rate an event can have (<c>peak</c>, per second of a thread) sets a floor.
    /// Odd periods do not beat with the loops of the code.
    /// </summary>
    internal static long DefaultPeriod(uint type, ulong config, int maxSampleRate)
    {
        var (period, peak) = type switch
        {
            PerfEventSpec.Hardware when config == 1 => (1_000_003L, 2.4e10),                     // instructions: 4 per cycle at 6 GHz
            PerfEventSpec.Hardware when config is 0 or 6 or 7 or 8 or 9 => (1_000_003L, 6e9),     // cycles, stalls
            PerfEventSpec.Hardware when config is 2 or 4 => (100_003L, 6e9),                      // cache references, branches
            PerfEventSpec.Hardware => (10_007L, 2e8),                                             // cache and branch misses
            PerfEventSpec.HardwareCache when (config >> 16) == 0 => (100_003L, 2.5e9),            // accesses
            PerfEventSpec.HardwareCache => (10_007L, 2e8),                                        // misses
            PerfEventSpec.Software => (1L, 0.0),                                                  // faults, migrations: each one
            _ => (100_003L, 6e9),                                                                 // raw
        };
        if (peak == 0 || maxSampleRate <= 0) return period;
        var floor = (long)Math.Ceiling(peak / Math.Max(1, maxSampleRate / 4));
        return floor <= period ? period : floor | 1;
    }

    /// <summary>kernel.perf_event_max_sample_rate: the most samples per second of one CPU before the kernel throttles.</summary>
    public static int MaxSampleRate() =>
        int.TryParse(ReadSmall("/proc/sys/kernel/perf_event_max_sample_rate"), out var rate) && rate > 0 ? rate : 100_000;

    private static string? ReadSmall(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The PMU type of each CPU on a hybrid CPU (Intel P and E cores: <c>cpu_core</c>, <c>cpu_atom</c>), whose
    /// hardware events need it in the high bits of the config; null on a CPU with one PMU (<c>cpu</c>, <c>armv8_pmuv3</c>...).
    /// </summary>
    public static Dictionary<int, uint>? HybridPmuTypes()
    {
        const string devices = "/sys/bus/event_source/devices";
        try
        {
            if (Directory.Exists(Path.Combine(devices, "cpu"))) return null;
            Dictionary<int, uint>? types = null;
            foreach (var dir in Directory.EnumerateDirectories(devices, "cpu_*"))
            {
                var cpus = Path.Combine(dir, "cpus");
                var type = Path.Combine(dir, "type");
                if (!File.Exists(cpus) || !File.Exists(type) || !uint.TryParse(File.ReadAllText(type).Trim(), out var t)) continue;
                types ??= new();
                foreach (var cpu in CpuList(File.ReadAllText(cpus))) types[cpu] = t;
            }
            return types;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>"0-3,8-11" as a list.</summary>
    public static List<int> CpuList(string text)
    {
        var cpus = new List<int>();
        foreach (var part in text.Trim().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split('-');
            var from = int.Parse(range[0]);
            var to = range.Length > 1 ? int.Parse(range[1]) : from;
            for (var c = from; c <= to; c++) cpus.Add(c);
        }
        return cpus;
    }

    /// <summary>Whether this machine has a hardware PMU that the kernel exposes (a VM often has none).</summary>
    public static bool HasPmu() =>
        Directory.Exists("/sys/bus/event_source/devices/cpu") ||
        (Directory.Exists("/sys/bus/event_source/devices") &&
         Directory.EnumerateDirectories("/sys/bus/event_source/devices").Any(d =>
             Path.GetFileName(d) is var n && (n.StartsWith("cpu_", StringComparison.Ordinal) || n.StartsWith("armv8", StringComparison.Ordinal) ||
             n.StartsWith("armv9", StringComparison.Ordinal))));
}
