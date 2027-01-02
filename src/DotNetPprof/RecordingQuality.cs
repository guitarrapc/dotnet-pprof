using System.Globalization;
using System.Runtime.InteropServices;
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
    /// <summary>The operating system (Linux perf_event, the macOS sampler): the records that were dropped are counted (<see cref="RecordingQuality.LossRatio"/>).</summary>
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
    /// (<see cref="CpuSampler.Runtime"/>) or because nothing else can (Windows arm64; the wall profile on macOS and Windows).
    /// It can give the time of short code to a cheap call next to it that runs often (a lock, a clock read): the order of
    /// short functions is only a guide, and the top entry can be wrong, so the profile is always degraded. Right in it are
    /// functions that run for long, and in a cpu profile the total and the time of each thread (the OS's CPU time, where
    /// the message does not say otherwise), in a wall profile how long threads waited.
    /// </summary>
    RuntimeSampler,
    /// <summary>
    /// The kernel dropped records because the reader could not keep up: the values are low by about <see cref="RecordingQuality.LossRatio"/>.
    /// Or the runtime dropped events because its buffer was full: which ones is not known, so how far each profile of the recording is off is not either.
    /// </summary>
    RecordsLost,
    /// <summary>
    /// The kernel throttled the sampling (kernel.perf_event_max_sample_rate): samples are missing, and how many is not known.
    /// On macOS: the sampler looked at the threads only every 3 ms or less often, to keep its own cost low.
    /// </summary>
    Throttled,
    /// <summary>
    /// Some stacks lack callers. Stacks deeper than the sampler walks lack the outer ones (the root frame is
    /// <c>[truncated]</c>); deep stacks (a test host, ASP.NET) are common. Or more than 1 % of the time is in methods with a
    /// long loop, which the runtime moved to optimized code while it ran, whose direct caller is not known: it alone is left
    /// out, without a mark in the stack. The detail says which. The flat values are right, so it does not degrade the profile.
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
    /// callers that the frame-pointer walk skips (a call in a function's prologue, a stub) are not put back. The values are right.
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
    /// And except on Windows when the names of the .NET methods themselves could not be read from the runtime's events.
    /// </summary>
    NamesMissing,
    /// <summary>
    /// Threads of the app often began to run at a tick of the system clock (after a <c>Sleep</c>, a timer, a wait with a
    /// timeout), and the Windows sampler looks at the threads at those same ticks, so it sees such a thread at the same
    /// few moments after each wait: a function that runs for less than about 1 ms right after the wait can show far too
    /// little or too much, and the functions that run after it have the difference.
    /// Functions that run for a millisecond or more at a time are right, and so is the total, so it does not degrade the profile.
    /// </summary>
    StartsAtClockTicks,
    /// <summary>
    /// Memory of generated code that was collected during the recording (dynamic methods, unloaded assemblies) held
    /// another method before (Windows): which of them a sample there was in is not known, and it has the name of the last one.
    /// </summary>
    CodeMemoryReused,
}

/// <summary>What a cpu or wall profile from the runtime's SampleProfiler says about itself (<see cref="QualityIssueKind.RuntimeSampler"/>).</summary>
internal static class RuntimeSamplerNote
{
    // What cannot be corrected, on every OS (measured, .NET 10, profile over the function's own CPU time):
    // - functions that run for 300 ms or more at a time: 0.94 to 1.09 (Linux, Windows; one thread or as many as cores).
    // - an ordinary method of four steps, 70 us a call: the step with 54 % of the time had 1 %, and DateTime.UtcNow,
    //   which the loop around it calls, was the top entry with 56 to 60 % (Linux).
    // - work in pieces of 1.5 ms between waits: 0.64 to 1.10; a web API, 1 to 2 ms per function: 0.56 to 1.08;
    //   async methods of 0.6 to 1.7 ms on the thread pool: 0.30 to 1.32 (Windows, desktop PC).
    // - of two functions of 0.2 and 0.6 ms called in turn, the first had 0 to 6 % of its CPU time.
    // - three times as many busy threads as cores, pieces of 1.5 ms: 0.25 to 1.67, on a Windows runner up to 3.14.
    // - one cheap call for each item of about 1 us of work (a lock nobody waits for, Stopwatch.GetTimestamp, UtcNow,
    //   TickCount64) took 88 to 97 % of the profile (Windows and Linux), in place of that work; once per 100 items it took
    //   a third to a half, once per 1000 about 5 %. Without such a call the steps of that work, 0.1 to 0.5 us each,
    //   were within 7 points of their share. The wall profile does the same.
    // The messages say what can be trusted first, then what is only a guide, then what to do: for a reader who sees a
    // profile for the first time. They promise no more than the table in docs/native.md#accuracy shows.
    // So a Stopwatch that stays in the code spoils the next profile, and the message says that too.
    private const string ShortCode =
        "The share of shorter code is only a guide, the top entry too: a cheap call that runs often (a lock nobody waits for, a clock read) can show the time of the code around it. " +
        "Before you change code, time it with a Stopwatch in a run without the profiler, then remove the Stopwatch";

    // On Windows arm64 there is nothing to fix, and the message says so.
    private static readonly bool NoOsSampler = OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture != Architecture.X64;

    private static readonly string CpuAdvice = NoOsSampler ? NothingToFix
        : ", or use the OS sampler (Linux with perf_event allowed, macOS, or Windows x64)";

    private static readonly string WallAdvice =
        NoOsSampler ? NothingToFix
        : !OperatingSystem.IsLinux() ? ", or look at a cpu profile from the OS sampler, which has no such limit (it is the default where it can run; the profile says which sampler it is from)"
        : ", or allow perf_event to see context switches (kernel.perf_event_paranoid 1 or lower): the wall profile of the OS has no such limit";

    private const string NothingToFix = ". This is normal on Windows arm64, not a fault of your setup";

    /// <summary>How the message of <see cref="AddCorrected"/> begins. scripts/sampler-check.sh looks for it.</summary>
    private const string Corrected =
        "How to read this cpu profile: trust the total, the time of each thread, and functions that run for 300 ms or more at a stretch, callees included. ";

    private const string Contested =
        ". Here the threads waited for cores while they used {0:0} % of the CPU time: work in pieces of 1 to 2 ms can then show 0.25 to 3 times its CPU time";

    // What was measured without the OS's CPU time (.NET 10): the idle finalizer thread (0 ms of CPU) as the top entry,
    // and three times as many busy threads as cores as 1.9 (Windows) to 3.5 (macOS, Linux) times the CPU time used.
    private const string Uncorrected =
        "How to read this cpu profile: as a rough guide only. It was sampled by the .NET runtime's SampleProfiler, {0}. " +
        "A thread that only waits can show as busy, the total can be too high, and time in native code is missing. " + ShortCode;

    private const string Sparse =
        "How to read this cpu profile: trust the total, the time of each thread, and functions that run for a long time. " +
        "The CPU time of the threads could be read only every {0:0} ms on average, not every {1} ms (many threads, or busy cores): " +
        "work in pieces of a few milliseconds can show half its CPU time, and a native call that blocks far too much. " + ShortCode;

    private const string Wall =
        "How to read this wall profile: trust waits and functions that last 300 ms or more at a stretch. A wait of a millisecond or two can be missing, and a longer one shows too short when the sampler itself was held up during it (a long GC, a busy machine). ";

    // Measured with twice as many busy processes as cores: 6 to 8 % missing, and long waits and functions 5 to 9 % low.
    private const string WallMissing =
        "For {0:0} % of the time of the threads the runtime took no sample (a long GC, or no free core for its sampler): that time is missing, also from long waits and functions. ";

    /// <summary>The share of the threads' time without a sample above which a wall profile says it, and above which it is only a rough guide.</summary>
    private const double MissingSaid = 0.01, MissingLimit = 0.1;

    /// <summary>A cpu profile whose amounts are the OS's CPU time. Its functions can still be in the wrong order, so it is degraded.</summary>
    public static void AddCorrected(Proto.ProfileBuilder profile) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, Corrected + ShortCode + CpuAdvice, degrades: true);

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
        profile.AddIssue(QualityIssueKind.RuntimeSampler, Corrected + ShortCode + CpuAdvice + string.Format(CultureInfo.InvariantCulture, Contested, share * 100), degrades: true);

    /// <summary>The CPU time of the threads was read too seldom to follow threads that work in short pieces.</summary>
    public static void AddSparse(Proto.ProfileBuilder profile, double everyMs) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, string.Format(CultureInfo.InvariantCulture, Sparse, everyMs, EventPipe.ThreadCpuLog.IntervalMs) + CpuAdvice, degrades: true);

    private static void Degrade(Proto.ProfileBuilder profile, string reason) =>
        profile.AddIssue(QualityIssueKind.RuntimeSampler, string.Format(CultureInfo.InvariantCulture, Uncorrected, reason) + CpuAdvice, degrades: true);

    /// <summary>A wall profile: it has the same samples as a cpu profile, so its short functions have the same limit.</summary>
    /// <param name="profile">The wall profile.</param>
    /// <param name="sampledNanos">The time in the profile.</param>
    /// <param name="missingNanos">The time that <see cref="SampleIntervals"/> left out, because no sample was taken for long.</param>
    public static void AddWall(Proto.ProfileBuilder profile, long sampledNanos, long missingNanos)
    {
        var missing = missingNanos / Math.Max(1.0, sampledNanos + (double)missingNanos);
        profile.AddIssue(QualityIssueKind.RuntimeSampler,
            (missing > MissingLimit ? "How to read this wall profile: as a rough guide only. " : Wall) +
            (missing > MissingSaid ? string.Format(CultureInfo.InvariantCulture, WallMissing, missing * 100) : "") + ShortCode + WallAdvice, degrades: true);
        profile.AddComment(string.Create(CultureInfo.InvariantCulture, $"dotnet-pprof wall: {missingNanos / 1e6:0} ms without a sample left out of {(sampledNanos + (double)missingNanos) / 1e6:0} ms, all threads together"));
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

    /// <summary>What the reader can do for a more useful profile. Nothing is wrong with the values.</summary>
    internal string? Hint { get; set; }

    internal void Add(QualityIssue issue)
    {
        if (!_issues.Exists(i => i.Kind == issue.Kind && i.Message == issue.Message)) _issues.Add(issue);
    }

    public override string ToString() =>
        $"{Level} ({Source}, {Duration.TotalSeconds:0.###} s, {Samples} samples" +
        (LossRatio is { } loss ? $", {loss:P2} lost" : "") + ")" +
        (_issues.Count > 0 ? ": " + string.Join("; ", _issues) : "");
}
