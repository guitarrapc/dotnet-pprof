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
    /// threads (<paramref name="ownThreads"/>, OS ids).
    /// </summary>
    public static ProfileBuilder Convert(ProfileKind kind, TraceLog log, SourceLines lines, RecordingWindow window, params int[] ownThreads) =>
        Convert(kind, log, lines, window, null, ownThreads);

    public static ProfileBuilder Convert(ProfileKind kind, TraceLog log, SourceLines lines, RecordingWindow window, EventPipe.ThreadCpuLog? cpu, params int[] ownThreads)
    {
        var b = kind == ProfileKind.Cpu && cpu is not null ? ConvertCpu(log, lines, window, ownThreads, cpu) : ConvertKind(kind, log, lines, window, ownThreads);
        // Detail, not values: the flat values stay right, only the outer callers of these stacks are missing.
        if (b.TruncatedStacks > 0)
            b.AddIssue(QualityIssueKind.StacksTruncated,
                $"{b.TruncatedStacks} of {b.Quality!.Samples} stacks deeper than the {EventPipeMaxStack} frames EventPipe walks have the root [truncated]: their outer callers are missing",
                degrades: false);
        return b;
    }

    private static ProfileBuilder ConvertKind(ProfileKind kind, TraceLog log, SourceLines lines, RecordingWindow window, int[] ownThreads) => kind switch
    {
        ProfileKind.Cpu => ConvertSamples(log, lines, window, ownThreads, wall: false),
        ProfileKind.Wall => ConvertSamples(log, lines, window, ownThreads, wall: true),
        ProfileKind.Allocs => ConvertAllocs(log, lines, window, ownThreads),
        ProfileKind.Mutex => ConvertContention(log, lines, window, ownThreads),
        ProfileKind.Heap => HeapConverter.Convert(log, lines, window, ownThreads),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static ProfileBuilder ConvertSamples(TraceLog log, SourceLines lines, RecordingWindow window, int[] ownThreads, bool wall)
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
        // Whoever asked for this sampler, and why: what the profile cannot be trusted for is the same.
        RuntimeSamplerNote.AddTo(b, wall);

        // First every sample of every thread, so that each one can be weighted with the real interval.
        var byThread = new Dictionary<int, List<(long Time, ulong[] Stack, string State, bool Managed)>>();
        var stateCounts = new Dictionary<string, int>();
        var stacks = new StackSet();
        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != SampleProfilerProvider || !window.Contains(Ticks(ev)) || ownThreads.Contains(ev.ThreadID)) continue;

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
        long sampledNanos = 0, samples = 0;
        foreach (var (tid, list) in byThread)
        {
            var weights = SampleIntervals.Weights(list.Select(s => s.Time).ToList(), SampleIntervalNanos);
            for (var i = 0; i < list.Count; i++)
            {
                var (_, stack, state, managed) = list[i];
                if ((!wall && !managed) || stack.Length == 0) continue;
                b.AddSample(stack, [1, weights[i]], [("thread", null, tid), ("thread_state", state, 0)]);
                sampledNanos += weights[i];
                samples++;
            }
        }
        b.Quality!.Samples = samples;
        if (samples > 0)
            b.AddComment($"dotnet-pprof: {sampledNanos / samples / 1000} us per sample on average (the SampleProfiler aims at 1000)");
        b.AddComment("dotnet-pprof thread samples: " + string.Join(" ", stateCounts.Select(kv => $"{kv.Key}={kv.Value}")));
        return b;
    }

    /// <summary>
    /// PROTOTYPE. The cpu profile with the OS's CPU time: between two readings, each thread's CPU time goes to the
    /// stacks the runtime sampled there. First to the samples in managed code; what is left to the samples outside it
    /// (native code under a P/Invoke, or a wait: only the CPU time tells them apart); the rest to one frame.
    /// </summary>
    private static ProfileBuilder ConvertCpu(TraceLog log, SourceLines lines, RecordingWindow window, int[] ownThreads, EventPipe.ThreadCpuLog cpu)
    {
        var b = new ProfileBuilder()
            .WithQuality(ProfileSource.Runtime)
            .AddSampleType("samples", "count")
            .AddSampleType("cpu", "nanoseconds")
            .SetPeriod("cpu", "nanoseconds", SampleIntervalNanos)
            .AddComment("dotnet-pprof: CPU time from the OS per thread, given to the stacks the .NET runtime sampled (PROTOTYPE)");
        var readings = cpu.Readings;
        var byThread = new Dictionary<int, List<(long Ticks, long Time, ulong[] Stack, bool Managed)>>();
        var stacks = new StackSet();
        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != SampleProfilerProvider || !window.Contains(Ticks(ev)) || ownThreads.Contains(ev.ThreadID)) continue;
            var managed = System.Convert.ToInt32(ev.PayloadByName("Type") ?? 0) == 2;
            var stack = Stack(b, lines, ev.CallStack(), leaf: null, sampledIP: true);
            if (!byThread.TryGetValue(ev.ThreadID, out var list)) byThread[ev.ThreadID] = list = [];
            list.Add((Ticks(ev), (long)(ev.TimeStampRelativeMSec * 1_000_000), stacks.Intern(stack), managed));
        }
        long samples = 0, osNanos = 0, managedNanos = 0, nativeNanos = 0, unsampledNanos = 0, sampledManaged = 0, stretchedNanos = 0;
        var noCpu = 0;
        var sums = new Dictionary<(int Tid, ulong[] Stack), double>();
        void Add(int tid, ulong[] stack, double nanos)
        {
            if (nanos <= 0 || stack.Length == 0) return;
            sums[(tid, stack)] = sums.GetValueOrDefault((tid, stack)) + nanos;
        }
        var unsampled = b.Location("[cpu time without a sample]");
        // Every thread the OS knows, also one the runtime never sampled.
        var tids = byThread.Keys.Union(readings.SelectMany(r => r.Nanos.Keys)).Distinct().Where(t => !ownThreads.Contains(t)).ToArray();
        foreach (var tid in tids)
        {
            byThread.TryGetValue(tid, out var list);
            list ??= [];
            var weights = SampleIntervals.Weights(list.Select(s => s.Time).ToList(), SampleIntervalNanos);
            var next = 0;
            for (var r = 0; r + 1 < readings.Count; r++)
            {
                var known = readings[r].Nanos.TryGetValue(tid, out var c0) & readings[r + 1].Nanos.TryGetValue(tid, out var c1);
                var last = r + 2 == readings.Count;
                var first = next;
                while (next < list.Count && (last || list[next].Ticks < readings[r + 1].Ticks)) next++;
                double m = 0, e = 0;
                for (var i = first; i < next; i++) { if (list[i].Managed) m += weights[i]; else e += weights[i]; }
                sampledManaged += (long)m;
                if (!known)
                {
                    // A thread that began or ended between the readings: as the runtime's sampler has it.
                    if (next > first) noCpu++;
                    for (var i = first; i < next; i++) if (list[i].Managed) { Add(tid, list[i].Stack, weights[i]); managedNanos += weights[i]; }
                    continue;
                }
                double c = Math.Max(0, c1 - c0);
                osNanos += (long)c;
                // Managed samples first, then the ones outside managed code; CPU time beyond both (a GC or the JIT on
                // this thread, where the runtime takes no sample) goes to the same samples in proportion.
                var fm = m <= 0 ? 0 : Math.Min(1, c / m);
                var rest = c - m * fm;
                var fe = e <= 0 ? 0 : Math.Min(1, rest / e);
                rest -= e * fe;
                var given = m * fm + e * fe;
                var up = given > 0 && rest > 0 ? 1 + rest / given : 1;
                if (up > 1) { stretchedNanos += (long)rest; rest = 0; }
                for (var i = first; i < next; i++)
                {
                    var w = weights[i] * (list[i].Managed ? fm : fe) * up;
                    Add(tid, list[i].Stack, w);
                    if (list[i].Managed) managedNanos += (long)w; else nativeNanos += (long)w;
                }
                if (rest > 0)
                {
                    var name = "?";
                    try { if (OperatingSystem.IsLinux()) name = File.ReadAllText($"/proc/self/task/{tid}/comm").Trim(); } catch (IOException) { }
                    Add(tid, [b.Location($"[thread {name}{(list.Count == 0 ? ", never sampled" : "")}]"), unsampled], rest); unsampledNanos += (long)rest;
                }
            }
        }
        foreach (var ((tid, stack), nanos) in sums)
        {
            b.AddSample(stack, [1, (long)Math.Round(nanos)], [("thread", null, tid)]);
            samples++;
        }
        b.Quality!.Samples = byThread.Values.Sum(l => (long)l.Count);
        b.AddComment($"dotnet-pprof cpu: os={osNanos / 1_000_000}ms sampled_managed={sampledManaged / 1_000_000}ms -> managed={managedNanos / 1_000_000}ms native={nativeNanos / 1_000_000}ms " +
            $"(stretched {stretchedNanos / 1_000_000}ms) unsampled={unsampledNanos / 1_000_000}ms readings={readings.Count} threads_without_cpu={noCpu}");
        return b;
    }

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

    private static ProfileBuilder ConvertAllocs(TraceLog log, SourceLines lines, RecordingWindow window, int[] ownThreads)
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
            if (ev.ProviderName != RuntimeProvider || !IsAllocationSample(ev) || !window.Contains(Ticks(ev)) || ownThreads.Contains(ev.ThreadID)) continue;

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

    private static ProfileBuilder ConvertContention(TraceLog log, SourceLines lines, RecordingWindow window, int[] ownThreads)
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
            if (ev.ProviderName != RuntimeProvider || ownThreads.Contains(ev.ThreadID)) continue;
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
        string? callee = null; // the frame called by this one, to tell inlined methods (see CallSites)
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
            atLeaf = false;
            b.Names.Count(unnamed ? name : null);

            var shortName = ShortName(name);
            var f = lines.Get(address, caller: !first, callee);
            ids.Add(b.Location(shortName, f.File ?? module, f.Line, systemName: name,
                inlined: f.InlinedName is null ? null : (f.InlinedName, f.InlinedFile ?? "")));
            callee = shortName;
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
