using System.Diagnostics;
using System.Diagnostics.Tracing;
using DotNetPprof.Proto;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace DotNetPprof;

/// <summary>
/// One EventPipe session on the current process. It records the events for one or more profile kinds,
/// and on stop it converts the same trace into one pprof profile per kind.
/// </summary>
internal sealed class ProfileRecording
{
    // Same idea as Go: one profile at a time, a second start fails at once.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private const string RuntimeProvider = ProfileConverter.RuntimeProvider;
    private const string SampleProfilerProvider = ProfileConverter.SampleProfilerProvider;

    // ClrTraceEventParser.Keywords
    private const long KwGC = 0x1;
    private const long KwLoader = 0x8;
    private const long KwJit = 0x10;
    private const long KwContention = 0x4000;
    private const long KwJittedMethodILToNativeMap = 0x20000;
    private const long KwGCHeapSurvivalAndMovement = 0x400000;
    // Keywords dotnet-trace uses for its cpu-sampling profile.
    private const long KwDotnetTraceDefault = 0x14C14FCCBD;

    private readonly ProfileKind[] _kinds;
    private readonly EventPipeSession _session;
    private readonly FileStream _file;
    private readonly Task _copy;
    private readonly string _nettrace;
    private readonly DateTimeOffset _start;
    private readonly Stopwatch _sw;
    private readonly TimeSpan _startCost;
    private readonly SemaphoreSlim? _gate;
    private readonly bool _inProcess;
    private int _stopped;

    private ProfileRecording(ProfileKind[] kinds, EventPipeSession session, FileStream file, string nettrace, DateTimeOffset start, Stopwatch sw, SemaphoreSlim? gate)
    {
        _gate = gate;
        _inProcess = gate is not null;
        _kinds = kinds;
        _session = session;
        _file = file;
        _nettrace = nettrace;
        _start = start;
        _sw = sw;
        _startCost = sw.Elapsed;
        _copy = session.EventStream.CopyToAsync(file, CancellationToken.None);
    }

    /// <summary>
    /// Starts recording the current process, or the process <paramref name="processId"/> (for example the
    /// process BenchmarkDotNet starts for a benchmark). For the current process only one recording runs
    /// at a time: a second start throws <see cref="ProfilerBusyException"/>.
    /// </summary>
    public static ProfileRecording Start(IReadOnlyCollection<ProfileKind> kinds, int? processId = null)
    {
        if (kinds.Count == 0) throw new ArgumentException("At least one profile kind is required.", nameof(kinds));
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
        {
            // NativeAOT: the trace is converted with TraceEvent's TraceLog, which needs reflection that AOT removes,
            // and the AOT runtime gives no method names (no rundown). Fail at the start, not after the recording.
            const string message = "the EventPipe profiles (cpu, wall, allocs, mutex, heap) do not work in a NativeAOT app yet. " +
                "For CPU, use NativePprof.StartCpuProfile (Linux, perf_event).";
            throw new ProfilerUnavailableException(message, new PlatformNotSupportedException(message));
        }
        var pid = processId ?? Environment.ProcessId;
        var gate = pid == Environment.ProcessId ? Gate : null;
        if (gate is null && kinds.Contains(ProfileKind.Heap))
            throw new NotSupportedException("The heap profile needs a full GC at the end of the recording, so it works only in-process.");
        if (gate is not null && !gate.Wait(0)) throw new ProfilerBusyException("profiling is already in use");

        var sw = Stopwatch.StartNew();
        var start = DateTimeOffset.UtcNow;
        var nettrace = Path.Combine(Path.GetTempPath(), $"dotnet-pprof-{pid}-{Guid.NewGuid():N}.nettrace");
        EventPipeSession? session = null;
        try
        {
            try
            {
                session = new DiagnosticsClient(pid)
                    .StartEventPipeSession(Providers(kinds), requestRundown: true, circularBufferMB: 256);
            }
            catch (ServerNotAvailableException e)
            {
                throw new ProfilerUnavailableException(
                    $"the .NET diagnostics port of process {pid} is not available. " +
                    "Check that DOTNET_EnableDiagnostics is not 0 and that the temp directory " +
                    $"({Path.GetTempPath()}) is writable (for a read-only root filesystem, mount a writable /tmp).", e);
            }
            var file = File.Create(nettrace);
            return new ProfileRecording(kinds.Distinct().ToArray(), session, file, nettrace, start, sw, gate);
        }
        catch
        {
            session?.Dispose();
            TryDelete(nettrace);
            gate?.Release();
            throw;
        }
    }

    /// <summary>Stops the session and converts the trace. Returns one profile per requested kind.</summary>
    public async Task<IReadOnlyDictionary<ProfileKind, ProfileBuilder>> StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            throw new InvalidOperationException("The recording is already stopped.");

        string? etlx = null;
        try
        {
            var stopBegin = _sw.Elapsed;
            var degraded = false;
            try
            {
                if (_inProcess && _kinds.Contains(ProfileKind.Heap))
                {
                    // The heap profile counts what survives this full, blocking GC: its survival events
                    // tell which sampled allocations are still alive.
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                }
                await _session.StopAsync(CancellationToken.None);
                await _copy;
            }
            catch (ServerNotAvailableException)
            {
                // At process exit (Environment.Exit, end of Main without Dispose) the runtime has already
                // closed its diagnostics port: the session cannot be stopped, so no rundown happens.
                // Keep what was recorded so far; methods compiled before the start may stay unnamed.
                degraded = true;
                await Task.WhenAny(_copy, Task.Delay(TimeSpan.FromSeconds(2)));
            }
            await _file.FlushAsync();
            await _file.DisposeAsync();
            _session.Dispose();
            var tRecorded = _sw.Elapsed;
            var elapsed = DateTimeOffset.UtcNow - _start;

            return await Task.Run(() =>
            {
                var nettraceBytes = new FileInfo(_nettrace).Length;
                etlx = TraceLog.CreateFromEventPipeDataFile(_nettrace);
                var tEtlx = _sw.Elapsed;
                using var log = new TraceLog(etlx);

                var result = new Dictionary<ProfileKind, ProfileBuilder>();
                var lines = new SourceLines(_nettrace);
                foreach (var kind in _kinds)
                    result[kind] = ProfileConverter.Convert(kind, log, lines);
                var tConverted = _sw.Elapsed;

                // Timings make the cost of a profile visible to whoever reads it (the pprof header).
                var timings =
                    $"dotnet-pprof timings: start={_startCost.TotalMilliseconds:0}ms record={tRecorded.TotalMilliseconds:0}ms " +
                    $"(stop={(tRecorded - stopBegin).TotalMilliseconds:0}ms) etlx={(tEtlx - tRecorded).TotalMilliseconds:0}ms " +
                    $"convert={(tConverted - tEtlx).TotalMilliseconds:0}ms nettrace={nettraceBytes / 1024}KB events={log.EventCount}";
                foreach (var b in result.Values)
                {
                    b.SetTime(_start, elapsed);
                    b.AddComment(timings);
                    if (degraded)
                        b.AddComment("dotnet-pprof: WARNING stopped at process exit without rundown; the end may be cut and some methods unnamed");
                }
                return (IReadOnlyDictionary<ProfileKind, ProfileBuilder>)result;
            });
        }
        finally
        {
            TryDelete(_nettrace);
            if (etlx is not null) TryDelete(etlx);
            _gate?.Release();
        }
    }

    /// <summary>One provider list for all kinds: each provider at the widest level and the union of keywords.</summary>
    private static EventPipeProvider[] Providers(IEnumerable<ProfileKind> kinds)
    {
        var level = EventLevel.Informational;
        long keywords = KwLoader | KwJit | KwJittedMethodILToNativeMap; // the IL map gives source lines
        var sampleProfiler = false;
        foreach (var kind in kinds)
        {
            switch (kind)
            {
                case ProfileKind.Cpu or ProfileKind.Wall:
                    sampleProfiler = true;
                    keywords |= KwDotnetTraceDefault;
                    break;
                case ProfileKind.Allocs:
                    // AllocationTick is a Verbose event of the GC keyword.
                    level = EventLevel.Verbose;
                    keywords |= KwGC;
                    break;
                case ProfileKind.Mutex:
                    keywords |= KwContention;
                    break;
                case ProfileKind.Heap:
                    // AllocationTick (with the object address) and the GC events that say which objects survived or moved.
                    level = EventLevel.Verbose;
                    keywords |= KwGC | KwGCHeapSurvivalAndMovement;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kinds), kind, null);
            }
        }

        var providers = new List<EventPipeProvider> { new(RuntimeProvider, level, keywords) };
        if (sampleProfiler) providers.Add(new(SampleProfilerProvider, EventLevel.Informational));
        return providers.ToArray();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
