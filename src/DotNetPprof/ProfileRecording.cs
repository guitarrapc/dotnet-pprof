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
/// <item>JIT: EventPipe (TraceEvent) for cpu, wall, allocs, mutex and heap; the CPU profile from the OS sampler
/// with <see cref="CpuSampler.Os"/>.</item>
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

    private readonly List<(ProfileKind Kind, NativeRecording Recording)> _native;
    private readonly EventPipeRecording? _eventPipe;
    private readonly AotWallRecording? _aotWall;
    private readonly SemaphoreSlim? _gate;
    private readonly DateTimeOffset _start;
    private readonly Stopwatch _sw;
    private int _stopped;

    private ProfileRecording(Parts parts, SemaphoreSlim? gate, DateTimeOffset start, Stopwatch sw)
    {
        _native = parts.Native;
        _eventPipe = parts.EventPipe;
        _aotWall = parts.AotWall;
        _gate = gate;
        _start = start;
        _sw = sw;
    }

    /// <summary>What a recording is made of; filled as each part starts, so a failure can stop the started ones.</summary>
    private sealed class Parts
    {
        public List<(ProfileKind Kind, NativeRecording Recording)> Native { get; } = [];
        public EventPipeRecording? EventPipe { get; set; }
        public AotWallRecording? AotWall { get; set; }

        public void Abort()
        {
            foreach (var (_, r) in Native) r.Abort();
            // An EventPipe or AOT wall part is always started last, so nothing else is running here.
        }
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
            return StartGated(inProcess, distinct.Contains(ProfileKind.Cpu), block, parts =>
            {
                if (wall) parts.AotWall = AotWallRecording.Start();
            });
        }

        var osCpu = distinct.Contains(ProfileKind.Cpu) && cpuSampler == CpuSampler.Os;
        if (osCpu && !inProcess)
            throw new NotSupportedException("The OS CPU sampler records the current process only.");
        var eventPipeKinds = distinct.Where(k => !(osCpu && k == ProfileKind.Cpu) && k != ProfileKind.Block).ToArray();
        return StartGated(inProcess, osCpu, block, parts =>
        {
            if (eventPipeKinds.Length > 0) parts.EventPipe = EventPipeRecording.Start(eventPipeKinds, pid);
        });
    }

    private static ProfileRecording StartGated(bool inProcess, bool osCpu, bool block, Action<Parts> startRuntimePart)
    {
        var gate = inProcess ? Gate : null;
        if (gate is not null && !gate.Wait(0)) throw new ProfilerBusyException("profiling is already in use");
        var parts = new Parts();
        try
        {
            var sw = Stopwatch.StartNew();
            var startTime = DateTimeOffset.UtcNow;
            if (osCpu) parts.Native.Add((ProfileKind.Cpu, NativeRecording.Start(PerfMode.Cpu)));
            if (block) parts.Native.Add((ProfileKind.Block, NativeRecording.Start(PerfMode.OffCpu)));
            startRuntimePart(parts);
            return new ProfileRecording(parts, gate, startTime, sw);
        }
        catch
        {
            parts.Abort();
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
            // Stop every part even when one fails, so no session is left running.
            var result = new Dictionary<ProfileKind, ProfileBuilder>();
            Exception? error = null;
            foreach (var (kind, recording) in _native)
            {
                try
                {
                    var profile = await Task.Run(recording.Stop).ConfigureAwait(false);
                    profile.SetTime(_start, _sw.Elapsed);
                    result[kind] = profile;
                }
                catch (Exception e) { error ??= e; }
            }
            if (_eventPipe is not null)
                foreach (var (kind, profile) in await _eventPipe.StopAsync().ConfigureAwait(false))
                    result[kind] = profile;
            if (_aotWall is not null)
            {
                var wall = await _aotWall.StopAsync().ConfigureAwait(false);
                wall.SetTime(_start, _sw.Elapsed);
                result[ProfileKind.Wall] = wall;
            }
            if (error is not null) ExceptionDispatchInfo.Throw(error);
            return result;
        }
        finally
        {
            _gate?.Release();
        }
    }
}
