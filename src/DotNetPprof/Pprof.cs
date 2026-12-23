using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
        // Two profiles in one file: the second would replace the first, without a word. The paths can differ and still
        // be one file, through a link to a directory. (What only the file system can tell shows when they are written.)
        var shared = targets.GroupBy(t => OutputPath.Resolve(t.Path), OutputPath.Comparer).FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
            throw new ArgumentException(
                $"The {string.Join(" and ", shared.Select(t => t.Kind.ToString().ToLowerInvariant()))} profiles have the same path ({string.Join(" and ", shared.Select(t => t.Path).Distinct())}" +
                (shared.Any(t => t.Path != shared.Key) ? $", which is {shared.Key}" : "") + "): " +
                "each needs its own file.", nameof(options));

        // Every option is checked before the recording starts: a bad one must not leave a recording running that no
        // Stop can reach, holding the profiler for the rest of the process (DP-APP-SAFE).
        var perfEvent = options.Event is { } e ? Native.Sampling.Linux.PerfEvents.Parse(e.Name, e.Period) : null;
        var codeDirectory = options.CodeDirectory is { } code ? System.IO.Path.GetFullPath(code) : null;
        var recording = ProfileRecording.Start(targets.Select(t => t.Kind).ToArray(), cpuSampler: options.CpuSampler, perfEvent: perfEvent);
        try
        {
            recording.CodeDirectory = codeDirectory;
            // Before the session: its wait for a signal comes before the session's own work on ProcessExit.
            TerminationSignals.Watch();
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

    /// <summary>The session that records or writes its files, null when there is none.</summary>
    internal static PprofSession? Current => _current;

    internal static void Clear(PprofSession session) => Interlocked.CompareExchange(ref _current, null, session);
}

/// <summary>A running in-process profile. Dispose (or Stop) writes the files.</summary>
/// <remarks>
/// A profiler must not break the app: Stop, Dispose and DisposeAsync never throw. A profile that could not be made or
/// written is not at its path; an older file there is deleted, so it is not taken for this recording, and where the OS
/// refuses that too, <see cref="PprofOutput.StaleFileError"/> says so. The others are still written. Each failure is
/// reported on stderr and in the <see cref="PprofResult"/> that Stop and StopAsync return: check it, not whether the
/// file exists. Relative paths are made absolute at the start.
/// <para>Ctrl+C (SIGINT), SIGTERM and SIGHUP (a closed terminal) end the recording and write the files too, and then end
/// the process as they do without the profiler. An app that cancels the signal to shut down by itself (Console.CancelKeyPress, the generic host)
/// keeps recording through its shutdown when its handler was registered after the first <see cref="Pprof.Start(PprofOptions)"/>.
/// .NET calls a handler registered before it later: the recording ends at the signal and the files are written, then
/// that handler runs. So start the profile first.</para>
/// </remarks>
public sealed class PprofSession : IDisposable, IAsyncDisposable
{
    private readonly ProfileRecording _recording;
    private readonly (ProfileKind Kind, string Path)[] _targets;
    private readonly EventHandler _onProcessExit;
    private int _signalled;
    private int _announced;
    private int _stopping;
    private StrongBox<int>? _exitCode; // at the start of the exit
    private volatile int _exitThread; // the thread that ends the process, once it waits for the files
    // Set when the files are in place (or failed), before the messages about them.
    private readonly TaskCompletionSource<PprofResult> _files = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Set after those messages, or when stderr did not take them in time.
    private readonly TaskCompletionSource<PprofResult> _reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Set last: what the callers of Stop wait for.
    private readonly TaskCompletionSource<PprofResult> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PprofSession(ProfileRecording recording, (ProfileKind Kind, string Path)[] targets)
    {
        _recording = recording;
        _targets = targets;
        // Safety net that Go does not have: an Environment.Exit or a return without Dispose still writes the files.
        _onProcessExit = (_, _) =>
        {
            // Writing the files takes a while, and Main can return in it: the runtime then takes its result as the exit
            // code, instead of the one given to Environment.Exit. Without the profiler the process would have ended before.
            // (NativeAOT raises ProcessExit again for that return, on the thread of Main: the first code counts.)
            Interlocked.CompareExchange(ref _exitCode, new StrongBox<int>(Environment.ExitCode), null);
            _exitThread = Environment.CurrentManagedThreadId;
            StopBeforeExit(null);
            Environment.ExitCode = _exitCode!.Value;
        };
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
    }

    /// <summary>
    /// A signal that no handler has cancelled so far (<see cref="TerminationSignals"/>): writes the files, because the
    /// process may end after it.
    /// </summary>
    internal void OnSignal(PosixSignal signal)
    {
        // The second signal does not wait for the files: Ctrl+C twice always ends the process. A SIGHUP is not counted:
        // nobody typed it, and a closed terminal often sends two, one from the kernel and one from the shell.
        if (signal != PosixSignal.SIGHUP && Interlocked.Exchange(ref _signalled, 1) != 0) return;
        StopBeforeExit(signal);
    }

    /// <summary>
    /// Writes the files before the process ends (<paramref name="signal"/>, or ProcessExit when null). The stop needs no
    /// thread pool, which may be blocked, and a stderr that blocks (a full pipe nobody reads) must not keep the process
    /// from ending: the messages have their own thread, and the wait for them has an end.
    /// </summary>
    private void StopBeforeExit(PosixSignal? signal)
    {
        StartStop();
        var messages = signal is null || Interlocked.Exchange(ref _announced, 1) != 0 ? null : ProfilerThreads.Run("dotnet-pprof exit", () =>
        {
            // Windows delivers a second signal only after the handler of the first returned.
            Report($"dotnet-pprof: {signal}: the recording ends here, writing the profiles" + (OperatingSystem.IsWindows() || signal == PosixSignal.SIGHUP ? "" : " (send it again to quit without them)"));
            foreach (var output in _files.Task.GetAwaiter().GetResult().Outputs.Where(o => o.Written)) Report($"dotnet-pprof: wrote {output.Path}");
            return true;
        });
        _files.Task.Wait();
        var clock = Stopwatch.StartNew();
        messages?.Wait(MessageTimeout);
        // The stop itself reports the failed and degraded profiles.
        if (MessageTimeout - clock.Elapsed is var left && left > TimeSpan.Zero) _reported.Task.Wait(left);
    }

    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The files this session writes, as full paths (fixed at the start).</summary>
    public IReadOnlyList<string> Paths => _targets.Select(t => t.Path).ToArray();

    /// <summary>Stops recording and writes the files. Never throws; the result tells which files were written.</summary>
    public Task<PprofResult> StopAsync()
    {
        StartStop();
        // A ProcessExit handler of the app, after ours: the exit waits for it.
        return _exitThread == Environment.CurrentManagedThreadId ? _reported.Task : _stopped.Task;
    }

    private void StartStop()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        var stop = Stopwatch.GetTimestamp();
        ProfilerThreads.Run("dotnet-pprof stop", () => { StopCore(stop); return true; });
    }

    /// <inheritdoc cref="StopAsync"/>
    public PprofResult Stop() => StopAsync().GetAwaiter().GetResult();

    public void Dispose() => Stop();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void StopCore(long stop)
    {
        // The recording stays the only one until its files are in place: a later one could otherwise write the same
        // path first, and have its profile replaced (or deleted as stale) by this older one.
        PprofResult result;
        try { result = StopAndWrite(stop); }
        catch (Exception e)
        {
            // Not expected; the contract holds anyway.
            result = new PprofResult(_targets.Select(t => new PprofOutput(t.Kind, t.Path, e)).ToArray());
        }
        finally
        {
            Pprof.Clear(this);
            _recording.Release();
            // Only now: a process that exits while this stop runs waits for it, and has its files.
            AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
        }
        _files.SetResult(result);
        // After the release, and on a thread of their own: a stderr that blocks (a full pipe nobody reads) keeps neither
        // the profiler busy nor a caller of Stop waiting, which may be a ProcessExit handler of the app.
        var messages = result.Outputs.SelectMany(Messages).ToArray();
        if (messages.Length > 0)
            ProfilerThreads.Run("dotnet-pprof report", () => { foreach (var message in messages) Report(message); return true; }).Wait(MessageTimeout);
        _reported.SetResult(result);
        // When the process is ending, the caller waited for the same files as the exit, and is often Main: it would return
        // at the same moment as the exit goes on, and its result could become the exit code. So the exit goes first.
        if (_exitThread != 0) Thread.Sleep(TimeSpan.FromSeconds(1));
        _stopped.SetResult(result);
    }

    private PprofResult StopAndWrite(long stop)
    {
        IReadOnlyDictionary<ProfileKind, Proto.ProfileBuilder> profiles;
        IReadOnlyDictionary<ProfileKind, Exception> errors;
        try
        {
            (profiles, errors) = _recording.StopPartial(stop, release: false);
        }
        catch (Exception e)
        {
            profiles = new Dictionary<ProfileKind, Proto.ProfileBuilder>();
            errors = _targets.ToDictionary(t => t.Kind, _ => e);
        }
        var outputs = new PprofOutput[_targets.Length];
        // First the files of earlier recordings go, for the profiles that were not made: nothing of this one is written
        // yet, so no path can lead to it.
        for (var i = 0; i < _targets.Length; i++)
        {
            var (kind, path) = _targets[i];
            if (profiles.ContainsKey(kind)) continue;
            var error = errors.GetValueOrDefault(kind) ?? new InvalidOperationException($"the {kind.ToString().ToLowerInvariant()} profile was not recorded.");
            outputs[i] = new PprofOutput(kind, path, error, (error as ProfileDataLostException)?.Quality, ProfileFile.DeleteStale(path));
        }
        var written = new List<string>(_targets.Length);
        for (var i = 0; i < _targets.Length; i++)
        {
            var (kind, path) = _targets[i];
            if (!profiles.TryGetValue(kind, out var profile)) continue;
            var (error, stale) = ProfileFile.Write(profile, path, written);
            if (error is null) written.Add(path);
            outputs[i] = new PprofOutput(kind, path, error, profile.Quality, stale);
        }
        return new PprofResult(outputs);
    }

    /// <summary>What stderr has to say about an output: nothing when it was written and is not degraded.</summary>
    private static IEnumerable<string> Messages(PprofOutput output)
    {
        var kind = output.Kind.ToString().ToLowerInvariant();
        if (output.Error is { } error) yield return $"dotnet-pprof: could not write the {kind} profile to {output.Path}: {error.GetType().Name}: {error.Message}";
        if (output.StaleFileError is { } stale)
            yield return $"dotnet-pprof: {output.Path} is a file of an earlier recording, not of this one: it could not be deleted ({stale.GetType().Name}: {stale.Message})";
        else if (output.Quality is { Level: QualityLevel.Degraded } quality)
            yield return $"dotnet-pprof: the {kind} profile {output.Path} is degraded: " +
                string.Join("; ", quality.Issues.Where(i => i.Degrades).Select(i => i.Message));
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
