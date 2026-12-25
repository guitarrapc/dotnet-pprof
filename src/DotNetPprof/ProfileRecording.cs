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
/// <item>JIT: the CPU profile from the OS sampler (Linux, the current process); where it cannot run, from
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

    /// <summary>Where OS-sampled profiles save the machine code of functions without a file (<see cref="PprofOptions.CodeDirectory"/>).</summary>
    internal string? CodeDirectory { get; set; }
    private readonly string? _cpuFallback;
    private readonly string? _wallFallback;
    private string? _linesMissing;
    private SemaphoreSlim? _gate; // null once released
    private readonly DateTimeOffset _startTime;
    private readonly long _start;
    private int _stopped;

    /// <summary>
    /// The recording is of a BenchmarkDotNet benchmark: its cpu and wall profiles are degraded whatever was measured,
    /// because a benchmark is made of the short functions that the runtime's sampler places badly.
    /// </summary>
    public bool Benchmark { get; set; }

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
        _startTime = DateTimeOffset.UtcNow;
        _start = Stopwatch.GetTimestamp();
        _native?.OpenWindow(_start);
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
    /// Starts recording the current process, or the process <paramref name="processId"/> (for example the
    /// process BenchmarkDotNet starts for a benchmark). For the current process only one recording runs
    /// at a time: a second start throws <see cref="ProfilerBusyException"/>.
    /// </summary>
    public static ProfileRecording Start(IReadOnlyCollection<ProfileKind> kinds, int? processId = null, CpuSampler cpuSampler = CpuSampler.Auto,
        Native.Sampling.Linux.PerfEventSpec? perfEvent = null)
    {
        if (kinds.Count == 0) throw new ArgumentException("At least one profile kind is required.", nameof(kinds));
        var pid = processId ?? Environment.ProcessId;
        var inProcess = pid == Environment.ProcessId;
        var distinct = kinds.Distinct().ToArray();
        var block = distinct.Contains(ProfileKind.Block);
        if (block && !inProcess)
            throw new NotSupportedException("The block profile samples the current process only.");
        if (distinct.Contains(ProfileKind.Event) != (perfEvent is not null))
            throw new ArgumentException("The event profile needs its event (PprofOptions.Event).", nameof(kinds));
        if (perfEvent is not null && !inProcess)
            throw new NotSupportedException("The event profile samples the current process only.");
        if (perfEvent is not null && !OperatingSystem.IsLinux())
            throw new ProfilerUnavailableException("the event profile (perf events) is available on Linux only for now.");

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
            return StartGated(inProcess, distinct.Contains(ProfileKind.Cpu), block, wall, perfEvent, parts =>
            {
                if (wall && !parts.NativeKinds.Contains(ProfileKind.Wall)) parts.AotWall = AotWallRecording.Start();
            });
        }

        // Under JIT too the CPU profile comes from the OS by default: it counts real CPU time. The runtime's
        // SampleProfiler counts a thread as on CPU while it runs managed code, also while it is preempted.
        var wantCpu = distinct.Contains(ProfileKind.Cpu);
        if (wantCpu && cpuSampler == CpuSampler.Os && !inProcess)
            throw new NotSupportedException("The OS CPU sampler records the current process only.");
        // The Windows sampler stops threads of the app, and it is new: it runs only where it is asked for
        // (CpuSampler.Os). Auto is the runtime's sampler there, and that is no fallback.
        var onRequest = OperatingSystem.IsWindows();
        string? fallback = null;
        if (wantCpu && cpuSampler == CpuSampler.Auto && !onRequest)
            fallback = !inProcess ? "the OS sampler records the current process only"
                : NativeRecording.CpuUnavailable;
        var osCpu = wantCpu && (cpuSampler == CpuSampler.Os || (cpuSampler == CpuSampler.Auto && fallback is null && !onRequest));
        // The wall profile from the OS too (the runtime's SampleProfiler suspends every thread each millisecond),
        // where perf_event allows the context switches; otherwise from the runtime.
        var osWall = distinct.Contains(ProfileKind.Wall) && inProcess && OperatingSystem.IsLinux();
        return StartGated(inProcess, osCpu, block, osWall, perfEvent, parts =>
        {
            var eventPipeKinds = distinct.Where(k => !parts.NativeKinds.Contains(k) && k is not (ProfileKind.Block or ProfileKind.Event)).ToArray();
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

    private static ProfileRecording StartGated(bool inProcess, bool osCpu, bool block, bool osWall, Native.Sampling.Linux.PerfEventSpec? perfEvent,
        Action<Parts> startRuntimePart,
        string? cpuFallback = null, bool allowCpuFallback = false)
    {
        var gate = inProcess ? Gate : null;
        if (gate is not null && !gate.Wait(0)) throw new ProfilerBusyException("profiling is already in use");
        var parts = new Parts();
        try
        {
            parts.CpuFallback = cpuFallback;
            if (osCpu || block || osWall || perfEvent is not null)
            {
                // Under NativeAOT the wall profile can come from the runtime instead: a missing OS is no error for it.
                NativeRecording native;
                try { native = NativeRecording.Create(cpu: osCpu); }
                catch (ProfilerUnavailableException e) when (!block && perfEvent is null && (!osCpu || allowCpuFallback))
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
                    if (perfEvent is not null)
                    {
                        native.StartEvent(perfEvent);
                        parts.NativeKinds.Add(ProfileKind.Event);
                    }
                    if (parts.NativeKinds.Count == 0)
                    {
                        native.Dispose();
                        parts.Native = null;
                    }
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

    /// <summary>Stops every part and converts what was recorded. Returns one profile per requested kind.</summary>
    public Task<IReadOnlyDictionary<ProfileKind, ProfileBuilder>> StopAsync()
    {
        var stop = Stopwatch.GetTimestamp();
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
    /// <param name="stop">When the stop was asked for (a <see cref="Stopwatch"/> timestamp): the recording ends there.</param>
    /// <param name="release">
    /// False when the caller still has to put the profiles in their place (files): the next recording cannot start
    /// before the caller's <see cref="Release"/>, which it must call however this ends.
    /// </param>
    public (IReadOnlyDictionary<ProfileKind, ProfileBuilder> Profiles, IReadOnlyDictionary<ProfileKind, Exception> Errors) StopPartial(long stop, bool release = true)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            throw new InvalidOperationException("The recording is already stopped.");
        // The recording ends when the stop is asked for: what the samplers record while they stop is left out.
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
                    _native.StopSampling(window.Stop);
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
                    (eventPipeProfiles, var failed) = _eventPipe.Stop(window);
                    foreach (var (kind, e) in failed) errors.TryAdd(kind, e);
                }
                catch (Exception e) when (_eventPipe.LinesOnly) { _linesMissing = e.Message; } // only the source lines are missing then
                catch (Exception e)
                {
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
                            var profile = _native!.Convert(kind, _eventPipe?.Lines, CodeDirectory);
                            profile.SetTime(window.StartTime, window.Duration);
                            if (_linesMissing is not null)
                                profile.AddIssue(QualityIssueKind.SourceLinesMissing, "no source lines for JIT code: " + _linesMissing, degrades: false);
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
                // Not what was asked for, and it can be had: so degraded also where the OS's CPU time makes the amounts
                // right (RuntimeSampler says what is left). A profile that could only come from this sampler is not.
                if (kind == ProfileKind.Cpu && _cpuFallback is not null)
                    profile.AddIssue(QualityIssueKind.SamplerFallback, "cpu from the .NET runtime's SampleProfiler, because " + _cpuFallback.TrimEnd('.') +
                        ". Native code has no frames of its own in it, and short functions can be misplaced.", degrades: true);
                if (kind == ProfileKind.Wall && _wallFallback is not null)
                    profile.AddIssue(QualityIssueKind.SamplerFallback, WallFallbackMessage(_wallFallback), degrades: true);
                if (Benchmark && (kind is ProfileKind.Cpu or ProfileKind.Wall)) RuntimeSamplerNote.AddBenchmark(profile);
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
                        var wall = _aotWall.Convert(window, CodeDirectory);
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

    private static string WallFallbackMessage(string reason) =>
        "wall from the .NET runtime's SampleProfiler, because the OS sampler could not run: " + reason.TrimEnd('.') +
        ". It has the managed threads only (native threads are missing), each at its last managed frame.";
}
