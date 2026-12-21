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

    private readonly EventPipeSession _session;
    private readonly MemoryStream _trace = new();
    private readonly Task _copy;
    private readonly LinuxSymbolizer _symbolizer;
    // When the stop was asked for: the session takes a while to end, and its samples after this point are left out,
    // so the profile covers the same time as the others.
    private long _stopTimestamp = long.MaxValue;

    private AotWallRecording(EventPipeSession session, LinuxSymbolizer symbolizer)
    {
        _session = session;
        _symbolizer = symbolizer;
        _copy = session.EventStream.CopyToAsync(_trace);
    }

    public static AotWallRecording Start()
    {
        if (!OperatingSystem.IsLinux())
            throw new ProfilerUnavailableException("under NativeAOT the wall profile needs Linux for now (it names addresses from ELF symbols).");
        var symbolizer = new LinuxSymbolizer();
        symbolizer.Snapshot();
        EventPipeSession session;
        try
        {
            session = new DiagnosticsClient(Environment.ProcessId).StartEventPipeSession(
                [new EventPipeProvider(SampleProfilerProvider, EventLevel.Informational)], requestRundown: false, circularBufferMB: 256);
        }
        catch (ServerNotAvailableException e)
        {
            throw new ProfilerUnavailableException(
                "the .NET diagnostics port is not available, so the wall profile cannot start. A NativeAOT app needs " +
                "<EventSourceSupport>true</EventSourceSupport> (the DotNetPprof package sets it unless the project turns it off), " +
                $"DOTNET_EnableDiagnostics not 0, and a writable temp directory ({Path.GetTempPath()}).", e);
        }
        return new AotWallRecording(session, symbolizer);
    }

    /// <summary>
    /// Stops the recording only. The conversion (<see cref="Convert"/>) runs after every sampler has stopped, so
    /// it is not in this profile, and the conversion of the others is not either.
    /// </summary>
    public async Task StopRecordingAsync()
    {
        _stopTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _symbolizer.Snapshot();
        try
        {
            await _session.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await _copy.ConfigureAwait(false);
        }
        finally
        {
            // Released also when the stop fails, so no session is left running.
            _session.Dispose();
        }
    }

    /// <summary>Ends the session and drops what it recorded: no profile is made from it.</summary>
    public async Task AbortAsync()
    {
        try { await _session.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { _session.Dispose(); }
    }

    /// <summary>The wall profile of what <see cref="StopRecordingAsync"/> recorded.</summary>
    public ProfileBuilder Convert(string? codeDirectory = null)
    {
        _symbolizer.CodeDirectory = codeDirectory;
        var byThread = new Dictionary<int, List<(long Time, ulong[] Stack)>>();
        var truncated = 0L;
        var reader = new NettraceReader();
        _trace.Position = 0;
        reader.Read(_trace, (in TraceEventRecord e) =>
        {
            if (e.Metadata.Provider != SampleProfilerProvider || e.Stack.IsEmpty) return;
            // On Linux the trace's timestamps are CLOCK_MONOTONIC ticks, Stopwatch's clock (its header says the frequency).
            if (reader.QpcFrequency == System.Diagnostics.Stopwatch.Frequency && e.Timestamp > _stopTimestamp) return;
            var tid = (int)e.ThreadId;
            if (!byThread.TryGetValue(tid, out var list)) byThread[tid] = list = [];
            // EventPipe walks at most 100 frames: mark a stack that long as cut.
            var cut = e.Stack.Length >= ProfileConverter.EventPipeMaxStack;
            if (cut) truncated++;
            list.Add((e.Timestamp, cut ? [.. e.Stack, SampleSet.TruncatedFrame] : e.Stack.ToArray()));
        });
        // Each sample stands for the real time until the next sample of its thread, not a nominal 1 ms.
        var nanosPerTick = 1_000_000_000.0 / reader.QpcFrequency;
        var samples = new SampleSet { PeriodNanos = SampleIntervalNanos, Truncated = truncated };
        foreach (var (tid, list) in byThread)
        {
            var weights = SampleIntervals.Weights(list.Select(s => (long)(s.Time * nanosPerTick)).ToList(), SampleIntervalNanos);
            for (var i = 0; i < list.Count; i++) samples.Add(tid, list[i].Stack, weights[i]);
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
        EventPipeLoss.Of(reader).AddTo(b, ProfileKind.Wall);
        b.AddComment($"dotnet-pprof nettrace: {_trace.Length / 1024}KB events={reader.EventCount}");
        return b;
    }
}
