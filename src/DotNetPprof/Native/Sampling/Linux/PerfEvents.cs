namespace DotNetPprof.Native.Sampling.Linux;

/// <summary>The kernel's limits for perf events.</summary>
internal static class PerfEvents
{
    /// <summary>kernel.perf_event_max_sample_rate: the most samples per second of one CPU before the kernel throttles.</summary>
    public static int MaxSampleRate()
    {
        try { return int.TryParse(File.ReadAllText("/proc/sys/kernel/perf_event_max_sample_rate").Trim(), out var rate) && rate > 0 ? rate : 100_000; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 100_000; }
    }
}
