using DotNetPprof.Native.Symbols;
using System.Runtime.InteropServices;

namespace DotNetPprof.Native.Sampling;

/// <summary>
/// Where an OS sampler puts what it records: raw instruction addresses, leaf first, per thread.
/// Equal stacks of one thread are merged as they arrive, so memory grows with the number of distinct stacks,
/// not with the length of the recording. This is the boundary between the OS-specific part (the sampler)
/// and the shared part (symbols and pprof).
/// </summary>
internal sealed class SampleSet
{
    private readonly Dictionary<StackKey, (long Count, long Value)> _counts = new(StackKeyComparer.Instance);
    private readonly Dictionary<StackKey, (long Count, long Value)>.AlternateLookup<StackProbe> _lookup;

    public SampleSet() => _lookup = _counts.GetAlternateLookup<StackProbe>();
    private readonly Dictionary<int, string> _threadNames = new();

    /// <summary>Nanoseconds one sample stands for (CPU or wall time), or 1 when each sample carries its own value.</summary>
    public required long PeriodNanos { get; init; }

    /// <summary>
    /// Marks the last address of a stack as the link register of the sample (arm64), not a frame: a leaf that
    /// saved no frame record has its caller only there. The converter decides whether it is a frame.
    /// </summary>
    public const ulong LinkRegisterTag = 1UL << 63;

    /// <summary>
    /// A word after the frames, not a frame: the caller of the OSR method in the frame before <paramref name="frame"/>, which
    /// has <paramref name="frame"/>, the method's tier-0 code, in its place. The converter decides whether it is one.
    /// </summary>
    public static ulong OsrCaller(int frame, ulong caller) => OsrCallerTag | (ulong)frame << 56 | caller;

    public const ulong OsrCallerTag = 3UL << 62; // user addresses are below MaxAddress, a link register has only the first bit
    public const ulong MaxAddress = 1UL << 56;
    public const int MaxOsrCallerFrame = 63;

    public static bool IsOsrCaller(ulong word, out int frame, out ulong caller)
    {
        (frame, caller) = ((int)(word >> 56) & 63, word & (MaxAddress - 1));
        return (word & OsrCallerTag) == OsrCallerTag;
    }

    /// <summary>The address in a word of a stack, whatever it stands for.</summary>
    public static ulong AddressOf(ulong word) => IsOsrCaller(word, out _, out var caller) ? caller : word & ~LinkRegisterTag;

    /// <summary>The leaf of a sample taken while the thread ran in the kernel (a system call, a page fault). No user address is this high.</summary>
    public const ulong KernelFrame = 0x7FFF_FFFF_FFFF_F000UL;

    /// <summary>The root of a stack the kernel cut at its depth limit (kernel.perf_event_max_stack): the callers above are missing.</summary>
    public const ulong TruncatedFrame = 0x7FFF_FFFF_FFFF_F020UL;

    /// <summary>The one frame of the kernel time that could not be sampled (perf_event_paranoid 2): measured, not attributed.</summary>
    public const ulong UnsampledKernelFrame = 0x7FFF_FFFF_FFFF_F010UL;

    /// <summary>The one frame of CPU time that the OS counted for a thread, and that no sample has.</summary>
    public const ulong WithoutSampleFrame = 0x7FFF_FFFF_FFFF_F030UL;

    /// <summary>What a frame shows that is none of the program's code, or null for an address.</summary>
    public static string? MarkerName(ulong address) => address switch
    {
        KernelFrame => "[kernel]",
        TruncatedFrame => "[truncated]",
        UnsampledKernelFrame => "[kernel, not sampled]",
        WithoutSampleFrame => "[cpu time without a sample]",
        _ => null,
    };

    /// <summary>How much of the stack the sampler took with each sample (bytes), to read the callers of OSR methods in it (<see cref="OsrCallers"/>). 0: none.</summary>
    public int StackBytes { get; set; }

    /// <summary>Why <see cref="StackBytes"/> is 0 where this OS and architecture can have it, and what to do about it.</summary>
    public string? NoStackBytes { get; set; }

    /// <summary>
    /// Whether the walk of this sampler shows an OSR method twice and then steps over its caller (<see cref="OsrCallers"/>): a
    /// walk along the frame pointers on x64. The unwinder of Windows and a walk on arm64 show the call once, with its caller
    /// (the tests find it so): a second frame of the method is another call there, a recursion.
    /// </summary>
    public bool OsrStepsOverItsCaller { get; init; } = OsrCallers.Supported && !OperatingSystem.IsWindows();

    public long Samples { get; private set; }
    /// <summary>The records the sampler read (samples, and context switches for the off-CPU sampler).</summary>
    public long Records { get; set; }
    /// <summary>The records the kernel dropped because the buffer was full.</summary>
    public long Lost { get; set; }
    /// <summary>Off-CPU intervals left out because their end may be among the lost records.</summary>
    public long Discarded { get; set; }

    /// <summary>
    /// Samples in this set whose stack was cut at the depth limit (<see cref="TruncatedFrame"/> is their root). Counted
    /// where a sample is added, so a sample that is left out does not count, and one in two sets counts in both.
    /// </summary>
    public long Truncated { get; private set; }

    // The link register and the callers of OSR methods, where there are any, come after the root.
    private static bool IsTruncated(ReadOnlySpan<ulong> stack)
    {
        while (stack.Length > 1 && (stack[^1] & LinkRegisterTag) != 0) stack = stack[..^1];
        return stack.Length > 0 && stack[^1] == TruncatedFrame;
    }

    /// <summary>The share of the records that the kernel dropped.</summary>
    public double LossRatio => Lost + Records == 0 ? 0 : (double)Lost / (Lost + Records);

    /// <summary>The share of the off-CPU intervals left out because their end may be among the lost records.</summary>
    public double DiscardedRatio => Discarded + Samples == 0 ? 0 : (double)Discarded / (Discarded + Samples);
    public long Throttled { get; set; }

    /// <summary>What the profile's reader should know, for example threads that could not be followed (comments and <see cref="RecordingQuality"/>).</summary>
    public List<QualityIssue> Notes { get; } = [];

    public void Note(QualityIssueKind kind, string message, bool degrades) => Notes.Add(new QualityIssue(kind, message, degrades));

    /// <summary>
    /// Every distinct stack of a thread with its count and its summed value (the period times the count, or what
    /// <see cref="Add(int, ReadOnlySpan{ulong}, long, int)"/> gave). The epoch tells which names of generated code
    /// were valid when the samples were taken (<see cref="JitCodeHistory"/>).
    /// </summary>
    public IEnumerable<(int Tid, int Epoch, ulong[] Stack, long Count, long Value)> Stacks =>
        _counts.Select(kv => (kv.Key.Tid, kv.Key.Epoch, kv.Key.Stack, kv.Value.Count, kv.Value.Value));

    public IReadOnlyDictionary<int, string> ThreadNames => _threadNames;

    /// <summary>Adds one sample. <paramref name="stack"/> is leaf first and is copied.</summary>
    public void Add(int tid, ReadOnlySpan<ulong> stack) => Add(tid, stack, PeriodNanos);

    /// <summary>Adds one sample with its own value, for example the time a thread was blocked.</summary>
    public void Add(int tid, ReadOnlySpan<ulong> stack, long value, int epoch = JitCodeHistory.LatestEpoch)
    {
        // The sampler calls this for every sample (1000 per second and thread): a stack seen before costs
        // one hash and one compare, and no allocation. Only a new stack is copied.
        Samples++;
        if (IsTruncated(stack)) Truncated++;
        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_lookup, new StackProbe(tid, epoch, stack), out _);
        entry = (entry.Count + 1, entry.Value + value);
    }

    /// <summary>Adds a measured value as <paramref name="count"/> samples at once.</summary>
    public void AddMeasured(int tid, ReadOnlySpan<ulong> stack, long count, long value)
    {
        Samples += count;
        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_lookup, new StackProbe(tid, JitCodeHistory.LatestEpoch, stack), out _);
        entry = (entry.Count + count, entry.Value + value);
    }

    public void NameThread(int tid, string name) => _threadNames[tid] = name;

    private readonly struct StackKey(int tid, int epoch, ulong[] stack)
    {
        public int Tid { get; } = tid;
        public int Epoch { get; } = epoch;
        public ulong[] Stack { get; } = stack;
    }

    /// <summary>A stack being looked up, not copied yet.</summary>
    private readonly ref struct StackProbe(int tid, int epoch, ReadOnlySpan<ulong> stack)
    {
        public readonly int Tid = tid;
        public readonly int Epoch = epoch;
        public readonly ReadOnlySpan<ulong> Stack = stack;
    }

    private sealed class StackKeyComparer : IEqualityComparer<StackKey>, IAlternateEqualityComparer<StackProbe, StackKey>
    {
        public static readonly StackKeyComparer Instance = new();

        public bool Equals(StackKey x, StackKey y) => x.Tid == y.Tid && x.Epoch == y.Epoch && x.Stack.AsSpan().SequenceEqual(y.Stack);
        public int GetHashCode(StackKey key) => SampleSet.Hash(key.Tid ^ (key.Epoch.GetHashCode() * 0x3D), key.Stack);
        public bool Equals(StackProbe probe, StackKey key) => probe.Tid == key.Tid && probe.Epoch == key.Epoch && probe.Stack.SequenceEqual(key.Stack);
        public int GetHashCode(StackProbe probe) => SampleSet.Hash(probe.Tid ^ (probe.Epoch.GetHashCode() * 0x3D), probe.Stack);
        public StackKey Create(StackProbe probe) => new(probe.Tid, probe.Epoch, probe.Stack.ToArray());

    }

    /// <summary>The hash of a stack. Addresses differ in their low bits: multiply and rotate per frame (an xxHash round).</summary>
    internal static int Hash(int tid, ReadOnlySpan<ulong> stack)
    {
        var h = (ulong)(uint)tid * 0x9E3779B97F4A7C15UL;
        foreach (var x in stack) h = ulong.RotateLeft(h ^ (x * 0xC2B2AE3D27D4EB4FUL), 31) * 0x9E3779B97F4A7C15UL;
        return (int)(h ^ (h >> 32));
    }
}

/// <summary>
/// The OS-specific half of a native CPU profile: it samples the threads of this process and hands back
/// raw addresses. Linux uses perf_event_open, macOS and Windows suspend the threads that run for a moment.
/// </summary>
internal interface ISampleSource : IDisposable
{
    /// <summary>Starts sampling. Throws <see cref="ProfilerUnavailableException"/> when the OS refuses.</summary>
    void Start();

    /// <summary>
    /// Every part of the recording runs now: the samples count from <paramref name="start"/> on (a
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp), or from a little later, if the source is not ready then.
    /// Returns the time from which they count: the recording begins there.
    /// </summary>
    long OpenWindow(long start);

    /// <summary>
    /// The samples up to <paramref name="end"/> count, which is now, or up to a moment later, if it took the source that long.
    /// Returns the time up to which they count: the recording ends there. <see cref="Stop"/> follows.
    /// </summary>
    long CloseWindow(long end);

    /// <summary>How the cpu profile was made, for its comments.</summary>
    string CpuComment { get; }

    /// <summary>
    /// Stops sampling and returns everything recorded. What the profile's reader should know and only this source can
    /// say (samples lost, stacks cut, and what to do about it) is in the set's <see cref="SampleSet.Notes"/>.
    /// </summary>
    SampleSet Stop();
}
