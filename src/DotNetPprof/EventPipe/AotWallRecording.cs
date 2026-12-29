using System.Diagnostics.Tracing;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.EventPipe;

/// <summary>
/// The wall clock profile of a NativeAOT app: the runtime's SampleProfiler, read with our own nettrace reader
/// (no TraceEvent), and its raw addresses named from the ELF symbols of the app.
/// The AOT SampleProfiler marks every sample "External", so running and waiting threads are not told apart:
/// it is a wall clock profile only. Runtime events (allocations, contention) carry no stack under NativeAOT
/// in .NET 10, so they cannot give profiles this way.
/// </summary>
internal sealed class AotWallRecording
{
    private const string SampleProfilerProvider = "Microsoft-DotNETCore-SampleProfiler";
    private const long SampleIntervalNanos = 1_000_000; // SampleProfiler samples every 1 ms

    private readonly RuntimeSession _session;
    // On disk, as the traces of JIT apps: a long recording of many threads would take gigabytes of the app's memory.
    private readonly FileStream _trace;
    private readonly TraceCopy _copy;
    private readonly ProfilerThreadWatch _ownThreads;
    private readonly LinuxSymbolizer _symbolizer;

    private AotWallRecording(RuntimeSession session, FileStream trace, LinuxSymbolizer symbolizer)
    {
        _trace = trace;
        _session = session;
        _symbolizer = symbolizer;
        _ownThreads = ProfilerThreads.Watch();
        try { _copy = new TraceCopy(session.EventStream, _trace); }
        catch
        {
            _ownThreads.Dispose();
            throw;
        }
    }

    public static AotWallRecording Start()
    {
        if (!OperatingSystem.IsLinux())
            throw new ProfilerUnavailableException("under NativeAOT the wall profile needs Linux for now (it names addresses from ELF symbols).");
        var symbolizer = new LinuxSymbolizer();
        symbolizer.Snapshot();
        RuntimeSession session;
        try
        {
            session = RuntimeClient.StartSession(Environment.ProcessId,
                [new EventPipeProvider(SampleProfilerProvider, EventLevel.Informational)], requestRundown: false, bufferMB: 256);
        }
        catch (ServerNotAvailableException e)
        {
            throw new ProfilerUnavailableException(
                "the .NET diagnostics port is not available, so the wall profile cannot start. A NativeAOT app needs " +
                "<EventSourceSupport>true</EventSourceSupport> (the DotNetPprof package sets it unless the project turns it off), " +
                $"DOTNET_EnableDiagnostics not 0, and a writable temp directory ({Path.GetTempPath()}).", e);
        }
        FileStream? trace = null;
        try
        {
            trace = new FileStream(Path.Combine(Path.GetTempPath(), $"dotnet-pprof-{Environment.ProcessId}-{Guid.NewGuid():N}.nettrace"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 0, FileOptions.DeleteOnClose);
            return new AotWallRecording(session, trace, symbolizer);
        }
        catch
        {
            trace?.Dispose();
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Stops the recording only. The conversion (<see cref="Convert"/>) runs after every sampler has stopped, so
    /// it is not in this profile, and the conversion of the others is not either.
    /// </summary>
    public void StopRecording()
    {
        _symbolizer.Snapshot();
        try
        {
            _session.Stop();
            _copy.Completion.GetAwaiter().GetResult();
        }
        catch
        {
            Release(); // no profile will be made
            throw;
        }
        finally
        {
            // Released also when the stop fails, so no session is left running.
            _session.Dispose();
            _copy.Dispose();
        }
    }

    /// <summary>Ends the session and drops what it recorded: no profile is made from it.</summary>
    public void Abort()
    {
        try { _session.Stop(); }
        finally { Release(); }
    }

    // Ending the session ends its stream, and the copy with it; closing the trace deletes it.
    private void Release()
    {
        _session.Dispose();
        _copy.WaitForEnd(TimeSpan.FromSeconds(2));
        _copy.Dispose();
        _ownThreads.Dispose();
        _trace.Dispose();
    }

    /// <summary>
    /// The wall profile of what <see cref="StopRecording"/> recorded, inside <paramref name="window"/>: the session
    /// takes a while to end, and its samples after the stop was asked for are left out.
    /// </summary>
    public ProfileBuilder Convert(RecordingWindow window)
    {
        using var trace = _trace;
        using var watch = _ownThreads;
        var stacks = new StackSet();
        var byThread = new Dictionary<int, List<(long Time, ulong[] Stack)>>();
        var reader = new NettraceReader { Window = window };
        _trace.Position = 0;
        reader.Read(_trace, (in TraceEventRecord e) =>
        {
            if (e.Metadata.Provider != SampleProfilerProvider || e.Stack.IsEmpty) return;
            if (!reader.InWindow(e.Timestamp)) return;
            var tid = (int)e.ThreadId;
            if (_ownThreads.Threads.Did(tid, e.Timestamp)) return;
            if (!byThread.TryGetValue(tid, out var list)) byThread[tid] = list = [];
            // EventPipe walks at most 100 frames: mark a stack that long as cut.
            var cut = e.Stack.Length >= ProfileConverter.EventPipeMaxStack;
            list.Add((e.Timestamp, stacks.Intern(cut ? [.. e.Stack, SampleSet.TruncatedFrame] : e.Stack.ToArray())));
        });
        // Each sample stands for the real time until the next sample of its thread, not a nominal 1 ms.
        var nanosPerTick = 1_000_000_000.0 / reader.QpcFrequency;
        var samples = new SampleSet { PeriodNanos = SampleIntervalNanos };
        long sampled = 0, missing = 0;
        foreach (var (tid, list) in byThread)
        {
            var weights = SampleIntervals.Weights(list.Select(s => (long)(s.Time * nanosPerTick)).ToList(), SampleIntervalNanos, ref missing);
            for (var i = 0; i < list.Count; i++) samples.Add(tid, list[i].Stack, weights[i]);
            sampled += weights.Sum();
        }
        foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var tid)) continue;
            try { samples.NameThread(tid, File.ReadAllText(Path.Combine(dir, "comm")).Trim()); }
            catch (IOException) { }
        }
        var b = NativeProfileConverter.Convert(samples, _symbolizer, "wall",
            "dotnet-pprof: wall clock, all managed threads incl. waiting ones (NativeAOT SampleProfiler, names from ELF symbols)",
            source: ProfileSource.Runtime);
        RuntimeSamplerNote.AddWall(b, sampled, missing);
        EventPipeLoss.Of(reader).AddTo(b, ProfileKind.Wall);
        b.AddComment($"dotnet-pprof nettrace: {_trace.Length / 1024}KB events={reader.EventCount}");
        return b;
    }
}
