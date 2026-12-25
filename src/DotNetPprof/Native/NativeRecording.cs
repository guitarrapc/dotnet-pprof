using System.Runtime.CompilerServices;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Sampling.MacOS;
using DotNetPprof.Native.Sampling.Windows;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;

namespace DotNetPprof.Native;

/// <summary>
/// The profiles sampled by the operating system: the CPU profile (on-CPU samples), the block profile (off-CPU
/// intervals from context switches), and the wall profile (both, preempted intervals included). One recording
/// shares its samplers between the kinds: the wall profile adds no sampler to the CPU and block ones.
/// Only the sampler (<see cref="ISampleSource"/>) and the symbols (<see cref="ISymbolizer"/>) are OS specific: Linux has
/// perf_event for all of them, Windows and macOS the CPU profile (<see cref="WindowsCpuSource"/>, <see cref="MacCpuSource"/>).
/// </summary>
internal sealed class NativeRecording
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1); // the same period as SampleProfiler
    private const int BufferPages = 32; // 128 KB per CPU with 4 KB pages (one buffer per CPU, shared by all threads)
    // Context switches come in bursts of far more records than CPU samples: a web API under load made ~400,000 a second,
    // and 256 KB per CPU overflowed in its bursts (over 1 % of the records lost, so the profile was refused). 1 MB per
    // CPU where the locked-memory limit allows it (root, CAP_IPC_LOCK, RLIMIT_MEMLOCK), down to 256 KB, which fits
    // with the CPU buffer into what an unprivileged user may lock (kernel.perf_event_mlock_kb, 516 KB per CPU by default).
    private const int SwitchBufferPages = 256;
    private const int MinSwitchBufferPages = 64;

    public const string OsWallComment =
        "dotnet-pprof: wall clock from the OS (Linux perf_event): on-CPU samples of the task clock, and every interval a thread was " +
        "off the CPU (blocked or preempted) from context switches. A thread that stays blocked for the whole recording is not seen.";

    private readonly ISymbolizer _symbolizer;
    private readonly bool _codeMap;
    private ISampleSource? _cpu;
    private PerfEventSource? _switches;
    private PerfEventSource? _event;
    private SampleSet? _eventSamples;
    private bool _wall;
    private SampleSet? _cpuSamples;
    private SampleSet? _offCpuSamples;
    private long _copySystemNanos; // inside the window

    private NativeRecording(ISymbolizer symbolizer, bool codeMap)
    {
        _symbolizer = symbolizer;
        _codeMap = codeMap;
    }

    /// <summary>A recording with no sampler yet: <see cref="StartCpu"/> and <see cref="StartSwitches"/> add them.</summary>
    public static NativeRecording Create(bool cpu)
    {
        if (!OperatingSystem.IsLinux())
        {
            if (!cpu) throw new ProfilerUnavailableException("the block (off-CPU) profile is available on Linux only for now (perf_event context switches).");
            if (CpuUnavailable is { } reason) throw new ProfilerUnavailableException(reason + ".");
            var mac = OperatingSystem.IsMacOS();
            if (mac) ClrCodeMap.Acquire();
            NativeCode.Retain();
            return mac ? new NativeRecording(new MacSymbolizer(ClrCodeMap.JitDumpPath), codeMap: true)
                : new NativeRecording(new WindowsSymbolizer(), codeMap: false);
        }
        var jit = RuntimeFeature.IsDynamicCodeSupported;
        if (jit) ClrCodeMap.Acquire(); // names of managed code; throws when they cannot be had
        NativeCode.Retain();
        return new NativeRecording(new LinuxSymbolizer(jitDumpPath: jit ? ClrCodeMap.JitDumpPath : null), jit);
    }

    /// <summary>Why this OS has no CPU sampler for this process, or null when it has one (which may still refuse to start).</summary>
    public static string? CpuUnavailable =>
        OperatingSystem.IsLinux() ? null
        : OperatingSystem.IsWindows()
            ? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 ? "the OS CPU sampler on Windows is for x64 only for now"
            : !RuntimeFeature.IsDynamicCodeSupported ? "the OS CPU sampler on Windows does not work under NativeAOT for now"
            // It looks which threads are on a CPU: with one core there is none beside it.
            : Environment.ProcessorCount == 1 ? "the OS CPU sampler on Windows needs more than one core" : null
        : OperatingSystem.IsMacOS()
            ? !RuntimeFeature.IsDynamicCodeSupported ? "the OS CPU sampler on macOS does not work under NativeAOT for now"
            // Apple's translation has been reported to hang in thread_suspend: https://developer.apple.com/forums/thread/701137
            : MacInterop.IsTranslated ? "the OS CPU sampler on macOS does not work under Rosetta (an x64 process on Apple silicon): use the arm64 .NET" : null
        : "the OS CPU sampler is available on Linux, macOS and Windows only for now";

    /// <summary>
    /// The names of .NET methods come from the runtime's events (<see cref="MethodNames"/>), not from a jitdump: a
    /// recording without them would have no names at all.
    /// </summary>
    public bool NamesFromEvents => !_codeMap && RuntimeFeature.IsDynamicCodeSupported;

    public bool HasCpu => _cpu is not null;
    public bool HasSwitches => _switches is not null;

    // Both samplers' reader threads look at the mappings: one at a time.
    private void Snapshot()
    {
        lock (_symbolizer) _symbolizer.Snapshot();
    }

    /// <summary>Starts the on-CPU sampler. Throws <see cref="ProfilerUnavailableException"/> with the fix when the OS refuses.</summary>
    public void StartCpu()
    {
        ISampleSource source = OperatingSystem.IsLinux()
            ? new PerfEventSource((long)Interval.TotalNanoseconds, BufferPages, Snapshot, PerfMode.Cpu) { WaitForWindow = true }
            // TEMPORARY, for the measurement of other rates: DPP_MAC_PERIOD_US.
            : OperatingSystem.IsMacOS() ? new MacCpuSource(long.TryParse(Environment.GetEnvironmentVariable("DPP_MAC_PERIOD_US"), out var micros) ? micros * 1000 : (long)Interval.TotalNanoseconds, Snapshot)
            : new WindowsCpuSource((long)Interval.TotalNanoseconds, Snapshot);
        source.Start();
        _cpu = source;
    }

    /// <summary>Starts the context-switch sampler; <paramref name="wall"/> also keeps the preempted intervals, for the wall profile.</summary>
    public void StartSwitches(bool wall)
    {
        var source = new PerfEventSource((long)Interval.TotalNanoseconds, SwitchBufferPages, Snapshot, PerfMode.OffCpu, withPreempted: wall, minDataPages: MinSwitchBufferPages) { WaitForWindow = true };
        source.Start();
        _switches = source;
        _wall = wall;
    }

    /// <summary>Starts sampling a CPU or kernel event (<see cref="PprofOptions.Event"/>).</summary>
    public void StartEvent(PerfEventSpec perfEvent)
    {
        var source = new PerfEventSource(0, BufferPages, Snapshot, PerfMode.Cpu, perfEvent: perfEvent) { WaitForWindow = true };
        source.Start();
        _event = source;
    }

    public bool HasEvent => _event is not null;

    /// <summary>Whether this recording makes the wall profile (both samplers run, with the preempted intervals).</summary>
    public bool HasWall => _wall && _cpu is not null;

    /// <summary>
    /// Every sampler runs: the samples count from here (a <see cref="System.Diagnostics.Stopwatch"/> timestamp). The
    /// ones before are of the start itself (the other samplers, the runtime's session).
    /// </summary>
    public void OpenWindow(long start)
    {
        _copySystemNanos = -ProfilerThreads.CopySystemNanos;
        _cpu?.OpenWindow(start);
        _switches?.OpenWindow(start);
        _event?.OpenWindow(start);
    }

    /// <summary>
    /// Stops sampling; <see cref="Convert"/> makes the profiles. The samples count up to <paramref name="end"/>, the
    /// same for every sampler, although they stop one after the other.
    /// </summary>
    public void StopSampling(long end)
    {
        try
        {
            _cpu?.CloseWindow(end);
            _switches?.CloseWindow(end);
            _event?.CloseWindow(end);
            _copySystemNanos += ProfilerThreads.CopySystemNanos;
            _cpuSamples = _cpu?.Stop();
            _offCpuSamples = _switches?.Stop();
            _eventSamples = _event?.Stop();
            if (_cpu is PerfEventSource { KernelSampled: false } perf && _cpuSamples is not null) AddUnsampledKernelTime(perf, _cpuSamples);
        }
        finally
        {
            _cpu?.Dispose();
            _switches?.Dispose();
            _event?.Dispose();
        }
    }

    /// <summary>
    /// Where the kernel may not be sampled (perf_event_paranoid 2), the time the process spent in it is still part of
    /// its CPU time: one frame with the measured total (getrusage), less what the profiler's own threads spent there.
    /// </summary>
    private void AddUnsampledKernelTime(PerfEventSource cpu, SampleSet samples)
    {
        var (process, reader) = cpu.SystemTime;
        var nanos = process - reader - (_switches?.SystemTime.Reader ?? 0) - (_event?.SystemTime.Reader ?? 0) - _copySystemNanos;
        if (nanos <= 0) return;
        samples.AddMeasured(0, [SampleSet.UnsampledKernelFrame], Math.Max(1, nanos / samples.PeriodNanos), nanos);
        samples.Note(QualityIssueKind.KernelNotSampled, $"{nanos / 1_000_000} ms in the kernel measured, not sampled (kernel.perf_event_paranoid is above 1): " +
            "the frame \"[kernel, not sampled]\" has it. With 1 or lower (or CAP_PERFMON) it is sampled at the stack that entered the kernel.", degrades: false);
    }

    /// <summary>
    /// The profile of one kind from what was sampled. <paramref name="lines"/>: source lines of JIT code (JIT only).
    /// <paramref name="codeDirectory"/>: where to save the code of functions without a file, for <c>-disasm</c>.
    /// </summary>
    public ProfileBuilder Convert(ProfileKind kind, SourceLines? lines, string? codeDirectory = null)
    {
        _symbolizer.CodeDirectory = codeDirectory;
        if (NamesFromEvents) _symbolizer.Methods = lines?.Methods;
        if (_cpu is not null && _cpuSamples is null && _switches is not null && _offCpuSamples is null)
            throw new InvalidOperationException("Sampling is not stopped.");
        CheckLosses(kind, _cpuSamples, _offCpuSamples, _switches?.AllOffCpu);
        if (kind is ProfileKind.Event) CheckEvent(_eventSamples!, _event!);
        return kind switch
        {
            ProfileKind.Cpu => NativeProfileConverter.Convert(_cpuSamples!, _symbolizer, comment: _cpu!.CpuComment, lines: lines),
            ProfileKind.Block => NativeProfileConverter.Convert(_offCpuSamples!, _symbolizer, "delay",
                "dotnet-pprof: off-CPU (block), Linux perf_event context switches: where a thread left the CPU without being preempted, and for how long",
                countType: "contentions", lines: lines),
            ProfileKind.Event => NativeProfileConverter.Convert(_eventSamples!, _symbolizer, _event!.Event!.Name,
                $"dotnet-pprof: perf event {_event.Event.Name}, sampled by the OS (Linux perf_event): a sample every {_event.Event.Period} of them in a thread, " +
                (_event.KernelSampled ? "user space and kernel" : "user space only (kernel.perf_event_paranoid is above 1)") + "; stacks by frame pointers",
                valueUnit: "count", lines: lines),
            ProfileKind.Wall => NativeProfileConverter.Convert(
                [(_cpuSamples!, "running"), (_switches!.AllOffCpu!, "off-cpu")], _symbolizer, "wall", OsWallComment, lines: lines),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    /// <summary>The most a profile may lose of its records and still be written: its values would be off by about as much.</summary>
    public const double MaxLoss = 0.01;

    /// <summary>
    /// Refuses a profile that lost too much, judged by the sets it is made of: cpu by its samples; block by the blocked
    /// intervals; wall by its samples and every off-CPU interval, preempted ones included (<paramref name="allOffCpu"/>).
    /// </summary>
    internal static void CheckLosses(ProfileKind kind, SampleSet? cpu, SampleSet? blocked, SampleSet? allOffCpu)
    {
        if (kind is ProfileKind.Cpu or ProfileKind.Wall) CheckLoss(kind, cpu!, "CPU samples");
        if (kind is ProfileKind.Block) CheckLoss(kind, blocked!, "context switch records");
        if (kind is ProfileKind.Wall) CheckLoss(kind, allOffCpu!, "context switch records");
    }

    internal static void CheckLoss(ProfileKind kind, SampleSet set, string what)
    {
        // Off-CPU intervals whose end may be lost are left out: their share is the error of the values.
        var discarded = set.DiscardedRatio;
        if (set.LossRatio <= MaxLoss && discarded <= MaxLoss) return;
        var message =
            $"the {kind.ToString().ToLowerInvariant()} profile is not written: the kernel dropped {set.LossRatio:P1} of the {what} " +
            $"({set.Lost} of {set.Lost + set.Records}; {discarded:P1} of the off-CPU intervals unknown) because the reader could not keep up, " +
            "so its values would be wrong. " +
            "This happens with very many context switches per second; profile a shorter, less switch-heavy stretch, or use the cpu profile.";
        throw new ProfileDataLostException(message, Refused(set, QualityIssueKind.RecordsLost, message));
    }

    /// <summary>
    /// A throttled event lost samples for a while (the kernel's perf_event_max_sample_rate), and how many is not
    /// known: its counts would be too low, so the profile is refused, with the fix.
    /// </summary>
    private static void CheckEvent(SampleSet set, PerfEventSource source)
    {
        CheckLoss(ProfileKind.Event, set, "event samples");
        if (set.Throttled == 0) return;
        var message =
            $"the {source.Event!.Name} profile is not written: the kernel throttled the sampling {set.Throttled} times (more samples per second than " +
            $"kernel.perf_event_max_sample_rate, {Sampling.Linux.PerfEvents.MaxSampleRate()} here, allows), so its counts would be too low. " +
            $"Sample less often: a period above {source.Event.Period} (EventProfile.Period), for example {source.Event.Period * 10 + 1}.";
        throw new ProfileDataLostException(message, Refused(set, QualityIssueKind.Throttled, message));
    }

    /// <summary>The quality of a refused profile: what was recorded, and the reason (its duration is set by the recording).</summary>
    private static RecordingQuality Refused(SampleSet set, QualityIssueKind kind, string message)
    {
        var quality = new RecordingQuality(ProfileSource.Os)
        {
            Samples = set.Samples,
            LossRatio = Math.Max(set.LossRatio, set.DiscardedRatio),
        };
        quality.Add(new QualityIssue(kind, message, degrades: true));
        foreach (var note in set.Notes) quality.Add(note);
        return quality;
    }

    private int _disposed;

    /// <summary>Stops and releases everything, profiles converted or not.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cpu?.Dispose();
        _switches?.Dispose();
        _event?.Dispose();
        if (_codeMap) ClrCodeMap.Release();
        NativeCode.Release();
    }
}
