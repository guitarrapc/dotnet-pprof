using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>
/// Pairs the runtime's Contention Start and Stop events into lock waits, each counted for its part inside the
/// recording. A wait can have no Stop: it goes on after the recording, or it gave up (<see cref="ProfileConverter.MayGiveUp"/>).
/// A wait that began before the recording has neither event (the runtime decides at its start whether to write them), so
/// nothing here can tell of it.
/// </summary>
/// <remarks>
/// Only the waits still open are kept, at most one per thread: a wait that ended goes into the profile at once, where
/// equal stacks are one sample. So the memory does not grow with the number of waits.
/// </remarks>
/// <typeparam name="TStack">The stack of a Start event, as the trace has it.</typeparam>
/// <param name="window">The recording.</param>
/// <param name="b">The profile the waits go to.</param>
/// <param name="locations">
/// The locations of a stack; empty when the event has none (the wait is left out then). Called only for a wait that counts:
/// it also counts the stack's frames for the quality, and a wait outside the recording must leave no trace there.
/// </param>
/// <param name="mayGiveUp">Whether a wait with this stack can end without a Stop event.</param>
internal sealed class LockWaits<TStack>(RecordingWindow window, ProfileBuilder b, Func<TStack, ulong[]> locations, Func<TStack, bool> mayGiveUp)
{
    private static readonly (string, string?, long)[] UnfinishedLabel = [(ProfileConverter.WaitLabel, "unfinished", 0)];
    private static readonly (string, string?, long)[] EndUnknownLabel = [(ProfileConverter.WaitLabel, "end-unknown", 0)];

    // A thread waits for one lock at a time.
    private readonly Dictionary<int, (long Time, TStack Stack)> _pending = new();
    private long _waits, _unfinished, _endUnknown;

    /// <param name="threadId">The thread that waits.</param>
    /// <param name="time">When, in the ticks of the window.</param>
    /// <param name="stack">Where.</param>
    public void Start(int threadId, long time, TStack stack)
    {
        // The thread waits again: its earlier wait ended, and the runtime did not say when. (Also when it waits again
        // after the recording: that says something about a wait inside it.)
        if (_pending.Remove(threadId, out var earlier)) EndUnknown(earlier.Time, earlier.Stack);
        if (time <= window.Stop) _pending[threadId] = (time, stack);
    }

    /// <param name="threadId">The thread that waited.</param>
    /// <param name="time">When it got the lock (or, with Monitor, gave up).</param>
    public void Stop(int threadId, long time)
    {
        if (!_pending.Remove(threadId, out var wait) || window.Clip(wait.Time, time) is not { } nanos) return;
        if (time > window.Stop) Unfinished(wait.Stack, nanos);
        else Add(wait.Stack, nanos, null);
    }

    private void Unfinished(TStack stack, long nanos)
    {
        if (Add(stack, nanos, UnfinishedLabel)) _unfinished++;
    }

    private void EndUnknown(long start, TStack stack)
    {
        if (window.Contains(start) && Add(stack, 0, EndUnknownLabel)) _endUnknown++;
    }

    private bool Add(TStack stack, long nanos, (string, string?, long)[]? label)
    {
        var ids = locations(stack);
        if (ids.Length == 0) return false;
        b.AddSample(ids, [1, nanos], label);
        _waits++;
        return true;
    }

    /// <summary>Ends the waits still open and writes what is known about all of them into the quality of the profile.</summary>
    public void Finish()
    {
        foreach (var (start, stack) in _pending.Values)
        {
            if (mayGiveUp(stack)) EndUnknown(start, stack);
            else if (window.Clip(start, window.Stop) is { } nanos) Unfinished(stack, nanos);
        }
        _pending.Clear();
        b.Quality!.Samples = _waits;

        if (_unfinished > 0)
            b.AddIssue(QualityIssueKind.LockWaitsUnfinished,
                $"{_unfinished} lock waits had not ended when the recording stopped: they count until then (label {ProfileConverter.WaitLabel}=unfinished)",
                degrades: false);
        if (_endUnknown > 0)
            b.AddIssue(QualityIssueKind.LockWaitsWithoutEnd,
                $"{_endUnknown} lock waits have no end in the runtime's events: Lock.TryEnter with a timeout gave up (the runtime does not record that) or still waits, " +
                $"or the thread was interrupted. How long is not known: they count without a delay (label {ProfileConverter.WaitLabel}=end-unknown), so the delay is too low",
                degrades: true);
    }
}
