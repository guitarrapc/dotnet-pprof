using System.Diagnostics.Tracing;

namespace DotNetPprof.Tests;

/// <summary>
/// Counts the GCs that code asked for (GC.Collect: reason Induced), from the runtime's GCStart events. A test that
/// checks that no GC was forced cannot count Gen2 collections: other tests run in the same process at the same time,
/// and the runtime starts Gen2 collections of its own.
/// </summary>
internal sealed class InducedGcCounter : EventListener
{
    private const int GCStart = 1;
    private const uint ReasonInduced = 1;
    private int _induced;
    private int _seen;
    private int _markers;

    public int Induced => Volatile.Read(ref _induced);

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1); // GC
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventId != GCStart || e.PayloadNames is null) return;
        Interlocked.Increment(ref _seen);
        var reason = e.PayloadNames.IndexOf("Reason");
        if (reason >= 0 && Convert.ToUInt32(e.Payload![reason]) == ReasonInduced) Interlocked.Increment(ref _induced);
    }

    /// <summary>
    /// Waits until the events up to now have arrived: they come on a thread of their own, a moment later. A GC of
    /// its own is the marker (it is induced too, so the markers are subtracted).
    /// </summary>
    public async Task<int> InducedSoFarAsync()
    {
        var before = Volatile.Read(ref _seen);
        _markers++;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        for (var i = 0; i < 100 && Volatile.Read(ref _seen) == before; i++) await Task.Delay(50);
        if (Volatile.Read(ref _seen) == before) throw new TimeoutException("no GC events arrived in 5 s");
        await Task.Delay(200); // the GCs before the marker are in by now
        return Induced - _markers;
    }
}
