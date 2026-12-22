using System.Globalization;
using DotNetPprof.Proto;

namespace DotNetPprof.EventPipe;

/// <summary>
/// What the runtime dropped from one EventPipe session. The events of every profile kind and of every thread share
/// the session's buffer, and the trace does not say which ones were dropped: each profile of the session gets the same share.
/// </summary>
/// <param name="Recorded">The events of the recording, without the rundown (it would hide a loss behind thousands of method names).</param>
/// <param name="Lost">The events known to be dropped, without the rundown (<see cref="NettraceReader.LostEvents"/>: a lower bound). What was dropped outside the recording is not missing in it.</param>
/// <param name="LostRundown">The events of the rundown that were dropped: names are missing, no samples.</param>
/// <param name="Complete">False when the trace has no end (process exit): what was dropped last is not known.</param>
internal readonly record struct EventPipeLoss(long Recorded, long Lost, long LostRundown, bool Complete)
{
    /// <summary>The share of the events known to be dropped (0 to 1); null when nothing was found in a trace without its end.</summary>
    public double? Ratio => Lost == 0 ? Complete ? 0 : null : (double)Lost / (Recorded + Lost);

    /// <summary>The loss of a trace file inside <paramref name="window"/>.</summary>
    public static EventPipeLoss Read(string nettrace, RecordingWindow window)
    {
        var reader = new NettraceReader { Window = window };
        using var file = File.OpenRead(nettrace);
        // A trace cut off in the middle (process exit) still tells what was dropped before.
        try { reader.Read(file, onEvent: null); }
        catch (InvalidDataException) { }
        return Of(reader);
    }

    /// <summary>The loss of the trace <paramref name="reader"/> has read.</summary>
    public static EventPipeLoss Of(NettraceReader reader) =>
        new(reader.EventsInWindow, reader.LostEvents, reader.LostRundownEvents, reader.Complete);

    /// <summary>Puts the loss into the quality of <paramref name="b"/>: any dropped event degrades it.</summary>
    public void AddTo(ProfileBuilder b, ProfileKind kind)
    {
        if (b.Quality is null) return;
        b.Quality.LossRatio = Ratio;
        if (Lost == 0) return;
        var effect = kind switch
        {
            ProfileKind.Heap => "sampled allocations can be missing, and objects can be counted alive or dead wrongly",
            ProfileKind.Mutex => "contentions can be missing, and a wait whose start or end was dropped can have a wrong delay",
            ProfileKind.Allocs => "sampled allocations can be missing, so the values can be low",
            _ => "samples can be missing, so the values can be low",
        };
        b.AddIssue(QualityIssueKind.RecordsLost, string.Create(CultureInfo.InvariantCulture,
            $"the .NET runtime dropped at least {Lost} events, {Ratio!.Value * 100:0.##} % of the recording's (its event buffer was full; which events is not known): {effect}. ") +
            "Record for a shorter time, or fewer profiles at once", degrades: true);
    }

    /// <summary>
    /// Puts the frames without a name into the quality of <paramref name="b"/>, a profile whose names come from the
    /// trace. They have no address either, so different methods end up in one frame <c>?</c>: when that is
    /// because events were dropped, the profile is degraded. A few (the runtime's stubs) are normal.
    /// </summary>
    public void AddNamesTo(ProfileBuilder b)
    {
        if (LostRundown > 0)
            b.Names.AddTo(b, $"the .NET runtime dropped {LostRundown} of the events that name the methods (its event buffer was full), " +
                "so different methods show as one frame", degrades: true);
        else b.Names.AddTo(b, "the trace has no method for their addresses", degrades: false);
    }
}
