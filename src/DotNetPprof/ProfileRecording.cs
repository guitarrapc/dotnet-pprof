using System.Diagnostics;
using System.Runtime.CompilerServices;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>
/// One recording behind every entry point (Pprof.Start, the endpoints, the diagnoser). It picks the
/// source of each profile kind, so the API is the same under JIT and NativeAOT:
/// <list type="bullet">
/// <item>JIT: EventPipe for every kind (the CPU profile from the OS sampler with <see cref="CpuSampler.Os"/>).</item>
/// <item>NativeAOT: the CPU profile from the OS sampler, the wall profile from the SampleProfiler read with
/// our own nettrace reader. Allocs, mutex and heap are refused at the start: in .NET 10 the AOT runtime
/// records those events without call stacks.</item>
/// </list>
/// </summary>
internal sealed class ProfileRecording
{
    // Same idea as Go: one profile at a time per process, a second start fails at once.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly NativeCpuRecording? _native;
    private readonly EventPipeRecording? _eventPipe;
    private readonly AotWallRecording? _aotWall;
    private readonly SemaphoreSlim? _gate;
    private readonly DateTimeOffset _start;
    private readonly Stopwatch _sw;
    private int _stopped;

    private ProfileRecording(NativeCpuRecording? native, EventPipeRecording? eventPipe, AotWallRecording? aotWall, SemaphoreSlim? gate, DateTimeOffset start, Stopwatch sw)
    {
        _aotWall = aotWall;
        _native = native;
        _eventPipe = eventPipe;
        _gate = gate;
        _start = start;
        _sw = sw;
    }

    /// <summary>
    /// Starts recording the current process, or the process <paramref name="processId"/> (for example the
    /// process BenchmarkDotNet starts for a benchmark). For the current process only one recording runs
    /// at a time: a second start throws <see cref="ProfilerBusyException"/>.
    /// </summary>
    public static ProfileRecording Start(IReadOnlyCollection<ProfileKind> kinds, int? processId = null, CpuSampler cpuSampler = CpuSampler.Auto)
    {
        if (kinds.Count == 0) throw new ArgumentException("At least one profile kind is required.", nameof(kinds));
        var pid = processId ?? Environment.ProcessId;
        var inProcess = pid == Environment.ProcessId;
        var distinct = kinds.Distinct().ToArray();

        // A feature switch: NativeAOT compiles only this branch, so TraceEvent is trimmed away.
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            var refused = distinct.Where(k => k is not (ProfileKind.Cpu or ProfileKind.Wall)).ToArray();
            if (refused.Length > 0)
                throw new ProfilerUnavailableException(
                    $"under NativeAOT only the cpu and wall profiles are available; {string.Join(", ", refused).ToLowerInvariant()} " +
                    "need allocation, contention or GC events with call stacks, which the .NET 10 NativeAOT runtime does not record.");
            if (cpuSampler == CpuSampler.Runtime)
                throw new ProfilerUnavailableException("under NativeAOT the cpu profile comes from the OS sampler; CpuSampler.Runtime needs JIT.");
            if (!inProcess)
                throw new NotSupportedException("Under NativeAOT only the current process can be recorded.");
            var cpu = distinct.Contains(ProfileKind.Cpu);
            var wall = distinct.Contains(ProfileKind.Wall);
            return StartGated(inProcess, () =>
            {
                var native = cpu ? NativeCpuRecording.Start() : null;
                try { return (native, null, wall ? AotWallRecording.Start() : null); }
                catch { native?.Abort(); throw; }
            });
        }

        var osCpu = distinct.Contains(ProfileKind.Cpu) && cpuSampler == CpuSampler.Os;
        if (osCpu && !inProcess)
            throw new NotSupportedException("The OS CPU sampler records the current process only.");
        var eventPipeKinds = distinct.Where(k => !(osCpu && k == ProfileKind.Cpu)).ToArray();
        return StartGated(inProcess, () =>
        {
            var native = osCpu ? NativeCpuRecording.Start() : null;
            try
            {
                var eventPipe = eventPipeKinds.Length > 0 ? EventPipeRecording.Start(eventPipeKinds, pid) : null;
                return (native, eventPipe, null);
            }
            catch
            {
                native?.Abort();
                throw;
            }
        });
    }

    private static ProfileRecording StartGated(bool inProcess, Func<(NativeCpuRecording?, EventPipeRecording?, AotWallRecording?)> start)
    {
        var gate = inProcess ? Gate : null;
        if (gate is not null && !gate.Wait(0)) throw new ProfilerBusyException("profiling is already in use");
        try
        {
            var sw = Stopwatch.StartNew();
            var startTime = DateTimeOffset.UtcNow;
            var (native, eventPipe, aotWall) = start();
            return new ProfileRecording(native, eventPipe, aotWall, gate, startTime, sw);
        }
        catch
        {
            gate?.Release();
            throw;
        }
    }

    /// <summary>Stops every part and converts what was recorded. Returns one profile per requested kind.</summary>
    public async Task<IReadOnlyDictionary<ProfileKind, ProfileBuilder>> StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            throw new InvalidOperationException("The recording is already stopped.");
        try
        {
            // Stop both parts even when one fails, so no session is left running.
            ProfileBuilder? cpu = null;
            Exception? nativeError = null;
            if (_native is not null)
            {
                try
                {
                    cpu = await Task.Run(_native.Stop).ConfigureAwait(false);
                    cpu.SetTime(_start, _sw.Elapsed);
                }
                catch (Exception e) { nativeError = e; }
            }
            var result = new Dictionary<ProfileKind, ProfileBuilder>();
            if (_eventPipe is not null)
                foreach (var (kind, profile) in await _eventPipe.StopAsync().ConfigureAwait(false))
                    result[kind] = profile;
            if (_aotWall is not null)
            {
                var wall = await _aotWall.StopAsync().ConfigureAwait(false);
                wall.SetTime(_start, _sw.Elapsed);
                result[ProfileKind.Wall] = wall;
            }
            if (nativeError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(nativeError);
            if (cpu is not null) result[ProfileKind.Cpu] = cpu;
            return result;
        }
        finally
        {
            _gate?.Release();
        }
    }
}
