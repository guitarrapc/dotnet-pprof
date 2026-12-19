using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;

namespace DotNetPprof.Native;

/// <summary>
/// A CPU profile sampled by the operating system: used under NativeAOT, and under JIT when
/// <see cref="CpuSampler.Os"/> is asked for. Only the sampler is OS specific (<see cref="ISampleSource"/>);
/// Linux has perf_event today, Windows and macOS can add theirs beside it.
/// </summary>
internal sealed class NativeCpuRecording
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1); // the same period as SampleProfiler
    private const int BufferPages = 64; // 256 KB per thread with 4 KB pages

    private readonly ISampleSource _source;
    private readonly ISymbolizer _symbolizer;

    private NativeCpuRecording(ISampleSource source, ISymbolizer symbolizer)
    {
        _source = source;
        _symbolizer = symbolizer;
    }

    /// <summary>Starts sampling every thread of this process. Throws <see cref="ProfilerUnavailableException"/> with the fix when the OS refuses.</summary>
    public static NativeCpuRecording Start()
    {
        if (!OperatingSystem.IsLinux())
            throw new ProfilerUnavailableException(
                "the OS CPU sampler (used under NativeAOT) is available on Linux only for now (perf_event); Windows and macOS are planned.");
        var symbolizer = new LinuxSymbolizer();
        var source = new PerfEventSource((long)Interval.TotalNanoseconds, BufferPages, symbolizer.Snapshot);
        source.Start();
        return new NativeCpuRecording(source, symbolizer);
    }

    public ProfileBuilder Stop()
    {
        try
        {
            var samples = _source.Stop();
            return NativeProfileConverter.Convert(samples, _symbolizer);
        }
        finally
        {
            _source.Dispose();
        }
    }

    /// <summary>Stops without a profile, when the start of another part failed.</summary>
    public void Abort() => _source.Dispose();
}
