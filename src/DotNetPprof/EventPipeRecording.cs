using System.Diagnostics;
using System.Diagnostics.Tracing;
using DotNetPprof.EventPipe;
using DotNetPprof.Proto;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace DotNetPprof;

/// <summary>
/// One EventPipe session on a process. It records the events for one or more profile kinds,
/// and on stop it converts the same trace into one pprof profile per kind.
/// Not used under NativeAOT: TraceEvent's TraceLog needs reflection that AOT removes.
/// </summary>
internal sealed class EventPipeRecording
{
    private const string RuntimeProvider = ProfileConverter.RuntimeProvider;
    private const string SampleProfilerProvider = ProfileConverter.SampleProfilerProvider;

    // ClrTraceEventParser.Keywords
    private const long KwGC = 0x1;
    private const long KwLoader = 0x8;
    private const long KwJit = 0x10;
    private const long KwContention = 0x4000;
    private const long KwJittedMethodILToNativeMap = 0x20000;
    private const long KwGCHeapSurvivalAndMovement = 0x400000;
    private const long KwAllocationSampling = 0x80000000000; // .NET 10: randomized allocation sampling
    // Keywords dotnet-trace uses for its cpu-sampling profile.
    private const long KwDotnetTraceDefault = 0x14C14FCCBD;

    private readonly ProfileKind[] _kinds;
    private readonly RuntimeSession _session;
    private readonly FileStream _file;
    private readonly TraceCopy _copy;
    private readonly ProfilerThreadWatch? _ownThreads; // null: another process, which has other threads, maybe with the same ids
    private readonly string _nettrace;
    private readonly TimeSpan _startCost;
    private readonly bool _inProcess;
    private int _stopped;
    private readonly ThreadCpuLog? _cpu;

    private EventPipeRecording(ProfileKind[] kinds, RuntimeSession session, FileStream file, string nettrace, TimeSpan startCost, bool inProcess, ThreadCpuLog? cpu)
    {
        _inProcess = inProcess;
        _kinds = kinds;
        _session = session;
        _file = file;
        _nettrace = nettrace;
        _startCost = startCost;
        _ownThreads = inProcess ? ProfilerThreads.Watch() : null;
        try { _copy = new TraceCopy(session.EventStream, file); }
        catch
        {
            _ownThreads?.Dispose();
            throw;
        }
        _cpu = cpu;
        _cpu?.Begin();
    }

    /// <summary>
    /// Starts recording the process <paramref name="pid"/>: the current one, or another one to
    /// look at the profiler from outside (benchmarks/DotNetPprof.Benchmarks). <see cref="ProfileRecording"/> keeps it to one at a time.
    /// </summary>
    /// <remarks>
    /// With no kinds it records only the JIT's method and IL-to-native map events (and the rundown), for
    /// <see cref="Lines"/>: the source lines of OS-sampled profiles under JIT.
    /// </remarks>
    public static EventPipeRecording Start(IReadOnlyCollection<ProfileKind> kinds, int pid)
    {
        var inProcess = pid == Environment.ProcessId;
        if (!inProcess && kinds.Contains(ProfileKind.Heap))
            throw new NotSupportedException("The heap profile needs a full GC at the end of the recording, so it works only in-process.");

        var sw = Stopwatch.StartNew();
        var nettrace = Path.Combine(Path.GetTempPath(), $"dotnet-pprof-{pid}-{Guid.NewGuid():N}.nettrace");
        RuntimeSession? session = null;
        FileStream? file = null;
        ThreadCpuLog? cpu = null;
        try
        {
            // Before the session, to know which threads the runtime starts for it.
            if (kinds.Contains(ProfileKind.Cpu)) cpu = ThreadCpuLog.Prepare(pid);
            try
            {
                session = RuntimeClient.StartSession(pid, Providers(kinds), requestRundown: true, bufferMB: TestBufferMB ?? 256);
            }
            catch (ServerNotAvailableException e)
            {
                throw new ProfilerUnavailableException(
                    $"the .NET diagnostics port of process {pid} is not available. " +
                    "Check that DOTNET_EnableDiagnostics is not 0 and that the temp directory " +
                    $"({Path.GetTempPath()}) is writable (for a read-only root filesystem, mount a writable /tmp).", e);
            }
            // No buffer: a full disk shows at the write, not when the file is closed.
            file = new FileStream(nettrace, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
            return new EventPipeRecording(kinds.Distinct().ToArray(), session, file, nettrace, sw.Elapsed, inProcess, cpu);
        }
        catch
        {
            cpu?.Stop();
            file?.Dispose();
            session?.Dispose();
            TryDelete(nettrace);
            throw;
        }
    }

    /// <summary>Tests only: replaces ProfileConverter.Convert, to make one kind fail.</summary>
    internal static Func<ProfileKind, TraceLog, SourceLines, RecordingWindow, ProfileBuilder>? ConvertHook;

    /// <summary>Tests only: runs after the full GC of the heap profile, while the session still records.</summary>
    internal static Action? AfterFullGcHook;

    /// <summary>Tests only: runs right before the session is stopped; what it throws stands for the runtime's failure.</summary>
    internal static Action? StopHook;

    /// <summary>Set before <see cref="Stop"/> when an OS-sampled profile takes the names of the methods from the trace.</summary>
    public bool KeepNames { get; set; }

    /// <summary>
    /// After <see cref="Stop"/>: what kept the runtime from naming all its methods in the trace, or null. A profile whose
    /// names come from the trace (<see cref="Native.NativeRecording.NamesFromEvents"/>) has to say it.
    /// </summary>
    public QualityIssue? NamesIncomplete { get; private set; }

    /// <summary>Tests only: the size of the runtime's event buffer, to make it drop events.</summary>
    internal static int? TestBufferMB;

    /// <summary>The source lines of the JIT code seen in the trace, set by <see cref="Stop"/>.</summary>
    public SourceLines? Lines { get; private set; }

    /// <summary>The profile kinds this session records.</summary>
    public IReadOnlyList<ProfileKind> Kinds => _kinds;

    /// <summary>Recording only for <see cref="Lines"/>, no profile of its own.</summary>
    public bool LinesOnly => _kinds.Length == 0;

    /// <summary>The recording's window begins now: the CPU time that the threads used before is not the profile's.</summary>
    public void OpenWindow() => _cpu?.Restart();

    /// <summary>The recording's window ends now: the CPU time that the threads use from here on is not the profile's.</summary>
    public void CloseWindow() => _cpu?.Stop();

    /// <summary>
    /// Stops the session and converts the trace: one profile per requested kind, and the error of each kind whose
    /// conversion failed (it is missing from the profiles; the others are still made). It throws only when the trace
    /// itself cannot be read, which every kind needs.
    /// </summary>
    /// <param name="window">
    /// The time the profiles cover. The session records past its end (the runtime needs a moment to stop, and the heap
    /// profile's full GC comes after it), and those events are left out of the values.
    /// </param>
    public (IReadOnlyDictionary<ProfileKind, ProfileBuilder> Profiles, IReadOnlyDictionary<ProfileKind, Exception> Errors) Stop(RecordingWindow window)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            throw new InvalidOperationException("The recording is already stopped.");

        string? etlx = null;
        try
        {
            var sw = Stopwatch.StartNew();
            var degraded = false;
            _cpu?.Stop(); // its last reading, unless CloseWindow took it
            // The file and the session are released however the stop ends: a file left open could not be deleted
            // on Windows, and a session left running keeps the runtime writing events.
            try
            {
                try
                {
                    if (_inProcess && _kinds.Contains(ProfileKind.Heap))
                    {
                        // The heap profile counts what survives this full, blocking GC: its survival events
                        // tell which sampled allocations are still alive.
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                        AfterFullGcHook?.Invoke();
                    }
                    // Nothing here is asynchronous: the thread pool may run nothing (ProfilerThreads.Run).
                    StopHook?.Invoke();
                    _session.Stop();
                    _copy.Completion.GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is ServerNotAvailableException or TimeoutException)
                {
                    // At process exit (Environment.Exit, end of Main without Dispose) the runtime has already
                    // closed its diagnostics port: the session cannot be stopped, so no rundown happens.
                    // Keep what was recorded so far; methods compiled before the start may stay unnamed.
                    degraded = true;
                    _copy.WaitForEnd(TimeSpan.FromSeconds(2));
                    if (_copy.WriteError is { } error) throw error;
                }
                _file.Flush();
            }
            finally
            {
                // After a failed stop the copy may still run: ending the session ends its stream, and the copy with it.
                _session.Dispose();
                _copy.WaitForEnd(TimeSpan.FromSeconds(2));
                _copy.Dispose();
                _file.Dispose();
            }
            var tStopped = sw.Elapsed;

            if (_kinds.Length == 0)
            {
                Lines = new SourceLines(_nettrace, cutOff: degraded, names: KeepNames);
                NamesIncomplete = KeepNames ? Incomplete(degraded, EventPipeLoss.Read(_nettrace, RecordingWindow.All)) : null;
                return ((IReadOnlyDictionary<ProfileKind, ProfileBuilder>)new Dictionary<ProfileKind, ProfileBuilder>(),
                    (IReadOnlyDictionary<ProfileKind, Exception>)new Dictionary<ProfileKind, Exception>());
            }
            var nettraceBytes = new FileInfo(_nettrace).Length;
            etlx = TraceLog.CreateFromEventPipeDataFile(_nettrace);
            var tEtlx = sw.Elapsed;
            using var log = new TraceLog(etlx);
            // The trace has its times in the ticks of its own clock, which is Stopwatch's on every OS (its header says the frequency).
            var counted = NettraceReader.ReadQpcFrequency(_nettrace) == Stopwatch.Frequency ? window : RecordingWindow.All;

            var result = new Dictionary<ProfileKind, ProfileBuilder>();
            var errors = new Dictionary<ProfileKind, Exception>();
            var lines = Lines = new SourceLines(_nettrace, cutOff: degraded, names: KeepNames);
            var own = _ownThreads?.Threads ?? [];
            if (counted != window) own = [.. own.Select(t => new ProfilerThread(t.Id, long.MinValue))]; // times of another clock: by the id alone
            // One failed conversion must not take the other profiles of the same trace with it.
            foreach (var kind in _kinds)
            {
                try { result[kind] = ConvertHook is { } hook ? hook(kind, log, lines, counted) : ProfileConverter.Convert(kind, log, lines, counted, kind == ProfileKind.Cpu && counted == window ? _cpu : null, own); }
                catch (Exception e) { errors[kind] = e; }
            }
            var loss = EventPipeLoss.Read(_nettrace, counted);
            // Code can be freed, and its name lost, after the window as well.
            if (KeepNames) NamesIncomplete = Incomplete(degraded, EventPipeLoss.Read(_nettrace, RecordingWindow.All));
            // The heap profile also reads the full GC that follows the recording, to the end of the trace.
            var heapLoss = result.ContainsKey(ProfileKind.Heap) ? EventPipeLoss.Read(_nettrace, counted with { Stop = long.MaxValue }) : loss;
            var tConverted = sw.Elapsed;

            // Timings make the cost of a profile visible to whoever reads it (the pprof header).
            var timings =
                $"dotnet-pprof timings: start={_startCost.TotalMilliseconds:0}ms record={window.Duration.TotalMilliseconds:0}ms " +
                $"stop={tStopped.TotalMilliseconds:0}ms etlx={(tEtlx - tStopped).TotalMilliseconds:0}ms " +
                $"convert={(tConverted - tEtlx).TotalMilliseconds:0}ms nettrace={nettraceBytes / 1024}KB events={log.EventCount}";
            foreach (var (kind, b) in result)
            {
                (kind == ProfileKind.Heap ? heapLoss : loss).AddTo(b, kind);
                loss.AddNamesTo(b);
                b.SetTime(window.StartTime, window.Duration);
                if (kind == ProfileKind.Cpu) b.NoteLittleCpu();
                b.AddComment(timings);
                if (degraded)
                    b.AddIssue(QualityIssueKind.NoRundown, "stopped at process exit without rundown; the end may be cut and some methods unnamed",
                        degrades: true, "dotnet-pprof: WARNING ");
            }
            return ((IReadOnlyDictionary<ProfileKind, ProfileBuilder>)result, (IReadOnlyDictionary<ProfileKind, Exception>)errors);
        }
        finally
        {
            _ownThreads?.Dispose();
            TryDelete(_nettrace);
            if (etlx is not null) TryDelete(etlx);
        }
    }

    internal static QualityIssue? Incomplete(bool noRundown, EventPipeLoss loss) =>
        noRundown || !loss.Complete ? new(QualityIssueKind.NoRundown,
            "stopped at process exit, when the runtime no longer names its methods: .NET methods show as their library or [generated code]. " +
            "Stop the recording before the process ends to have their names", degrades: true)
        : loss.LostRundown > 0 ? new(QualityIssueKind.NamesMissing,
            $"the .NET runtime dropped {loss.LostRundown} of the events that name its methods (its event buffer was full): such a method shows as its library or [generated code]", degrades: true)
        // The trace does not say which events. With its unload event a freed method loses its name, and where its memory was
        // used again its time is under the name of the later method, with nothing in the profile to tell it by.
        : loss.Lost > 0 ? new(QualityIssueKind.NamesMissing,
            $"the .NET runtime dropped at least {loss.Lost} events (its event buffer was full), and the names of methods that were freed during the recording (dynamic methods, unloaded assemblies) can be among them: " +
            "the time of such a method then shows as [generated code], or under the name of a later one. Code that stays is not affected", degrades: true)
        : null;

    /// <summary>
    /// Ends the session and deletes its trace without converting it: no full GC (heap), no ETLX, no profile.
    /// Nothing happens when the recording is already stopped.
    /// </summary>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _cpu?.Stop();
        try
        {
            try { _session.Stop(); }
            catch (Exception e) when (e is ServerNotAvailableException or TimeoutException) { /* at process exit: the session ends with the process */ }
        }
        finally
        {
            _session.Dispose();
            _copy.WaitForEnd(TimeSpan.FromSeconds(2));
            _copy.Dispose();
            _file.Dispose();
            _ownThreads?.Dispose();
            TryDelete(_nettrace);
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
                    // AllocationSampled: a random sample of the objects, Informational.
                    keywords |= KwAllocationSampling;
                    break;
                case ProfileKind.Mutex:
                    keywords |= KwContention;
                    break;
                case ProfileKind.Heap:
                    // AllocationSampled (with the object address) and the GC events that say which objects survived or moved.
                    keywords |= KwAllocationSampling | KwGC | KwGCHeapSurvivalAndMovement;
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
