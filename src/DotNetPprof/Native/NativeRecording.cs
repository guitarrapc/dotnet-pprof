using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
/// perf_event for all of them, macOS and Windows the CPU profile (<see cref="MacCpuSource"/>, <see cref="WindowsCpuSource"/>).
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
    private readonly JitCodeHistory? _jitCode;
    private ISampleSource? _cpu;
    private PerfEventSource? _switches;
    private bool _wall;
    private SampleSet? _cpuSamples;
    private SampleSet? _offCpuSamples;
    private long _copySystemNanos; // inside the window

    private NativeRecording(ISymbolizer symbolizer, JitCodeHistory? jitCode)
    {
        _symbolizer = symbolizer;
        _codeMap = jitCode is not null;
        _jitCode = jitCode;
    }

    /// <summary>A recording with no sampler yet: <see cref="StartCpu"/> and <see cref="StartSwitches"/> add them.</summary>
    public static NativeRecording Create(bool cpu)
    {
        if (!OperatingSystem.IsLinux())
        {
            if (!cpu) throw new ProfilerUnavailableException("the block (off-CPU) profile is available on Linux only for now (perf_event context switches).");
            if (CpuUnavailable is { } reason) throw new ProfilerUnavailableException(reason + ".");
            if (OperatingSystem.IsWindows()) return new NativeRecording(new WindowsSymbolizer(), null);
            ClrCodeMap.Acquire();
            var macJitCode = new JitCodeHistory(ClrCodeMap.JitDumpPath);
            return new NativeRecording(new MacSymbolizer(ClrCodeMap.JitDumpPath, jitCode: macJitCode), macJitCode);
        }
        var jit = RuntimeFeature.IsDynamicCodeSupported;
        if (jit) ClrCodeMap.Acquire(); // names of managed code; throws when they cannot be had
        var jitCode = jit ? new JitCodeHistory(ClrCodeMap.JitDumpPath) : null;
        return new NativeRecording(new LinuxSymbolizer(jitDumpPath: jit ? ClrCodeMap.JitDumpPath : null, jitCode: jitCode), jitCode);
    }

    /// <summary>Why this OS has no CPU sampler for this process, or null when it has one (which may still refuse to start).</summary>
    public static string? CpuUnavailable =>
        OperatingSystem.IsLinux() ? null
        : OperatingSystem.IsMacOS()
            ? !RuntimeFeature.IsDynamicCodeSupported ? "the OS CPU sampler on macOS does not work under NativeAOT for now"
            // Apple's translation has been reported to hang in thread_suspend: https://developer.apple.com/forums/thread/701137
            : MacInterop.IsTranslated ? "the OS CPU sampler on macOS does not work under Rosetta (an x64 process on Apple silicon): use the arm64 .NET" : null
        : OperatingSystem.IsWindows()
            ? RuntimeInformation.ProcessArchitecture != Architecture.X64 ? "the OS CPU sampler on Windows is for x64 only for now"
            : !RuntimeFeature.IsDynamicCodeSupported ? "the OS CPU sampler on Windows does not work under NativeAOT for now"
            // It looks which threads are on a CPU: with one core there is none beside it.
            : Environment.ProcessorCount == 1 ? "the OS CPU sampler on Windows needs more than one core" : null
        : "the OS sampler is available on Linux, macOS and Windows only for now";

    /// <summary>
    /// The names of .NET methods come from the runtime's events (<see cref="MethodNames"/>), not from a jitdump: a
    /// recording without them would have no names at all.
    /// </summary>
    public bool NamesFromEvents => !_codeMap && RuntimeFeature.IsDynamicCodeSupported;

    /// <summary>For tests, after <see cref="StopSampling"/>.</summary>
    internal SampleSet? CpuSamples => _cpuSamples;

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
            ? new PerfEventSource((long)Interval.TotalNanoseconds, BufferPages, Snapshot, PerfMode.Cpu) { WaitForWindow = true, JitCode = _jitCode }
            : OperatingSystem.IsWindows() ? new WindowsCpuSource((long)Interval.TotalNanoseconds, Snapshot)
            : new MacCpuSource((long)Interval.TotalNanoseconds, Snapshot) { JitCode = _jitCode };
        Start(source);
        _cpu = source;
    }

    /// <summary>Starts the sampler. One that does not start leaves nothing behind: nobody else would dispose it.</summary>
    internal static void Start(ISampleSource source)
    {
        try { source.Start(); }
        catch (Exception e)
        {
            source.Dispose();
            // What the runtime throws where the OS gives no thread: another profile can still be made.
            if (e is OutOfMemoryException or ThreadStartException) throw new ProfilerUnavailableException("the OS sampler could not start: no thread or no memory for it.", e);
            if (e is EntryPointNotFoundException or DllNotFoundException) throw new ProfilerUnavailableException($"this OS does not have what the OS sampler needs: {e.Message}", e);
            throw;
        }
    }

    /// <summary>Starts the context-switch sampler; <paramref name="wall"/> also keeps the preempted intervals, for the wall profile.</summary>
    public void StartSwitches(bool wall)
    {
        var source = new PerfEventSource((long)Interval.TotalNanoseconds, SwitchBufferPages, Snapshot, PerfMode.OffCpu, withPreempted: wall, minDataPages: MinSwitchBufferPages) { WaitForWindow = true, JitCode = _jitCode };
        Start(source);
        _switches = source;
        _wall = wall;
    }

    /// <summary>
    /// Linux x64 under JIT, once every sampler runs and before the window opens: puts a CPU sampler that also takes a part of
    /// each stack (<see cref="OsrCallers"/>) in the place of the one that runs, where there is room for its larger buffers.
    /// </summary>
    /// <remarks>
    /// The stacks are an extra, so nothing that starts without them may fail because of them. The locked memory is shared by
    /// every process of the user, and how much is left cannot be asked: so it is tried, with all the buffers of this recording
    /// in place. Until it runs the other one stays, so what it leaves when it goes is room for one more recording of cpu.
    /// </remarks>
    public void TakeStacks()
    {
        if (!OperatingSystem.IsLinux() || !OsrCallers.Supported || _jitCode is null || _cpu is not PerfEventSource running || PerfEventSource.TestNoStacks) return;
        var source = new PerfEventSource((long)Interval.TotalNanoseconds, PerfEventSource.StackDataPages, Snapshot, PerfMode.Cpu) { WaitForWindow = true, JitCode = _jitCode };
        try { Start(source); }
        catch (Exception e) // whatever it is: the sampler that runs is as good as it was
        {
            running.NoStackBytes = e.Message;
            return;
        }
        if (source.ThreadsRefused > running.ThreadsRefused)
        {
            source.Dispose();
            running.NoStackBytes = "the kernel refused some threads with them.";
            return;
        }
        _cpu = source;
        running.Dispose();
    }

    /// <summary>Whether this recording makes the wall profile (both samplers run, with the preempted intervals).</summary>
    public bool HasWall => _wall && _cpu is not null;

    /// <summary>
    /// Every sampler runs: the samples count from here (a <see cref="System.Diagnostics.Stopwatch"/> timestamp). The
    /// ones before are of the start itself (the other samplers, the runtime's session). Returns the time from which they count.
    /// </summary>
    public long OpenWindow(long start)
    {
        _copySystemNanos = -ProfilerThreads.CopySystemNanos;
        start = _cpu?.OpenWindow(start) ?? start;
        return _switches?.OpenWindow(start) ?? start;
    }

    private readonly Lock _windowGate = new();
    private long? _windowEnd;
    private Exception? _windowError; // for the stop, which has a place for it

    /// <summary>
    /// The samples count up to here. Called at the moment the stop is asked for, on that thread: the stop itself runs on
    /// another one, which can begin much later on a busy machine, and what the app does until then is not the recording's.
    /// Only the first call counts. Returns the time up to which the samples count.
    /// </summary>
    public long CloseWindow()
    {
        lock (_windowGate)
        {
            if (_windowEnd is { } closed) return closed;
            var end = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                end = _cpu?.CloseWindow(end) ?? end;
                _switches?.CloseWindow(end);
                _copySystemNanos += ProfilerThreads.CopySystemNanos;
            }
            catch (Exception e) { _windowError = e; }
            _windowEnd = end;
            return end;
        }
    }

    /// <summary>
    /// Stops sampling; <see cref="Convert"/> makes the profiles. The samples count up to
    /// <see cref="CloseWindow"/>, the same for every sampler, although they stop one after the other.
    /// </summary>
    public void StopSampling()
    {
        try
        {
            CloseWindow();
            if (_windowError is not null) throw new InvalidOperationException($"the recording could not be ended: {_windowError.Message}", _windowError);
            _cpuSamples = _cpu?.Stop();
            _offCpuSamples = _switches?.Stop();
            if (_cpu is PerfEventSource { KernelSampled: false } perf && _cpuSamples is not null) AddUnsampledKernelTime(perf, _cpuSamples);
        }
        finally
        {
            _cpu?.Dispose();
            _switches?.Dispose();
        }
    }

    /// <summary>
    /// Where the kernel may not be sampled (perf_event_paranoid 2), the time the process spent in it is still part of
    /// its CPU time: one frame with the measured total (getrusage), less what the profiler's own threads spent there.
    /// </summary>
    private void AddUnsampledKernelTime(PerfEventSource cpu, SampleSet samples)
    {
        var (process, reader) = cpu.SystemTime;
        var nanos = process - reader - (_switches?.SystemTime.Reader ?? 0) - _copySystemNanos;
        if (nanos <= 0) return;
        samples.AddMeasured(0, [SampleSet.UnsampledKernelFrame], Math.Max(1, nanos / samples.PeriodNanos), nanos);
        samples.Note(QualityIssueKind.KernelNotSampled, $"{nanos / 1_000_000} ms in the kernel measured, not sampled (kernel.perf_event_paranoid is above 1): " +
            "the frame \"[kernel, not sampled]\" has it. With 1 or lower (or CAP_PERFMON) it is sampled at the stack that entered the kernel.", degrades: false);
    }

    /// <summary>The profile of one kind from what was sampled. <paramref name="lines"/>: source lines of JIT code (JIT only).</summary>
    public ProfileBuilder Convert(ProfileKind kind, SourceLines? lines)
    {
        if (NamesFromEvents) _symbolizer.Methods = lines?.Methods;
        if (_cpu is not null && _cpuSamples is null && _switches is not null && _offCpuSamples is null)
            throw new InvalidOperationException("Sampling is not stopped.");
        CheckLosses(kind, _cpuSamples, _offCpuSamples, _switches?.AllOffCpu);
        return kind switch
        {
            ProfileKind.Cpu => NativeProfileConverter.Convert(_cpuSamples!, _symbolizer, comment: _cpu!.CpuComment, lines: lines),
            ProfileKind.Block => NativeProfileConverter.Convert(_offCpuSamples!, _symbolizer, "delay",
                "dotnet-pprof: off-CPU (block), Linux perf_event context switches: where a thread left the CPU without being preempted, and for how long",
                countType: "contentions", lines: lines),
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
        var name = kind.ToString().ToLowerInvariant();
        var message = kind == ProfileKind.Cpu
            ? $"the cpu profile is not written: {set.LossRatio:P1} of the {what} ({set.Lost} of {set.Lost + set.Records}) were lost because the sampler's reader could not keep up, " +
              "so its values would be wrong. This happens with very many busy threads, deep stacks or no free core; profile while the machine is less busy" + (RuntimeFeature.IsDynamicCodeSupported ? ", or use CpuSampler.Runtime." : ".")
            : $"the {name} profile is not written: the kernel dropped {set.LossRatio:P1} of the {what} " +
              $"({set.Lost} of {set.Lost + set.Records}; {discarded:P1} of the off-CPU intervals unknown) because the reader could not keep up, " +
              "so its values would be wrong. " +
              "This happens with very many context switches per second; profile a shorter, less switch-heavy stretch, or use the cpu profile.";
        throw new ProfileDataLostException(message, Refused(set, QualityIssueKind.RecordsLost, message));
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
        lock (_windowGate) _windowEnd ??= System.Diagnostics.Stopwatch.GetTimestamp(); // no call goes to a sampler that is gone
        _cpu?.Dispose();
        _switches?.Dispose();
        _jitCode?.Dispose();
        if (_codeMap) ClrCodeMap.Release();
    }
}
