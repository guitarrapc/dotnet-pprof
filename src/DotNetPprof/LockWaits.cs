using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>
/// Pairs the runtime's Contention Start and Stop events into lock waits, each counted for its part inside the
/// recording. A wait can have no Stop: it goes on after the recording, or it gave up (<see cref="ProfileConverter.MayGiveUp"/>).
/// A wait that began before the recording has neither event (the runtime decides at its start whether to write them), so
/// nothing here can tell of it.
/// </summary>
internal sealed class LockWaits(RecordingWindow window)
{
    private enum End { Recorded, Unfinished, Unknown }

    // A thread waits for one lock at a time.
    private readonly Dictionary<int, (long Time, ulong[] Stack, bool MayGiveUp)> _pending = new();
    private readonly List<(ulong[] Stack, long Nanos, End End)> _waits = [];

    /// <param name="threadId">The thread that waits.</param>
    /// <param name="time">When, in the ticks of the window.</param>
    /// <param name="stack">Where; empty when the event has no stack (the wait is left out then).</param>
    /// <param name="mayGiveUp">The wait can end without a Stop event.</param>
    public void Start(int threadId, long time, ulong[] stack, bool mayGiveUp)
    {
        // The thread waits again: its earlier wait ended, and the runtime did not say when.
        if (_pending.Remove(threadId, out var earlier)) EndUnknown(earlier.Time, earlier.Stack);
        if (time <= window.Stop) _pending[threadId] = (time, stack, mayGiveUp);
    }

    /// <param name="threadId">The thread that waited.</param>
    /// <param name="time">When it got the lock (or, with Monitor, gave up).</param>
    public void Stop(int threadId, long time)
    {
        if (_pending.Remove(threadId, out var wait) && window.Clip(wait.Time, time) is { } nanos)
            Add(wait.Stack, nanos, time > window.Stop ? End.Unfinished : End.Recorded);
    }

    private void EndUnknown(long start, ulong[] stack)
    {
        if (window.Contains(start)) Add(stack, 0, End.Unknown);
    }

    private void Add(ulong[] stack, long nanos, End end)
    {
        if (stack.Length != 0) _waits.Add((stack, nanos, end));
    }

    /// <summary>Ends the waits still open and writes them all.</summary>
    public void AddTo(ProfileBuilder b)
    {
        foreach (var (start, stack, mayGiveUp) in _pending.Values)
        {
            if (mayGiveUp) EndUnknown(start, stack);
            else if (window.Clip(start, window.Stop) is { } nanos) Add(stack, nanos, End.Unfinished);
        }
        _pending.Clear();

        foreach (var (stack, nanos, end) in _waits)
            b.AddSample(stack, [1, nanos], end switch
            {
                End.Unfinished => [(ProfileConverter.WaitLabel, "unfinished", 0)],
                End.Unknown => [(ProfileConverter.WaitLabel, "end-unknown", 0)],
                _ => null,
            });
        b.Quality!.Samples = _waits.Count;

        if (_waits.Count(w => w.End == End.Unfinished) is var unfinished and > 0)
            b.AddIssue(QualityIssueKind.LockWaitsUnfinished,
                $"{unfinished} lock waits had not ended when the recording stopped: they count until then (label {ProfileConverter.WaitLabel}=unfinished)",
                degrades: false);
        if (_waits.Count(w => w.End == End.Unknown) is var unknown and > 0)
            b.AddIssue(QualityIssueKind.LockWaitsWithoutEnd,
                $"{unknown} lock waits have no end in the runtime's events: Lock.TryEnter with a timeout gave up (the runtime does not record that) or still waits, " +
                $"or the thread was interrupted. How long is not known: they count without a delay (label {ProfileConverter.WaitLabel}=end-unknown), so the delay is too low",
                degrades: true);
    }
}
