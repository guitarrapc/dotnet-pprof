using System.Globalization;
namespace DotNetPprof;

/// <summary>Whether a profile's values can be taken as they are.</summary>
public enum QualityLevel
{
    /// <summary>Nothing is known to be off or missing. A <see cref="QualityIssue"/> may still say how it was recorded.</summary>
    Ok,
    /// <summary>
    /// Written, but some values are approximate or some samples are missing (see the issues whose
    /// <see cref="QualityIssue.Degrades"/> is true). Compare such a profile with care, or record again after the fix the issue gives.
    /// Missing detail with right values (cut stacks, unsampled kernel, no source lines) is not a degradation.
    /// </summary>
    Degraded,
}

/// <summary>Who took the samples (or recorded the events) of a profile.</summary>
public enum ProfileSource
{
    /// <summary>The operating system (Linux perf_event, the Windows and macOS samplers): the records that were dropped are counted (<see cref="RecordingQuality.LossRatio"/>).</summary>
    Os,
    /// <summary>The .NET runtime (EventPipe): the events it dropped are counted, over the whole session (<see cref="RecordingQuality.LossRatio"/>).</summary>
    Runtime,
}

/// <summary>What a <see cref="QualityIssue"/> is about. More kinds may be added.</summary>
public enum QualityIssueKind
{
    /// <summary>
    /// The OS sampler could not run, so the runtime's sampler made the profile: the message has the reason and the fix.
    /// The profile is <see cref="QualityLevel.Degraded"/>, because the better one can be had.
    /// Such a profile has <see cref="RuntimeSampler"/> too, which says what is not exact in it.
    /// </summary>
    SamplerFallback,
    /// <summary>
    /// The .NET runtime's SampleProfiler took the samples of a cpu or wall profile, whether as a fallback, by choice
    /// (<see cref="CpuSampler.Runtime"/>), because it is the default there (Windows), or because nothing else can (a BenchmarkDotNet benchmark; the wall profile on macOS and Windows).
    /// The share of a function is approximate where code runs for a few milliseconds or less at a time. With
    /// <see cref="QualityIssue.Degrades"/> the share of any function, the top entry included, can be far from the
    /// time it used: the CPU time that the OS counted for each thread could not be read for the recording, or it is a
    /// benchmark's. Without, the amounts of a cpu profile are the OS's CPU time.
    /// </summary>
    RuntimeSampler,
    /// <summary>
    /// The kernel dropped records because the reader could not keep up: the values are low by about <see cref="RecordingQuality.LossRatio"/>.
    /// Or the runtime dropped events because its buffer was full: which ones is not known, so how far each profile of the recording is off is not either.
    /// </summary>
    RecordsLost,
    /// <summary>
    /// The kernel throttled the sampling (kernel.perf_event_max_sample_rate): samples are missing, and how many is not known.
    /// An event profile is refused for it (its counts would be too low); the others are degraded.
    /// On macOS: the sampler looked at the threads only every 3 ms or less often, to keep its own cost low.
    /// </summary>
    Throttled,
    /// <summary>
    /// Stacks deeper than the sampler walks: their outer callers are missing (the root frame is <c>[truncated]</c>).
    /// The flat values are right, so it does not degrade the profile; deep stacks (a test host, ASP.NET) are common.
    /// </summary>
    StacksTruncated,
    /// <summary>
    /// The kernel could not be sampled (kernel.perf_event_paranoid 2, the default for a user): its time is measured,
    /// in one frame <c>[kernel, not sampled]</c>. The values are right, so it does not degrade the profile.
    /// </summary>
    KernelNotSampled,
    /// <summary>Some threads could not be followed, so their samples are missing.</summary>
    ThreadsNotSampled,
    /// <summary>Sampling ended before the stop, so the end of the recording is missing.</summary>
    SamplingStoppedEarly,
    /// <summary>The runtime's session ended at process exit without its rundown: the end may be cut and some methods unnamed.</summary>
    NoRundown,
    /// <summary>No full blocking GC was recorded, so the heap profile has nothing alive to show.</summary>
    NoFullGc,
    /// <summary>The perf ring buffers were made smaller to fit the locked-memory limit. Harmless unless records were lost too.</summary>
    BufferReduced,
    /// <summary>JIT code has no source lines (the runtime's events could not be read). The values are right.</summary>
    SourceLinesMissing,
    /// <summary>Samples of child processes were left out (a kernel without inherit_thread). The values are right.</summary>
    ChildProcessesExcluded,
    /// <summary>
    /// The process may not read its own memory (process_vm_readv refused, for example by a seccomp profile): the
    /// machine code is not saved for <c>-disasm</c> (<see cref="PprofOptions.CodeDirectory"/>), and the callers that
    /// the frame-pointer walk skips (a call in a function's prologue, a stub) are not put back. The values are right.
    /// </summary>
    CodeNotReadable,
    /// <summary>
    /// Lock waits had not ended when the recording stopped. They count until the stop, with the label
    /// <c>contention=unfinished</c>: the values are right for the time recorded, and the waits go on after it.
    /// </summary>
    LockWaitsUnfinished,
    /// <summary>
    /// Lock waits have no end in the runtime's events and may have given up (<c>Lock.TryEnter</c> with a timeout, an
    /// interrupted thread). How long they took is not known: they count without a delay, with the label
    /// <c>contention=end-unknown</c>, so the delay is too low.
    /// </summary>
    LockWaitsWithoutEnd,
    /// <summary>
    /// Some frames have no function name (<see cref="RecordingQuality.UnnamedRatio"/>): they show as their module, library or address.
    /// The values are right, so it does not degrade the profile; native libraries without symbols are common.
    /// Except when the runtime dropped the events that name the methods: different methods are one frame <c>?</c> then.
    /// </summary>
    NamesMissing,
    /// <summary>
    /// The machine code of generated functions could not be written to <see cref="PprofOptions.CodeDirectory"/> (a full
    /// disk, no access): <c>-disasm</c> has no code for them. The values are right.
    /// </summary>
    CodeNotSaved,
    /// <summary>
    /// Threads of the app often began to run at a tick of the system clock (after a <c>Sleep</c>, a timer, a wait with a
    /// timeout), and the Windows sampler looks at the threads at those same ticks, so it sees such a thread at the same
    /// few moments after each wait: a function that runs for less than about 1 ms right after the wait can show far too
    /// little or too much, and the functions that run after it have the difference.
    /// Functions that run for a millisecond or more at a time are right, and so is the total, so it does not degrade the profile.
    /// </summary>
    StartsAtClockTicks,
}

/// <summary>What a cpu or wall profile from the runtime's SampleProfiler says about itself (<see cref="QualityIssueKind.RuntimeSampler"/>).</summary>
internal static class RuntimeSamplerNote
{
    // What cannot be corrected, on every OS (measured, .NET 10, profile over the function's own CPU time):
    // - functions that run for 300 ms or more at a time: 0.94 to 1.09 (Linux, Windows; one thread or as many as cores).
    // - work in pieces of 1.5 ms between waits: 0.64 to 1.10; a web API, 1 to 2 ms per function: 0.56 to 1.08;
    //   async methods of 0.6 to 1.7 ms on the thread pool: 0.30 to 1.32 (Windows, desktop PC).
    // - of two functions of 0.2 and 0.6 ms called in turn, the first had 0 to 6 % of its CPU time; a P/Invoke of
    //   0.03 % of a benchmark's time showed as 7 %.
    // - more busy threads than cores, pieces of 1.5 ms: 0.25 to 1.67.
    private const string ShortCode =
        "The share of a function is APPROXIMATE: the runtime stops a thread only at certain points of its code (safe points), so the time of code that runs for a few milliseconds or less " +
        "at a time can be at the code next to it or at its caller. Measured: a function that runs for 300 ms or more at a time has 0.94 to 1.09 of its CPU time, " +
        "work in pieces of 1 to 2 ms 0.3 to 1.3, a function under a millisecond can have none, and a short call into native code (P/Invoke) many times its share. " +
        "Time such code itself before acting on it (or use the OS sampler: Linux with perf_event allowed, macOS or Windows x64, in the process itself)";

    private const string Corrected =
        "cpu: the total and the time of each thread are the CPU time that the OS counted; which function a thread was in is what the .NET runtime's SampleProfiler sampled. " + ShortCode;

    // Not a degradation of its own: how much of the CPU time was used that way did not tell right values from wrong
    // ones (as many busy threads as logical cores: 15 to 20 % and right; a loaded web API: 12 to 14 % and off).
    private const string Contested =
        " In this recording the threads waited for cores while they used {0:0} % of the CPU time: the runtime then finds a thread where it can be stopped more often than where it computes, " +
        "and work in pieces of 1 to 2 ms was at 0.25 to 1.67 of its CPU time when measured.";

    // What was measured without the OS's CPU time (.NET 10): the idle finalizer thread (0 ms of CPU) as the top entry,
    // and three times as many busy threads as cores as 1.9 (Windows) to 3.5 (macOS, Linux) times the CPU time used.
    private const string Uncorrected =
        "APPROXIMATE cpu: sampled by the .NET runtime's SampleProfiler, {0}. " +
        "The share of a function, the top entry included, can be far from the CPU time it used: a thread that only waits can show as busy, " +
        "with more busy threads than cores the total is too high, and time in native code is missing. " + ShortCode;

    private const string Sparse =
        "APPROXIMATE cpu: the CPU time of the threads could be read only every {0:0} ms on average, not every {1} ms (reading it is slow on this OS or with this many threads, or the cores were busy). " +
        "The total and the time of each thread are the CPU time that the OS counted, and a function that runs for a long time has its own; " +
        "work in pieces of a few milliseconds between waits was at 0.44 to 0.94 of its CPU time when measured, and a native call that blocks at 13 to 27 % of the profile for 1 % of the CPU time. " + ShortCode;

    private const string Wall =
        "wall: sampled by the .NET runtime's SampleProfiler. " + ShortCode;

    private const string Benchmark =
        "APPROXIMATE for a benchmark: its functions are short, and that is what the .NET runtime's SampleProfiler places badly. " + ShortCode;

    /// <summary>A cpu profile whose amounts are the OS's CPU time: only the limit of the sampler is left to say.</summary>
    public static void AddCorrected(Proto.ProfileBuilder profile) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, Corrected, degrades: false);

    /// <summary>A cpu profile whose amounts are the sampler's own count: the OS's CPU time per thread could not be read.</summary>
    public static void AddUncorrected(Proto.ProfileBuilder profile) =>
        Degrade(profile, "because the CPU time that the OS counted for each thread could not be read");

    /// <summary>The same for a share of the profile: its threads were in no reading of the CPU time.</summary>
    public static void AddUncorrected(Proto.ProfileBuilder profile, double share) =>
        Degrade(profile, string.Create(CultureInfo.InvariantCulture,
            $"because the OS had no CPU time for the threads of {share * 100:0} % of it (threads that live for a few milliseconds)"));

    /// <summary>
    /// The OS counted CPU time for sampled threads, but for a share of it the runtime had taken no sample of the thread
    /// nearby that could have it: where that time was spent is not in the profile.
    /// </summary>
    public static void AddUnplaced(Proto.ProfileBuilder profile, double share) =>
        Degrade(profile, string.Create(CultureInfo.InvariantCulture,
            $"and for {share * 100:0} % of the CPU time of the threads it sampled it has no sample that could take it (work in bursts shorter than its 1 ms between samples, or in native code under a wait)"));

    /// <summary>
    /// As <see cref="AddCorrected"/>, for a recording whose threads waited for cores for a good part of their time:
    /// it says so, with what was measured in that state.
    /// </summary>
    public static void AddContested(Proto.ProfileBuilder profile, double share) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, Corrected + string.Format(CultureInfo.InvariantCulture, Contested, share * 100), degrades: false);

    /// <summary>The CPU time of the threads was read too seldom to follow threads that work in short pieces.</summary>
    public static void AddSparse(Proto.ProfileBuilder profile, double everyMs) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, string.Format(CultureInfo.InvariantCulture, Sparse, everyMs, EventPipe.ThreadCpuLog.IntervalMs), degrades: true);

    private static void Degrade(Proto.ProfileBuilder profile, string reason) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, string.Format(CultureInfo.InvariantCulture, Uncorrected, reason), degrades: true);

    public static void AddWall(Proto.ProfileBuilder profile) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, Wall, degrades: false);

    /// <summary>A cpu or wall profile of a benchmark: degraded whatever else it says, and said once.</summary>
    public static void AddBenchmark(Proto.ProfileBuilder profile)
    {
        var said = profile.Quality?.Issues.Where(i => i.Kind == QualityIssueKind.RuntimeSampler).ToList() ?? [];
        if (said.Any(i => i.Degrades)) return;
        profile.AddIssue(QualityIssueKind.RuntimeSampler, Benchmark, degrades: true);
    }
}

/// <summary>One thing about how a profile was recorded that its reader should know.</summary>
public sealed class QualityIssue
{
    internal QualityIssue(QualityIssueKind kind, string message, bool degrades) => (Kind, Message, Degrades) = (kind, message, degrades);

    public QualityIssueKind Kind { get; }

    /// <summary>What happened and, where there is one, the fix. The same text is in the profile's comments (<c>go tool pprof -comments</c>).</summary>
    public string Message { get; }

    /// <summary>True when the profile's values are approximate or partly missing because of it: the profile is <see cref="QualityLevel.Degraded"/>.</summary>
    public bool Degrades { get; }

    public override string ToString() => $"{Kind}: {Message}";
}

/// <summary>
/// How far a profile can be trusted: who recorded it, for how long, how much was lost, and what else its reader
/// should know. It says the same as the profile's comments, as data a program can check (CI, A/B comparisons,
/// a profile taken in production).
/// </summary>
public sealed class RecordingQuality
{
    private readonly List<QualityIssue> _issues = [];

    internal RecordingQuality(ProfileSource source) => Source = source;

    /// <summary><see cref="QualityLevel.Degraded"/> when any issue <see cref="QualityIssue.Degrades"/> the values.</summary>
    public QualityLevel Level => _issues.Exists(i => i.Degrades) ? QualityLevel.Degraded : QualityLevel.Ok;

    public ProfileSource Source { get; internal set; }

    /// <summary>The time the profile covers.</summary>
    public TimeSpan Duration { get; internal set; }

    /// <summary>
    /// The samples (or events) the profile was made of: OS samples and context switches, runtime samples, sampled
    /// allocations, contentions.
    /// </summary>
    public long Samples { get; internal set; }

    /// <summary>
    /// The share of what was recorded that was dropped (0 to 1).
    /// <see cref="ProfileSource.Os"/>: the records the kernel dropped, and the off-CPU intervals left out because of it.
    /// A profile over 1 % is not written (<see cref="ProfileDataLostException"/>).
    /// <see cref="ProfileSource.Runtime"/>: the events the runtime dropped, of all the events of the recording: the kinds
    /// recorded together share it, because which events were dropped is not known. It is a lower bound: a thread whose events
    /// were all dropped leaves no trace, so 0 means that no loss was seen. That takes a full buffer (256 MB, at least 100 KB
    /// for each thread that writes events), for example thousands of threads allocating at once. The profile is written, and degraded by any loss.
    /// Null when it is not known (the process exited before the runtime ended the recording), which does not mean that nothing was lost.
    /// </summary>
    public double? LossRatio { get; internal set; }

    /// <summary>
    /// The share of the frames that have no function name (0 to 1), each frame counted once per sample it is in.
    /// Null when no profile was made or it has no frames.
    /// </summary>
    public double? UnnamedRatio { get; internal set; }

    public IReadOnlyList<QualityIssue> Issues => _issues;

    internal void Add(QualityIssue issue)
    {
        if (!_issues.Exists(i => i.Kind == issue.Kind && i.Message == issue.Message)) _issues.Add(issue);
    }

    /// <summary>One short line for a list of profiles (BenchmarkDotNet): <c>ok, os, 1937 samples, 2.4 s</c>, <c>ok, note RuntimeSampler, ...</c> when an issue says what the values do not cover, or <c>DEGRADED (...)</c>, with the loss where it is measured.</summary>
    internal string Summary() =>
        (Level == QualityLevel.Degraded
            ? "DEGRADED (" + string.Join(", ", _issues.Where(i => i.Degrades).Select(i => i.Kind).Distinct()) + ")"
            : _issues.Count > 0 ? "ok, note " + string.Join(", ", _issues.Select(i => i.Kind).Distinct()) : "ok") +
        $", {Source.ToString().ToLowerInvariant()}, {Samples} samples, {Duration.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s" +
        (LossRatio is { } loss ? ", " + (loss * 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " % lost" : "");

    public override string ToString() =>
        $"{Level} ({Source}, {Duration.TotalSeconds:0.###} s, {Samples} samples" +
        (LossRatio is { } loss ? $", {loss:P2} lost" : "") + ")" +
        (_issues.Count > 0 ? ": " + string.Join("; ", _issues) : "");
}
