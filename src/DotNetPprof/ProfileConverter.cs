using System.Diagnostics;
using System.Globalization;
using DotNetPprof.Proto;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace DotNetPprof;

/// <summary>Converts the events of a recorded trace into pprof profiles.</summary>
internal static class ProfileConverter
{
    public const string RuntimeProvider = "Microsoft-Windows-DotNETRuntime";
    public const string SampleProfilerProvider = "Microsoft-DotNETCore-SampleProfiler";

    private const long SampleIntervalNanos = 1_000_000; // SampleProfiler samples every 1 ms.

    /// <summary>The most frames EventPipe records per stack (EP_MAX_STACK_DEPTH).</summary>
    internal const int EventPipeMaxStack = 100;

    /// <summary>
    /// When the event was written, in the ticks of Stopwatch, which a <see cref="RecordingWindow"/> has too. TraceEvent
    /// discourages it because the ticks alone mean nothing; here they are compared with others of the same clock.
    /// </summary>
#pragma warning disable CS0618
    internal static long Ticks(Microsoft.Diagnostics.Tracing.TraceEvent ev) => ev.TimeStampQPC;
#pragma warning restore CS0618

    /// <summary>
    /// The profile of one kind from the events inside <paramref name="window"/>, without those of the profiler's own
    /// threads (<paramref name="ownThreads"/>).
    /// </summary>
    public static ProfileBuilder Convert(ProfileKind kind, TraceLog log, SourceLines lines, RecordingWindow window, params IReadOnlyList<ProfilerThread> ownThreads) =>
        Convert(kind, log, lines, window, null, ownThreads);

    public static ProfileBuilder Convert(ProfileKind kind, TraceLog log, SourceLines lines, RecordingWindow window, EventPipe.ThreadCpuLog? cpu, params IReadOnlyList<ProfilerThread> ownThreads)
    {
        var b = kind == ProfileKind.Cpu && cpu is not null ? ConvertCpu(log, lines, window, ownThreads, cpu) : ConvertKind(kind, log, lines, window, ownThreads);
        // Detail, not values: the flat values stay right, only the outer callers of these stacks are missing.
        if (b.TruncatedStacks > 0)
            b.AddIssue(QualityIssueKind.StacksTruncated,
                $"{b.TruncatedStacks} of {b.Quality!.Samples} stacks deeper than the {EventPipeMaxStack} frames EventPipe walks have the root [truncated]: their outer callers are missing",
                degrades: false);
        return b;
    }

    private static ProfileBuilder ConvertKind(ProfileKind kind, TraceLog log, SourceLines lines, RecordingWindow window, IReadOnlyList<ProfilerThread> ownThreads) => kind switch
    {
        ProfileKind.Cpu => ConvertSamples(log, lines, window, ownThreads, wall: false),
        ProfileKind.Wall => ConvertSamples(log, lines, window, ownThreads, wall: true),
        ProfileKind.Allocs => ConvertAllocs(log, lines, window, ownThreads),
        ProfileKind.Mutex => ConvertContention(log, lines, window, ownThreads),
        ProfileKind.Heap => HeapConverter.Convert(log, lines, window, ownThreads),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static ProfileBuilder ConvertSamples(TraceLog log, SourceLines lines, RecordingWindow window, IReadOnlyList<ProfilerThread> ownThreads, bool wall)
    {
        var valueType = wall ? "wall" : "cpu";
        var b = new ProfileBuilder()
            .WithQuality(ProfileSource.Runtime)
            .AddSampleType("samples", "count")
            .AddSampleType(valueType, "nanoseconds")
            .SetPeriod(valueType, "nanoseconds", SampleIntervalNanos)
            .AddComment(wall
                ? "dotnet-pprof: wall clock, all managed threads incl. waiting ones"
                : "dotnet-pprof: on-CPU approximation, threads running managed code only");

        // First every sample of every thread, so that each one can be weighted with the real interval.
        var byThread = new Dictionary<int, List<(long Time, ulong[] Stack, string State, bool Managed)>>();
        var stateCounts = new Dictionary<string, int>();
        var stacks = new StackSet();
        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != SampleProfilerProvider || !window.Contains(Ticks(ev)) || ownThreads.Did(ev.ThreadID, Ticks(ev))) continue;

            // ThreadSample payload "Type" (enum ClrThreadSampleType): Error = 0, External = 1, Managed = 2.
            // External = the thread is outside managed code: in native code, or blocked / waiting.
            var raw = ev.PayloadByName("Type");
            var state = raw is null ? "Unknown" : raw.ToString()!;
            stateCounts[state] = stateCounts.GetValueOrDefault(state) + 1;
            var managed = System.Convert.ToInt32(raw ?? 0) == 2;
            var stack = !wall && !managed ? [] : Stack(b, lines, ev.CallStack(), leaf: null, sampledIP: true);
            if (!byThread.TryGetValue(ev.ThreadID, out var list)) byThread[ev.ThreadID] = list = [];
            list.Add(((long)(ev.TimeStampRelativeMSec * 1_000_000), stacks.Intern(stack), string.Intern(state), managed));
        }
        long sampledNanos = 0, missingNanos = 0, samples = 0;
        foreach (var (tid, list) in byThread)
        {
            var weights = SampleIntervals.Weights(list.Select(s => s.Time).ToList(), SampleIntervalNanos, ref missingNanos);
            for (var i = 0; i < list.Count; i++)
            {
                var (_, stack, state, managed) = list[i];
                if ((!wall && !managed) || stack.Length == 0) continue;
                b.AddSample(stack, [1, weights[i]], [("thread", null, tid), ("thread_state", state, 0)]);
                sampledNanos += weights[i];
                samples++;
            }
        }
        if (wall) RuntimeSamplerNote.AddWall(b, sampledNanos, missingNanos);
        else RuntimeSamplerNote.AddUncorrected(b);
        b.Quality!.Samples = samples;
        if (samples > 0)
            b.AddComment($"dotnet-pprof: {sampledNanos / samples / 1000} us per sample on average (the SampleProfiler aims at 1000)");
        b.AddComment("dotnet-pprof thread samples: " + string.Join(" ", stateCounts.Select(kv => $"{kv.Key}={kv.Value}")));
        return b;
    }

    /// <summary>
    /// The cpu profile with the OS's CPU time: where a thread was comes from the runtime's samples, how much CPU it
    /// used from <paramref name="cpu"/> (see <see cref="EventPipe.CpuTimeShares"/>). The total is the CPU time of the
    /// process, also with more busy threads than cores, and a thread that only waits has no time.
    /// </summary>
    private static ProfileBuilder ConvertCpu(TraceLog log, SourceLines lines, RecordingWindow window, IReadOnlyList<ProfilerThread> ownThreads, EventPipe.ThreadCpuLog cpu)
    {
        var b = new ProfileBuilder()
            .WithQuality(ProfileSource.Runtime)
            .AddSampleType("samples", "count")
            .AddSampleType("cpu", "nanoseconds")
            .SetPeriod("cpu", "nanoseconds", SampleIntervalNanos)
            .AddComment($"dotnet-pprof: CPU time of each thread from the OS (read about every {EventPipe.ThreadCpuLog.IntervalMs} ms), given to the stacks that the .NET runtime sampled");
        var byThread = new Dictionary<int, List<(long Ticks, long Time, ulong[] Stack, bool Managed, bool Waits)>>();
        var stacks = new StackSet();
        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != SampleProfilerProvider || !window.Contains(Ticks(ev)) || ownThreads.Did(ev.ThreadID, Ticks(ev))) continue;
            var managed = System.Convert.ToInt32(ev.PayloadByName("Type") ?? 0) == 2;
            var stack = Stack(b, lines, ev.CallStack(), leaf: null, sampledIP: true);
            if (!byThread.TryGetValue(ev.ThreadID, out var list)) byThread[ev.ThreadID] = list = [];
            list.Add((Ticks(ev), (long)(ev.TimeStampRelativeMSec * 1_000_000), stacks.Intern(stack), managed, !managed && RuntimeWaits.Has(ev.CallStack())));
        }
        double total = 0, unsampled = 0, unplaced = 0, uncorrected = 0, contested = 0, samplerNanos = 0;
        long samples = 0;
        var sums = new Dictionary<ulong[], double>();
        var noSample = b.Location("[cpu time without a sample]");
        var inputs = new Dictionary<int, EventPipe.CpuTimeShares.Sample[]>();
        long missingNanos = 0; // not lost here: the CPU time comes from the OS
        foreach (var (tid, list) in byThread)
        {
            var weights = SampleIntervals.Weights(list.Select(s => s.Time).ToList(), SampleIntervalNanos, ref missingNanos);
            var input = inputs[tid] = new EventPipe.CpuTimeShares.Sample[list.Count];
            for (var i = 0; i < input.Length; i++) input[i] = new(list[i].Ticks, weights[i], list[i].Managed, list[i].Waits);
        }
        var shortOfCores = EventPipe.CpuTimeShares.ShortOfCores(cpu.Ticks, cpu.Threads.Values,
            inputs.Select(kv => (cpu.Threads.GetValueOrDefault(kv.Key), kv.Value)), Environment.ProcessorCount, 1e9 / Stopwatch.Frequency);
        // Every thread that the OS knows, also one that the runtime never sampled (its JIT and GC threads).
        foreach (var tid in byThread.Keys.Union(cpu.Threads.Keys).Where(t => (byThread.ContainsKey(t) || !ownThreads.Any(own => own.Id == t)) && t != cpu.ReaderThreadId).Order())
        {
            byThread.TryGetValue(tid, out var list);
            list ??= [];
            cpu.Threads.TryGetValue(tid, out var thread);
            if (list.Count == 0 && thread is not null && IsSamplerThread(tid, thread, cpu))
            {
                // The runtime's threads that take and write the samples: the profiler's work, like our own threads.
                samplerNanos += EventPipe.CpuTimeShares.Of(cpu.Ticks, thread, [], Stopwatch.Frequency, 1e9 / Stopwatch.Frequency).Unsampled;
                continue;
            }
            var input = inputs.GetValueOrDefault(tid) ?? [];
            var shares = EventPipe.CpuTimeShares.Of(cpu.Ticks, thread, input, Stopwatch.Frequency, 1e9 / Stopwatch.Frequency, shortOfCores);
            sums.Clear();
            for (var i = 0; i < input.Length; i++)
                if (shares.Nanos[i] > 0 && list[i].Stack.Length > 0) sums[list[i].Stack] = sums.GetValueOrDefault(list[i].Stack) + shares.Nanos[i];
            if (shares.Unsampled > 0)
            {
                var name = thread?.Name is { Length: > 0 } n ? n : "?";
                sums[[b.Location($"[thread {name}{(list.Count == 0 ? ", never sampled" : "")}]"), noSample]] = shares.Unsampled;
            }
            foreach (var (stack, nanos) in sums)
            {
                var value = (long)Math.Round(nanos);
                if (value <= 0) continue;
                b.AddSample(stack, [1, value], [("thread", null, tid)]);
                total += value;
            }
            samples += list.Count;
            unsampled += shares.Unsampled;
            if (list.Count > 0) unplaced += shares.Unsampled;
            uncorrected += shares.Uncorrected;
            contested += shares.Contested;
        }
        b.Quality!.Samples = samples;
        b.AddComment(string.Create(CultureInfo.InvariantCulture,
            $"dotnet-pprof cpu: {total / 1e6:0} ms of CPU time, {unsampled / 1e6:0} ms of it where the runtime took no sample of the thread (the frame \"[cpu time without a sample]\"; {unplaced / 1e6:0} ms of that on threads it did sample), " +
            $"{contested / 1e6:0} ms used while the thread waited for cores much of the time, {samplerNanos / 1e6:0} ms of the runtime's own sampling threads left out, {cpu.Ticks.Count} readings"));
        // What a recording cannot be corrected for is measured, not assumed from the OS it ran on.
        if (total > 0 && uncorrected > UncorrectedLimit * total)
            RuntimeSamplerNote.AddUncorrected(b, uncorrected / total);
        else if (total > 0 && unplaced > UnplacedLimit * total)
            RuntimeSamplerNote.AddUnplaced(b, unplaced / total);
        else if (cpu.Ticks.Count > 1 && Stopwatch.GetElapsedTime(cpu.Ticks[0], cpu.Ticks[^1]).TotalMilliseconds / (cpu.Ticks.Count - 1) is var every && every > SparseLimit * EventPipe.ThreadCpuLog.IntervalMs)
            RuntimeSamplerNote.AddSparse(b, every);
        else if (total > 0 && contested > ContestedLimit * total)
            RuntimeSamplerNote.AddContested(b, contested / total);
        else
            RuntimeSamplerNote.AddCorrected(b);
        return b;
    }

    // The names of the runtime's event threads, as the OS has them (Linux cuts a name at 15 characters).
    private static readonly string[] SamplerThreads = [".NET EventPipe", ".NET SampleProfiler", ".NET SampleProf"];

    // A thread without a sample that has such a name, or (Windows gives these threads no name) that has no name and
    // began while the runtime started its session.
    // "System.Threading.Thread.PollGC" and its local function "System.Threading.Thread.<PollGC>g__PollGCWorker|70_0".
    internal static bool IsSafePointPoll(string name) =>
        name.StartsWith("System.Threading.Thread.PollGC", StringComparison.Ordinal) ||
        name.StartsWith("System.Threading.Thread.<PollGC>", StringComparison.Ordinal);

    private static bool IsSamplerThread(int tid, EventPipe.ThreadCpu thread, EventPipe.ThreadCpuLog cpu) =>
        thread.Name is { Length: > 0 } name ? SamplerThreads.Contains(name) : cpu.SessionThreads.Contains(tid);

    /// <summary>
    /// The share of a cpu profile that may be CPU time of sampled threads without a sample to take it. A few percent
    /// are usual (a GC, the start and the end of a thread); more says that the samples miss what the threads do.
    /// </summary>
    private const double UnplacedLimit = 0.10;

    /// <summary>
    /// From this share of a cpu profile on, the profile says that it is CPU time of threads that waited for cores much
    /// of the time: there the samples are not spread over a thread's code as its CPU time is.
    /// </summary>
    private const double ContestedLimit = 0.10;

    /// <summary>
    /// How many times its usual interval the CPU time may be read apart on average (reading is slow with many threads
    /// and on macOS, and late when the cores are busy). Measured on macOS with a reading every 50 to 60 ms: work of
    /// 1.5 ms pieces between waits at 0.44 to 0.94 of its CPU time, and a native call that blocks for 3 ms at a time
    /// at 13 to 27 % of the profile; with a reading every 20 ms (Linux, Windows) 0.77 to 1.01 and 2 to 4 %.
    /// </summary>
    private const double SparseLimit = 2;

    /// <summary>The share of a cpu profile that may be the sampler's own count and not the OS's CPU time.</summary>
    private const double UncorrectedLimit = 0.05;

    // Randomized allocation sampling (.NET 10, AllocationSampled): every allocated byte is a trial that succeeds with
    // probability 1/102400, and an object is sampled when one of its bytes succeeds.
    private const double TrialFailure = 1 - 1.0 / 102400;

    /// <summary>
    /// What one sampled object of <paramref name="size"/> bytes stands for: it was sampled with probability
    /// 1 - q^size, so it counts 1 / (1 - q^size) objects and size / (1 - q^size) bytes. Both estimates are unbiased
    /// (docs/design/features/RandomizedAllocationSampling.md in dotnet/runtime).
    /// </summary>
    internal static (double Objects, double Bytes) AllocationEstimate(long size)
    {
        if (size <= 0) return (0, 0);
        var sampled = -double.ExpM1(size * Math.Log(TrialFailure)); // 1 - q^size, exact for small sizes too
        return (1 / sampled, size / sampled);
    }

    internal static long ObjectSize(Microsoft.Diagnostics.Tracing.TraceEvent ev) => System.Convert.ToInt64(ev.PayloadByName("ObjectSize") ?? 0);

    /// <summary>The randomized allocation sample events (GC AllocationSampled), with their estimates.</summary>
    internal static bool IsAllocationSample(Microsoft.Diagnostics.Tracing.TraceEvent ev) =>
        ev is Microsoft.Diagnostics.Tracing.Parsers.Clr.AllocationSampledTraceData;

    private static ProfileBuilder ConvertAllocs(TraceLog log, SourceLines lines, RecordingWindow window, IReadOnlyList<ProfilerThread> ownThreads)
    {
        var b = new ProfileBuilder()
            .WithQuality(ProfileSource.Runtime)
            .AddSampleType("alloc_objects", "count")
            .AddSampleType("alloc_space", "bytes")
            .AddComment("dotnet-pprof: GC AllocationSampled (randomized, one sample per ~100 KB on average); " +
                "alloc_objects and alloc_space are unbiased estimates of the objects and bytes allocated");

        // The estimates are fractional (a 100 KB object stands for 1.6 objects): sum them per stack, round once.
        var sums = new EstimateSums(2);
        var samples = 0;
        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != RuntimeProvider || !IsAllocationSample(ev) || !window.Contains(Ticks(ev)) || ownThreads.Did(ev.ThreadID, Ticks(ev))) continue;

            var typeName = ev.PayloadByName("TypeName") as string;
            var leaf = string.IsNullOrEmpty(typeName) ? null : $"[alloc] {typeName}";

            var stack = Stack(b, lines, ev.CallStack(), leaf);
            if (stack.Length == 0) continue;
            var (objects, bytes) = AllocationEstimate(ObjectSize(ev));
            sums.Add(stack, objects, bytes);
            samples++;
        }
        sums.AddTo(b);
        b.Quality!.Samples = samples;
        b.AddComment($"dotnet-pprof allocs: {samples} sampled objects");
        return b;
    }

    /// <summary>The label of the lock waits that have no end: <c>unfinished</c> or <c>end-unknown</c>.</summary>
    internal const string WaitLabel = "contention";

    private static ProfileBuilder ConvertContention(TraceLog log, SourceLines lines, RecordingWindow window, IReadOnlyList<ProfilerThread> ownThreads)
    {
        var b = new ProfileBuilder()
            .WithQuality(ProfileSource.Runtime)
            .AddSampleType("contentions", "count")
            .AddSampleType("delay", "nanoseconds")
            .AddComment("dotnet-pprof: Contention Start/Stop, every contention, stack at Start; a wait counts for its time inside the recording; " +
                "one that began before it is not seen (the runtime writes no events for it)");
        var waits = new LockWaits<TraceCallStack?>(window, b, stack => Stack(b, lines, stack, leaf: null), stack => MayGiveUp(Names(stack)));
        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != RuntimeProvider || ownThreads.Did(ev.ThreadID, Ticks(ev))) continue;
            switch (ev.EventName)
            {
                case "Contention/Start":
                    waits.Start(ev.ThreadID, Ticks(ev), ev.CallStack());
                    break;
                case "Contention/Stop":
                    waits.Stop(ev.ThreadID, Ticks(ev));
                    break;
            }
        }
        waits.Finish();
        return b;

        static IEnumerable<string> Names(TraceCallStack? stack)
        {
            for (; stack is not null; stack = stack.Caller) yield return stack.CodeAddress.FullMethodName ?? "";
        }
    }

    /// <summary>
    /// Whether a lock wait may end without a Stop event: <c>Lock.TryEnter</c> with a timeout writes none when it gives
    /// up (Monitor does, and so does every wait that gets the lock). <c>Lock.Enter</c>, <c>EnterScope</c> and the
    /// <c>lock</c> statement wait until they have the lock.
    /// </summary>
    /// <param name="stack">The method names of the stack at the start of the wait, leaf first.</param>
    internal static bool MayGiveUp(IEnumerable<string> stack)
    {
        const string LockType = "System.Threading.Lock.";
        var inLock = false;
        foreach (var name in stack)
        {
            if (!name.StartsWith(LockType, StringComparison.Ordinal))
            {
                if (inLock) return true; // the method that waits was inlined: not known to be Enter
                continue;
            }
            if (name.AsSpan(LockType.Length).StartsWith("Enter")) return false;
            inLock = true;
        }
        return inLock;
    }

    /// <summary>
    /// The method name without its parameter list, like Go's names: <c>Catalog.Search(class System.String)</c>
    /// becomes <c>Catalog.Search</c>, so that <c>list Catalog.Search</c> and <c>-focus</c> need no escaping.
    /// Overloads in the same file share one function; their lines still tell them apart.
    /// </summary>
    internal static string ShortName(string fullName)
    {
        if (!fullName.EndsWith(')')) return fullName;
        var depth = 0;
        for (var i = fullName.Length - 1; i > 0; i--)
        {
            if (fullName[i] == ')') depth++;
            else if (fullName[i] == '(' && --depth == 0) return fullName[..i];
        }
        return fullName;
    }

    /// <summary>
    /// Turns a TraceEvent call stack into pprof location ids, leaf first, and counts its frames for the quality of the
    /// profile: call it only for an event that becomes a sample.
    /// </summary>
    /// <param name="b">The profile the locations are added to.</param>
    /// <param name="lines">Source line lookup for the frames.</param>
    /// <param name="callStack">The stack of the event, leaf first; null gives only <paramref name="leaf"/>.</param>
    /// <param name="leaf">An extra frame added as the leaf (e.g. the allocated type), or null.</param>
    /// <param name="sampledIP">
    /// The first frame is the interrupted instruction (CPU samples). Otherwise every frame is a return address:
    /// the event was fired from inside a call (allocation, contention).
    /// </param>
    internal static ulong[] Stack(ProfileBuilder b, SourceLines lines, TraceCallStack? callStack, string? leaf, bool sampledIP = false)
    {
        var ids = new List<ulong>(64);
        if (leaf is not null) ids.Add(b.Location(leaf));
        var atLeaf = true;
        var first = sampledIP;
        var frames = 0;
        for (var frame = callStack; frame is not null; frame = frame.Caller, first = false)
        {
            frames++;
            var address = frame.CodeAddress;
            var module = address.ModuleName ?? "";
            var name = address.FullMethodName;
            var unnamed = string.IsNullOrEmpty(name);
            if (unnamed)
                name = string.IsNullOrEmpty(module) ? "?" : $"{module}!?";

            // Drop the frames that only fire the event (e.g. NativeRuntimeEventSource.ContentionStart):
            // they are the measurement, not the code being measured.
            if (atLeaf && name.StartsWith("System.Diagnostics.Tracing.NativeRuntimeEventSource.", StringComparison.Ordinal))
                continue;
            // And the frames where the runtime stopped the thread to sample it (.NET 10: Thread.PollGC and
            // PollGCWorker, which the code calls at its safe points): the sample is of the code that polled.
            if (atLeaf && sampledIP && IsSafePointPoll(name))
                continue;
            atLeaf = false;
            b.Names.Count(unnamed ? name : null);

            var shortName = ShortName(name);
            var f = lines.Get(address, caller: !first);
            ids.Add(b.Location(shortName, f.File ?? module, f.Line, systemName: name));
        }
        if (ids.Count == (leaf is null ? 0 : 1)) return [];
        // EventPipe walks at most 100 frames: a stack that long was cut, and its root is not the real one.
        if (frames >= EventPipeMaxStack)
        {
            ids.Add(b.Location("[truncated]"));
            b.TruncatedStacks++;
        }
        return ids.ToArray();
    }
}

/// <summary>
/// The runtime's own waits: a thread that is outside managed code under one of them uses no CPU there. Outside managed
/// code under anything else it is taken as running native code, which the samples alone cannot tell from a wait.
/// </summary>
internal static class RuntimeWaits
{
    // WaitHandle.WaitOneNoCheck, Monitor.Wait, Thread.Sleep and Join, LowLevelLifoSemaphore.WaitForSignal (an idle
    // thread-pool worker), LowLevelMonitor.Wait, and the threads that wait for I/O: Interop+Sys.WaitForSocketEvents
    // (epoll, kqueue), Interop+Kernel32.GetQueuedCompletionStatus[Ex] (Windows).
    private static readonly string[] Types = ["System.Threading.", "Interop+", "Interop."];
    private static readonly string[] Methods = ["Wait", "Sleep", "Join", "GetQueuedCompletionStatus"];

    /// <summary>The innermost managed frames, past a marshalling stub or two, are such a wait.</summary>
    public static bool Has(TraceCallStack? stack)
    {
        for (var depth = 0; stack is not null && depth < 3; depth++, stack = stack.Caller)
            if (Is(stack.CodeAddress.FullMethodName)) return true;
        return false;
    }

    internal static bool Is(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName)) return false;
        var name = fullName.AsSpan();
        var paren = name.IndexOf('(');
        if (paren > 0) name = name[..paren];
        var dot = name.LastIndexOf('.');
        if (dot <= 0) return false;
        var type = name[..(dot + 1)];
        var method = name[(dot + 1)..];
        var known = false;
        foreach (var t in Types) known |= type.StartsWith(t, StringComparison.Ordinal);
        if (!known) return false;
        foreach (var m in Methods) if (method.Contains(m, StringComparison.Ordinal)) return true;
        return false;
    }
}

/// <summary>Fractional sample values summed per stack, written as one rounded sample each.</summary>
internal sealed class EstimateSums(int values)
{
    private readonly Dictionary<ulong[], double[]> _sums = new(StackSet.Comparer);
    private readonly List<ulong[]> _order = [];

    public void Add(ulong[] stack, params ReadOnlySpan<double> add)
    {
        if (!_sums.TryGetValue(stack, out var sum))
        {
            _sums[stack] = sum = new double[values];
            _order.Add(stack);
        }
        for (var i = 0; i < add.Length; i++) sum[i] += add[i];
    }

    public void AddTo(ProfileBuilder b)
    {
        foreach (var stack in _order) b.AddSample(stack, _sums[stack].Select(v => (long)Math.Round(v)).ToArray());
    }
}

/// <summary>One array for equal stacks, for what has to keep a stack per event: a thread samples the same few over and over.</summary>
internal sealed class StackSet
{
    public static IEqualityComparer<ulong[]> Comparer { get; } = new StackComparer();

    private readonly HashSet<ulong[]> _stacks = new(Comparer);

    public ulong[] Intern(ulong[] stack)
    {
        if (_stacks.TryGetValue(stack, out var known)) return known;
        _stacks.Add(stack);
        return stack;
    }

    private sealed class StackComparer : IEqualityComparer<ulong[]>
    {
        public bool Equals(ulong[]? x, ulong[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(ulong[] stack)
        {
            var h = new HashCode();
            foreach (var id in stack) h.Add(id);
            return h.ToHashCode();
        }
    }
}
