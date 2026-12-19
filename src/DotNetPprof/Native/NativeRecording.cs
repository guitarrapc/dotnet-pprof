using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;

namespace DotNetPprof.Native;

/// <summary>
/// A profile sampled by the operating system: the CPU profile under NativeAOT (and under JIT with
/// <see cref="CpuSampler.Os"/>), and the block (off-CPU) profile everywhere. Only the sampler is OS specific
/// (<see cref="ISampleSource"/>); Linux has perf_event today, Windows and macOS can add theirs beside it.
/// </summary>
internal sealed class NativeRecording
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1); // the same period as SampleProfiler
    private const int BufferPages = 64; // 256 KB per thread with 4 KB pages

    private readonly ISampleSource _source;
    private readonly ISymbolizer _symbolizer;
    private readonly PerfMode _mode;

    private NativeRecording(ISampleSource source, ISymbolizer symbolizer, PerfMode mode)
    {
        _source = source;
        _symbolizer = symbolizer;
        _mode = mode;
    }

    /// <summary>Starts sampling every thread of this process. Throws <see cref="ProfilerUnavailableException"/> with the fix when the OS refuses.</summary>
    public static NativeRecording Start(PerfMode mode)
    {
        if (!OperatingSystem.IsLinux())
            throw new ProfilerUnavailableException(mode == PerfMode.Cpu
                ? "the OS CPU sampler (used under NativeAOT) is available on Linux only for now (perf_event); Windows and macOS are planned."
                : "the block (off-CPU) profile is available on Linux only for now (perf_event context switches).");
        var symbolizer = new LinuxSymbolizer();
        var source = new PerfEventSource((long)Interval.TotalNanoseconds, BufferPages, symbolizer.Snapshot, mode);
        source.Start();
        return new NativeRecording(source, symbolizer, mode);
    }

    public ProfileBuilder Stop()
    {
        try
        {
            var samples = _source.Stop();
            return _mode == PerfMode.Cpu
                ? NativeProfileConverter.Convert(samples, _symbolizer)
                : NativeProfileConverter.Convert(samples, _symbolizer, "delay",
                    "dotnet-pprof: off-CPU (block), Linux perf_event context switches: where a thread left the CPU without being preempted, and for how long",
                    countType: "contentions");
        }
        finally
        {
            _source.Dispose();
        }
    }

    /// <summary>Stops without a profile, when the start of another part failed.</summary>
    public void Abort() => _source.Dispose();
}
