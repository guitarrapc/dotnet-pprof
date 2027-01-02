using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>
/// One recording behind every entry point (Pprof.Start, the endpoints, the diagnoser). It picks the
/// source of each profile kind, so the API is the same under JIT and NativeAOT:
/// <list type="bullet">
/// <item>JIT: the CPU profile from the OS sampler (Linux, macOS, Windows x64; the current process); where it cannot run, from
/// EventPipe, marked approximate. EventPipe (TraceEvent) for wall, allocs, mutex and heap.</item>
/// <item>NativeAOT: the CPU profile from the OS sampler, the wall profile from the SampleProfiler read with
/// our own nettrace reader. Allocs, mutex and heap are refused at the start: in .NET 10 the AOT runtime
/// records those events without call stacks.</item>
/// <item>Both: the block (off-CPU) profile from the OS (perf_event context switches).</item>
/// </list>
/// </summary>
internal sealed class ProfileRecording
{
    // Same idea as Go: one profile at a time per process, a second start fails at once.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly NativeRecording? _native;
    private readonly HashSet<ProfileKind> _nativeKinds;
    private readonly EventPipeRecording? _eventPipe;
    private readonly AotWallRecording? _aotWall;
    private readonly string? _cpuFallback;
    private readonly string? _wallFallback;
    private string? _linesMissing;
    private SemaphoreSlim? _gate; // null once released
    private readonly DateTimeOffset _startTime;
    private readonly long _start;
    private int _stopped;

    private ProfileRecording(Parts parts, SemaphoreSlim? gate)
    {
        _native = parts.Native;
        _nativeKinds = parts.NativeKinds;
        _eventPipe = parts.EventPipe;
        _aotWall = parts.AotWall;
        _cpuFallback = parts.CpuFallback;
        _wallFallback = parts.WallFallback;
        _linesMissing = parts.LinesMissing;
        _gate = gate;
        // Every part runs now: the recording begins here. What the samplers saw before is the start of the others.
        _start = Stopwatch.GetTimestamp();
        if (_native is not null) _start = _native.OpenWindow(_start);
        _startTime = DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(_start);
        _eventPipe?.OpenWindow();
    }

    /// <summary>What a recording is made of; filled as each part starts, so a failure can stop the started ones.</summary>
    private sealed class Parts
    {
        /// <summary>The OS samplers, and the kinds they make (cpu, block, wall).</summary>
        public NativeRecording? Native { get; set; }
        public HashSet<ProfileKind> NativeKinds { get; } = [];
        public EventPipeRecording? EventPipe { get; set; }
        public AotWallRecording? AotWall { get; set; }
        /// <summary>Why the CPU profile comes from the runtime's sampler although the OS one was wanted (CpuSampler.Auto).</summary>
        public string? CpuFallback { get; set; }
        /// <summary>Why the wall profile comes from the runtime's sampler although the OS one was tried.</summary>
        public string? WallFallback { get; set; }
        /// <summary>Why the OS-sampled profiles have no source lines of JIT code, when they have none.</summary>
        public string? LinesMissing { get; set; }

        public void Abort()
        {
            Native?.Dispose();
            // An EventPipe or AOT wall part is always started last, so nothing else is running here.
        }
    }

    /// <summary>
    /// Starts recording the current process, or the process <paramref name="processId"/> (the
    /// profiler looking at itself from outside, benchmarks/DotNetPprof.Benchmarks). For the current process only one recording runs
    /// at a time: a second start throws <see cref="ProfilerBusyException"/>.
    /// </summary>
    public static ProfileRecording Start(IReadOnlyCollection<ProfileKind> kinds, int? processId = null, CpuSampler cpuSampler = CpuSampler.Auto)
    {
        if (kinds.Count == 0) throw new ArgumentException("At least one profile kind is required.", nameof(kinds));
        var pid = processId ?? Environment.ProcessId;
        var inProcess = pid == Environment.ProcessId;
        var distinct = kinds.Distinct().ToArray();
        var block = distinct.Contains(ProfileKind.Block);
        if (block && !inProcess)
            throw new NotSupportedException("The block profile samples the current process only.");

        // A feature switch: NativeAOT compiles only this branch, so TraceEvent is trimmed away.
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            var refused = distinct.Where(k => k is ProfileKind.Allocs or ProfileKind.Mutex or ProfileKind.Heap).ToArray();
            if (refused.Length > 0)
                throw new ProfilerUnavailableException(
                    $"under NativeAOT the cpu, wall and block profiles are available; {string.Join(", ", refused).ToLowerInvariant()} " +
                    "need allocation, contention or GC events with call stacks, which the .NET 10 NativeAOT runtime does not record." +
                    (refused.Contains(ProfileKind.Mutex) ? " For where threads wait (locks included), use the block profile." : ""));
            if (cpuSampler == CpuSampler.Runtime)
                throw new ProfilerUnavailableException("under NativeAOT the cpu profile comes from the OS sampler; CpuSampler.Runtime needs JIT.");
            if (!inProcess)
                throw new NotSupportedException("Under NativeAOT only the current process can be recorded.");
            var wall = distinct.Contains(ProfileKind.Wall);
            return StartGated(inProcess, distinct.Contains(ProfileKind.Cpu), block, wall, parts =>
            {
                if (wall && !parts.NativeKinds.Contains(ProfileKind.Wall)) parts.AotWall = AotWallRecording.Start();
            });
        }

        // Under JIT too the CPU profile comes from the OS by default: it counts real CPU time. The runtime's
        // SampleProfiler counts a thread as on CPU while it runs managed code, also while it is preempted.
        var wantCpu = distinct.Contains(ProfileKind.Cpu);
        if (wantCpu && cpuSampler == CpuSampler.Os && !inProcess)
            throw new NotSupportedException("The OS CPU sampler records the current process only.");
        string? fallback = null;
        if (wantCpu && cpuSampler == CpuSampler.Auto)
            fallback = !inProcess ? "the OS sampler records the current process only"
                : NativeRecording.CpuUnavailable;
        var osCpu = wantCpu && (cpuSampler == CpuSampler.Os || (cpuSampler == CpuSampler.Auto && fallback is null));
        // The wall profile from the OS too (the runtime's SampleProfiler suspends every thread each millisecond),
        // where perf_event allows the context switches; otherwise from the runtime.
        var osWall = distinct.Contains(ProfileKind.Wall) && inProcess && OperatingSystem.IsLinux();
        return StartGated(inProcess, osCpu, block, osWall, parts =>
        {
            var eventPipeKinds = distinct.Where(k => !parts.NativeKinds.Contains(k) && k is not ProfileKind.Block).ToArray();
            // OS-sampled profiles under JIT take their source lines from the JIT's events: a session runs for them
            // too (with no kinds of its own if need be). Without it the profiles are still right, without lines.
            if (eventPipeKinds.Length > 0)
            {
                try { parts.EventPipe = EventPipeRecording.Start(eventPipeKinds, pid); }
                catch (ProfilerUnavailableException e) when (parts.CpuFallback is not null)
                {
                    // Neither source works: say why for both, the OS one has the fix that needs no diagnostics port.
                    throw new ProfilerUnavailableException($"{e.Message.TrimEnd('.')}. The OS sampler cannot be used either: {parts.CpuFallback}", e);
                }
            }
            else if (parts.Native is not null)
            {
                try { parts.EventPipe = EventPipeRecording.Start([], pid); }
                catch (ProfilerUnavailableException e) when (!parts.Native.NamesFromEvents) { parts.LinesMissing = e.Message; }
            }
        }, cpuFallback: fallback, allowCpuFallback: cpuSampler == CpuSampler.Auto);
    }

    private static ProfileRecording StartGated(bool inProcess, bool osCpu, bool block, bool osWall,
        Action<Parts> startRuntimePart,
        string? cpuFallback = null, bool allowCpuFallback = false)
    {
        var gate = inProcess ? Gate : null;
        if (gate is not null && !gate.Wait(0)) throw new ProfilerBusyException("profiling is already in use");
        var parts = new Parts();
        try
        {
            parts.CpuFallback = cpuFallback;
            if (osCpu || block || osWall)
            {
                // Under NativeAOT the wall profile can come from the runtime instead: a missing OS is no error for it.
                NativeRecording native;
                try { native = NativeRecording.Create(cpu: osCpu); }
                catch (ProfilerUnavailableException e) when (!block && (!osCpu || allowCpuFallback))
                {
                    if (osCpu) parts.CpuFallback = e.Message;
                    if (osWall) parts.WallFallback = e.Message;
                    native = null!;
                }
                if (native is not null)
                {
                    parts.Native = native;
                    if (osCpu || osWall)
                    {
                        try
                        {
                            native.StartCpu();
                            if (osCpu) parts.NativeKinds.Add(ProfileKind.Cpu);
                        }
                        catch (ProfilerUnavailableException e) when (!osCpu || allowCpuFallback)
                        {
                            // CpuSampler.Auto under JIT: the runtime's sampler instead, and the profile says so.
                            if (osCpu) parts.CpuFallback = e.Message;
                            if (osWall) parts.WallFallback = e.Message;
                        }
                    }
                    var wallFromOs = osWall && native.HasCpu;
                    if (block || wallFromOs)
                    {
                        try
                        {
                            native.StartSwitches(wall: wallFromOs);
                            if (block) parts.NativeKinds.Add(ProfileKind.Block);
                            if (native.HasWall) parts.NativeKinds.Add(ProfileKind.Wall);
                        }
                        catch (ProfilerUnavailableException e) when (!block)
                        {
                            // Context switches need kernel.perf_event_paranoid 1 or lower: the wall profile comes from the runtime then.
                            parts.WallFallback = e.Message;
                        }
                    }
                    if (parts.NativeKinds.Count == 0)
                    {
                        native.Dispose();
                        parts.Native = null;
                    }
                    else native.TakeStacks();
                }
            }
            startRuntimePart(parts);
            return new ProfileRecording(parts, gate);
        }
        catch
        {
            parts.Abort();
            gate?.Release();
            throw;
        }
    }

    /// <summary>
    /// The recording ends now, at the time that this returns: for who then stops it on another thread (<see cref="StopPartial"/>).
    /// </summary>
    public long CloseWindow() => _native?.CloseWindow() ?? Stopwatch.GetTimestamp();

    /// <summary>Stops every part and converts what was recorded. Returns one profile per requested kind.</summary>
    public Task<IReadOnlyDictionary<ProfileKind, ProfileBuilder>> StopAsync()
    {
        var stop = CloseWindow();
        _eventPipe?.CloseWindow();
        return ProfilerThreads.Run("dotnet-pprof stop", () =>
        {
            var (profiles, errors) = StopPartial(stop);
            if (errors.Count > 0) ExceptionDispatchInfo.Throw(errors.Values.First());
            return profiles;
        });
    }

    /// <summary>
    /// Stops every part and releases it without making any profile: no full GC (heap), no symbols, no conversion.
    /// For a recording whose result nobody reads (the request was cancelled, the start failed). Never throws.
    /// </summary>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try
        {
            try { _native?.Dispose(); } catch { /* released as far as it goes */ }
            if (_aotWall is not null)
            {
                try { _aotWall.Abort(); } catch { }
            }
            if (_eventPipe is not null)
            {
                try { _eventPipe.Abort(); } catch { }
            }
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Lets the next recording start. Once per recording: more calls do nothing.</summary>
    public void Release() => Interlocked.Exchange(ref _gate, null)?.Release();

    /// <summary><see cref="Abort"/> on a thread of its own.</summary>
    public Task AbortAsync() => ProfilerThreads.Run("dotnet-pprof stop", () => { Abort(); return true; });

    /// <summary>
    /// Stops every part and converts what was recorded: the profiles that could be made, and the error of each
    /// kind that could not (it is missing from the profiles). Every part is stopped and released, also when one fails.
    /// </summary>
    /// <remarks>It uses no thread pool thread, and neither may what it calls (<see cref="ProfilerThreads.Run"/>).</remarks>
    /// <param name="stop">The end of the recording, as <see cref="CloseWindow"/> returned it (a <see cref="Stopwatch"/> timestamp).</param>
    /// <param name="release">
    /// False when the caller still has to put the profiles in their place (files): the next recording cannot start
    /// before the caller's <see cref="Release"/>, which it must call however this ends.
    /// </param>
    public (IReadOnlyDictionary<ProfileKind, ProfileBuilder> Profiles, IReadOnlyDictionary<ProfileKind, Exception> Errors) StopPartial(long stop, bool release = true)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            throw new InvalidOperationException("The recording is already stopped.");
        // The recording ends where its window was closed: what the samplers record while they stop is left out.
        var window = new RecordingWindow(_startTime, _start, stop);
        try
        {
            var result = new Dictionary<ProfileKind, ProfileBuilder>();
            var errors = new Dictionary<ProfileKind, Exception>();
            // The OS samplers stop first, so the end of the EventPipe session (its rundown) is not in their profiles.
            var nativeStopped = false;
            if (_native is not null)
            {
                try
                {
                    _native.StopSampling();
                    nativeStopped = true;
                }
                catch (Exception e)
                {
                    foreach (var kind in _nativeKinds) errors.TryAdd(kind, e);
                    _native.Dispose();
                }
            }
            // Every sampler stops before any conversion: a conversion must not slow the end of another part.
            Exception? aotWallError = null;
            if (_aotWall is not null)
            {
                try { _aotWall.StopRecording(); }
                catch (Exception e) { aotWallError = e; }
            }
            IReadOnlyDictionary<ProfileKind, ProfileBuilder> eventPipeProfiles = new Dictionary<ProfileKind, ProfileBuilder>();
            if (_eventPipe is not null)
            {
                try
                {
                    _eventPipe.KeepNames = _native?.NamesFromEvents == true;
                    (eventPipeProfiles, var failed) = _eventPipe.Stop(window);
                    foreach (var (kind, e) in failed) errors.TryAdd(kind, e);
                }
                catch (Exception e)
                {
                    // The OS-sampled profiles go on without what the trace has for them: see AddMissing.
                    _linesMissing = e.Message;
                    foreach (var kind in _eventPipe.Kinds) errors.TryAdd(kind, e);
                }
            }
            if (nativeStopped)
            {
                try
                {
                    foreach (var kind in _nativeKinds)
                    {
                        try
                        {
                            var profile = _native!.Convert(kind, _eventPipe?.Lines);
                            profile.SetTime(window.StartTime, window.Duration);
                            if (kind == ProfileKind.Cpu) profile.NoteLittleCpu();
                            if (MissingFromTrace(_native.NamesFromEvents, _linesMissing, _eventPipe?.NamesIncomplete) is { } missing) profile.AddIssue(missing);
                            result[kind] = profile;
                        }
                        catch (ProfileDataLostException e)
                        {
                            if (e.Quality is not null) e.Quality.Duration = window.Duration;
                            errors.TryAdd(kind, e);
                        }
                        catch (Exception e) { errors.TryAdd(kind, e); }
                    }
                }
                finally { _native!.Dispose(); }
            }
            foreach (var (kind, profile) in eventPipeProfiles)
            {
                // The better profile can be had: this says why it was not, and the fix.
                if (kind == ProfileKind.Cpu && _cpuFallback is not null)
                    profile.AddIssue(QualityIssueKind.SamplerFallback, "cpu from the .NET runtime's SampleProfiler, because " + _cpuFallback.TrimEnd('.') +
                        ". Native code has no frames of its own in it.", degrades: true);
                if (kind == ProfileKind.Wall && _wallFallback is not null)
                    profile.AddIssue(QualityIssueKind.SamplerFallback, WallFallbackMessage(_wallFallback), degrades: true);
                result[kind] = profile;
            }
            if (_aotWall is not null)
            {
                // A failed wall profile must not take the cpu and block profiles with it.
                if (aotWallError is not null) errors.TryAdd(ProfileKind.Wall, aotWallError);
                else
                {
                    try
                    {
                        var wall = _aotWall.Convert(window);
                        wall.SetTime(window.StartTime, window.Duration);
                        if (_wallFallback is not null) wall.AddIssue(QualityIssueKind.SamplerFallback, WallFallbackMessage(_wallFallback), degrades: true);
                        result[ProfileKind.Wall] = wall;
                    }
                    catch (Exception e) { errors.TryAdd(ProfileKind.Wall, e); }
                }
            }
            return (result, errors);
        }
        finally
        {
            if (release) Release();
        }
    }

    /// <summary>
    /// What an OS-sampled profile lacks from the runtime's trace. Source lines are a bonus. The names of the methods are
    /// not: where they come from the trace too (Windows), a profile without them does not say what the app did.
    /// </summary>
    internal static QualityIssue? MissingFromTrace(bool names, string? error, QualityIssue? incomplete) =>
        !names ? error is null ? null : new(QualityIssueKind.SourceLinesMissing, "no source lines for JIT code: " + error, degrades: false)
        : error is null ? incomplete
        : new(QualityIssueKind.NamesMissing,
            $"no .NET method has its name or source line, because the runtime's events could not be read ({error.TrimEnd('.')}): each shows as its library or [generated code]. Record again", degrades: true);

    private static string WallFallbackMessage(string reason) =>
        "wall from the .NET runtime's SampleProfiler, because the OS sampler could not run: " + reason.TrimEnd('.') +
        ". It has the managed threads only (native threads are missing), each at its last managed frame.";
}
