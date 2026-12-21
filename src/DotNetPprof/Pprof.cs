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
        // The paths are made absolute now: a relative one means the current directory of the start, also when the app
        // changes it before the stop. The same full path is checked, written and, on a failure, deleted.
        var targets = options.Targets().Select(t => (t.Kind, Path: System.IO.Path.GetFullPath(t.Path))).ToArray();
        if (targets.Length == 0) throw new ArgumentException("Set at least one output path.", nameof(options));
        // Two profiles at one path: the second would replace the first, without a word.
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var shared = targets.GroupBy(t => t.Path, comparer).FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
            throw new ArgumentException(
                $"The {string.Join(" and ", shared.Select(t => t.Kind.ToString().ToLowerInvariant()))} profiles have the same path ({shared.Key}): " +
                "each needs its own file.", nameof(options));

        // Every option is checked before the recording starts: a bad one must not leave a recording running that no
        // Stop can reach, holding the profiler for the rest of the process (DP-APP-SAFE).
        var perfEvent = options.Event is { } e ? Native.Sampling.Linux.PerfEvents.Parse(e.Name, e.Period) : null;
        var codeDirectory = options.CodeDirectory is { } code ? System.IO.Path.GetFullPath(code) : null;
        var recording = ProfileRecording.Start(targets.Select(t => t.Kind).ToArray(), cpuSampler: options.CpuSampler, perfEvent: perfEvent);
        try
        {
            recording.CodeDirectory = codeDirectory;
            var session = new PprofSession(recording, targets);
            _current = session;
            return session;
        }
        catch
        {
            // Not expected; if it happens, the recording is discarded so the next start is not refused as busy.
            recording.Abort();
            throw;
        }
    }

    /// <summary>
    /// Stops the running profile and writes its files (Go: pprof.StopCPUProfile). Null when none runs.
    /// Never throws: see <see cref="PprofSession.Stop"/>.
    /// </summary>
    public static PprofResult? Stop() => _current?.Stop();

    internal static void Clear(PprofSession session) => Interlocked.CompareExchange(ref _current, null, session);
}

/// <summary>A running in-process profile. Dispose (or Stop) writes the files.</summary>
/// <remarks>
/// A profiler must not break the app: Stop, Dispose and DisposeAsync never throw. A profile that could not be made or
/// written is not at its path; an older file there is deleted, so it is not taken for this recording, and where the OS
/// refuses that too, <see cref="PprofOutput.StaleFileError"/> says so. The others are still written. Each failure is
/// reported on stderr and in the <see cref="PprofResult"/> that Stop and StopAsync return: check it, not whether the
/// file exists. Relative paths are made absolute at the start.
/// </remarks>
public sealed class PprofSession : IDisposable, IAsyncDisposable
{
    private readonly ProfileRecording _recording;
    private readonly (ProfileKind Kind, string Path)[] _targets;
    private readonly EventHandler _onProcessExit;
    private Task<PprofResult>? _stopping;
    private readonly Lock _lock = new();

    internal PprofSession(ProfileRecording recording, (ProfileKind Kind, string Path)[] targets)
    {
        _recording = recording;
        _targets = targets;
        // Safety net that Go does not have: an Environment.Exit or a return without Dispose still writes the files.
        _onProcessExit = (_, _) => Stop();
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
    }

    /// <summary>The files this session writes, as full paths (fixed at the start).</summary>
    public IReadOnlyList<string> Paths => _targets.Select(t => t.Path).ToArray();

    /// <summary>Stops recording and writes the files. Never throws; the result tells which files were written.</summary>
    public Task<PprofResult> StopAsync()
    {
        lock (_lock)
        {
            return _stopping ??= StopCoreAsync();
        }
    }

    /// <inheritdoc cref="StopAsync"/>
    public PprofResult Stop() => StopAsync().GetAwaiter().GetResult();

    public void Dispose() => Stop();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task<PprofResult> StopCoreAsync()
    {
        AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
        try
        {
            IReadOnlyDictionary<ProfileKind, Proto.ProfileBuilder> profiles;
            IReadOnlyDictionary<ProfileKind, Exception> errors;
            try
            {
                (profiles, errors) = await _recording.StopPartialAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                profiles = new Dictionary<ProfileKind, Proto.ProfileBuilder>();
                errors = _targets.ToDictionary(t => t.Kind, _ => e);
            }
            var outputs = new List<PprofOutput>(_targets.Length);
            foreach (var (kind, path) in _targets)
            {
                Exception? error;
                Exception? stale = null;
                RecordingQuality? quality;
                if (profiles.TryGetValue(kind, out var profile))
                {
                    (error, stale) = Write(profile, path);
                    quality = profile.Quality;
                }
                else
                {
                    error = errors.GetValueOrDefault(kind) ?? new InvalidOperationException($"the {kind.ToString().ToLowerInvariant()} profile was not recorded.");
                    quality = (error as ProfileDataLostException)?.Quality;
                    stale = DeleteStale(path);
                }
                outputs.Add(new PprofOutput(kind, path, error, quality, stale));
                if (error is not null) Report($"dotnet-pprof: could not write the {kind.ToString().ToLowerInvariant()} profile to {path}: {error.GetType().Name}: {error.Message}");
                if (stale is not null)
                    Report($"dotnet-pprof: {path} is a file of an earlier recording, not of this one: it could not be deleted ({stale.GetType().Name}: {stale.Message})");
                else if (quality is { Level: QualityLevel.Degraded })
                    Report($"dotnet-pprof: the {kind.ToString().ToLowerInvariant()} profile {path} is degraded: " +
                        string.Join("; ", quality.Issues.Where(i => i.Degrades).Select(i => i.Message)));
            }
            return new PprofResult(outputs);
        }
        catch (Exception e)
        {
            // Not expected; the contract holds anyway.
            Report($"dotnet-pprof: could not stop the profile: {e.GetType().Name}: {e.Message}");
            return new PprofResult(_targets.Select(t => new PprofOutput(t.Kind, t.Path, e)).ToArray());
        }
        finally
        {
            Pprof.Clear(this);
        }
    }

    /// <summary>
    /// Writes the profile to a temporary file next to <paramref name="path"/> (a full path) and moves it there, so the
    /// path holds either the whole new profile or no file of this recording, never a cut one. On a failure the file of
    /// an earlier recording is deleted; the second result is why that failed too (the OS can refuse it, for example
    /// while another process has the file open on Windows).
    /// </summary>
    private static (Exception? Error, Exception? Stale) Write(Proto.ProfileBuilder profile, string path)
    {
        string? temp = null;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                profile.WriteGzip(file);
            File.Move(temp, path, overwrite: true);
            temp = null;
            return (null, null);
        }
        catch (Exception e)
        {
            if (temp is not null) TryDelete(temp);
            return (e, DeleteStale(path));
        }
    }

    /// <summary>Deletes the file of an earlier recording at <paramref name="path"/>; null when none is left.</summary>
    private static Exception? DeleteStale(string path) => File.Exists(path) ? TryDelete(path) : null;

    private static Exception? TryDelete(string path)
    {
        try { File.Delete(path); return null; }
        catch (IOException e) { return e; }
        catch (UnauthorizedAccessException e) { return e; }
    }

    private static void Report(string message)
    {
        try { Console.Error.WriteLine(message); }
        catch { /* stderr may be gone too (process exit) */ }
    }
}

/// <summary>What <see cref="PprofSession.Stop"/> did: one entry per requested profile, in the order of <see cref="PprofOptions"/>.</summary>
public sealed class PprofResult
{
    internal PprofResult(IReadOnlyList<PprofOutput> outputs) => Outputs = outputs;

    public IReadOnlyList<PprofOutput> Outputs { get; }

    /// <summary>True when every requested profile was written.</summary>
    public bool Succeeded => Outputs.All(o => o.Error is null);

    /// <summary>True when every requested profile was written and nothing is known to be off in any of them (<see cref="QualityLevel.Ok"/>).</summary>
    public bool AllOk => Outputs.All(o => o.Written && o.Quality?.Level == QualityLevel.Ok);
}

/// <summary>One requested profile and whether it was written.</summary>
public sealed class PprofOutput
{
    internal PprofOutput(ProfileKind kind, string path, Exception? error, RecordingQuality? quality = null, Exception? staleFileError = null) =>
        (Kind, Path, Error, Quality, StaleFileError) = (kind, path, error, quality, staleFileError);

    public ProfileKind Kind { get; }

    /// <summary>The full path of the profile (a relative path is resolved at the start).</summary>
    public string Path { get; }

    /// <summary>
    /// Why the profile was not written; null when it was. A profile not written is not at <see cref="Path"/>: a file
    /// of an earlier recording there is deleted, unless <see cref="StaleFileError"/> says that failed.
    /// </summary>
    public Exception? Error { get; }

    /// <summary>
    /// Set when the profile was not written and a file of an earlier recording at <see cref="Path"/> could not be
    /// deleted either (the OS refused it): that file is not from this recording. Null otherwise.
    /// </summary>
    public Exception? StaleFileError { get; }

    public bool Written => Error is null;

    /// <summary>
    /// How far the profile can be trusted: its source, duration, samples, loss and issues (the same as its comments).
    /// Also set for a profile refused because too much was lost (<see cref="ProfileDataLostException"/>); null when
    /// nothing was recorded for it, for example when its conversion failed.
    /// </summary>
    public RecordingQuality? Quality { get; }
}
