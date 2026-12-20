namespace DotNetPprof;

/// <summary>Where to write each profile. Leave a kind null to skip it.</summary>
public sealed class PprofOptions
{
    public string? Cpu { get; init; }
    public string? Wall { get; init; }
    public string? Allocs { get; init; }
    public string? Mutex { get; init; }
    public string? Heap { get; init; }
    /// <summary>Off-CPU time (Go's block profile), from the OS: Linux only, kernel.perf_event_paranoid 1 or lower.</summary>
    public string? Block { get; init; }

    /// <summary>
    /// Who samples the CPU profile. <see cref="CpuSampler.Auto"/>: the OS (Linux perf_event) under JIT and
    /// NativeAOT; under JIT the runtime (EventPipe) where the OS sampler cannot run, marked approximate.
    /// </summary>
    public CpuSampler CpuSampler { get; init; } = CpuSampler.Auto;

    /// <summary>
    /// A directory where the OS-sampled profiles (cpu, wall, block) save the machine code of the sampled functions
    /// that have no file on disk: JIT and ReadyToRun methods, and code registered with <see cref="NativeCode.Register"/>
    /// (for example in memfd). One small ELF file per memory mapping; the profile points at them, so
    /// <c>pprof -disasm</c> and <c>weblist</c> show their instructions. Null (the default): nothing is saved.
    /// </summary>
    public string? CodeDirectory { get; init; }

    /// <summary>
    /// A profile of a CPU or kernel event instead of time: where the cycles, cache misses, TLB misses or page faults
    /// happen. Sampled by the OS (Linux perf_event, JIT and NativeAOT) at the stack of the thread that caused them.
    /// </summary>
    public EventProfile? Event { get; init; }

    internal IEnumerable<(ProfileKind Kind, string Path)> Targets()
    {
        if (Cpu is not null) yield return (ProfileKind.Cpu, Cpu);
        if (Wall is not null) yield return (ProfileKind.Wall, Wall);
        if (Allocs is not null) yield return (ProfileKind.Allocs, Allocs);
        if (Mutex is not null) yield return (ProfileKind.Mutex, Mutex);
        if (Heap is not null) yield return (ProfileKind.Heap, Heap);
        if (Block is not null) yield return (ProfileKind.Block, Block);
        if (Event is not null) yield return (ProfileKind.Event, Event.Path);
    }
}

/// <summary>
/// A profile of a perf event (<see cref="PprofOptions.Event"/>). The value of a sample is the number of events it stands
/// for (its period), so a function's value is how many of the events happened in it.
/// </summary>
public sealed class EventProfile
{
    /// <summary>
    /// The event, by its <c>perf list</c> name. Hardware (needs a PMU, which many VMs do not expose): <c>cycles</c>,
    /// <c>instructions</c>, <c>cache-references</c>, <c>cache-misses</c>, <c>branch-misses</c>, <c>ref-cycles</c>,
    /// cache events such as <c>L1-dcache-load-misses</c>, <c>LLC-load-misses</c>, <c>dTLB-load-misses</c>,
    /// <c>iTLB-load-misses</c>, and raw codes (<c>r01c4</c>). Software: <c>page-faults</c>, <c>minor-faults</c>,
    /// <c>major-faults</c>, <c>cpu-migrations</c>.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Where to write the profile.</summary>
    public required string Path { get; init; }

    /// <summary>
    /// Events between two samples of a thread. 0 (the default): about one sample per millisecond of a busy thread for
    /// cycles and instructions (1,000,003), 100,003 for cache accesses, 10,007 for misses, 1 for faults; more where
    /// the kernel allows fewer samples per second (kernel.perf_event_max_sample_rate), so the sampling is not throttled.
    /// </summary>
    public long Period { get; init; }
}

/// <summary>
/// In-process profiling with the shape of Go's runtime/pprof.
/// <code>
/// // Go:   pprof.StartCPUProfile(f); defer pprof.StopCPUProfile()
/// using var _ = Pprof.StartCpuProfile("cpu.pb.gz");
///
/// // Several profiles from one recording (like github.com/pkg/profile):
/// using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", Allocs = "allocs.pb.gz", Mutex = "mutex.pb.gz" });
/// </code>
/// The files are pprof profiles: <c>go tool pprof -http=: cpu.pb.gz</c>.
/// </summary>
public static class Pprof
{
    private static PprofSession? _current;

    public static PprofSession StartCpuProfile(string path) => Start(new PprofOptions { Cpu = path });

    /// <summary>Starts recording. Throws <see cref="ProfilerBusyException"/> when another profile is being recorded.</summary>
    public static PprofSession Start(PprofOptions options)
    {
        var targets = options.Targets().ToArray();
        if (targets.Length == 0) throw new ArgumentException("Set at least one output path.", nameof(options));

        var perfEvent = options.Event is { } e ? Native.Sampling.Linux.PerfEvents.Parse(e.Name, e.Period) : null;
        var recording = ProfileRecording.Start(targets.Select(t => t.Kind).ToArray(), cpuSampler: options.CpuSampler, perfEvent: perfEvent);
        recording.CodeDirectory = options.CodeDirectory;
        var session = new PprofSession(recording, targets);
        _current = session;
        return session;
    }

    /// <summary>Stops the running profile and writes its files (Go: pprof.StopCPUProfile). No-op when none runs.</summary>
    public static void Stop() => _current?.Stop();

    internal static void Clear(PprofSession session) => Interlocked.CompareExchange(ref _current, null, session);
}

/// <summary>A running in-process profile. Dispose (or Stop) writes the files.</summary>
public sealed class PprofSession : IDisposable, IAsyncDisposable
{
    private readonly ProfileRecording _recording;
    private readonly (ProfileKind Kind, string Path)[] _targets;
    private readonly EventHandler _onProcessExit;
    private Task? _stopping;
    private readonly Lock _lock = new();

    internal PprofSession(ProfileRecording recording, (ProfileKind Kind, string Path)[] targets)
    {
        _recording = recording;
        _targets = targets;
        // Safety net that Go does not have: an Environment.Exit or a return without Dispose still writes the files.
        // A profiler must never crash the app or change its exit code, so this handler swallows every error.
        _onProcessExit = (_, _) =>
        {
            try
            {
                Stop();
            }
            catch (Exception e)
            {
                try { Console.Error.WriteLine($"dotnet-pprof: could not write the profile at process exit: {e.Message}"); }
                catch { /* stderr may be gone too */ }
            }
        };
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
    }

    /// <summary>The files this session writes.</summary>
    public IReadOnlyList<string> Paths => _targets.Select(t => t.Path).ToArray();

    public Task StopAsync()
    {
        lock (_lock)
        {
            return _stopping ??= StopCoreAsync();
        }
    }

    public void Stop() => StopAsync().GetAwaiter().GetResult();

    public void Dispose() => Stop();

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task StopCoreAsync()
    {
        AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
        try
        {
            // The profiles that could be made are written even when another one failed; a failed one leaves no file
            // (an older file at its path would be taken for this recording).
            var (profiles, error) = await _recording.StopPartialAsync().ConfigureAwait(false);
            foreach (var (kind, path) in _targets)
            {
                if (!profiles.TryGetValue(kind, out var profile))
                {
                    if (File.Exists(path)) File.Delete(path);
                    continue;
                }
                var dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await using var file = File.Create(path);
                profile.WriteGzip(file);
            }
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }
        finally
        {
            Pprof.Clear(this);
        }
    }
}
