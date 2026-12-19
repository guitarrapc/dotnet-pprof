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

    public long Samples { get; private set; }
    public long Lost { get; set; }
    public long Throttled { get; set; }

    /// <summary>Notes for the profile header, for example threads that could not be followed.</summary>
    public List<string> Notes { get; } = [];

    public IEnumerable<(int Tid, ulong[] Stack, long Count)> Stacks =>
        _counts.Select(kv => (kv.Key.Tid, kv.Key.Stack, kv.Value.Count));

    /// <summary>The summed values per stack: the period times the count, or what <see cref="Add(int, ReadOnlySpan{ulong}, long)"/> gave.</summary>
    public long ValueOf(int tid, ulong[] stack) => _counts[new StackKey(tid, stack)].Value;

    public IReadOnlyDictionary<int, string> ThreadNames => _threadNames;

    /// <summary>Adds one sample. <paramref name="stack"/> is leaf first and is copied.</summary>
    public void Add(int tid, ReadOnlySpan<ulong> stack) => Add(tid, stack, PeriodNanos);

    /// <summary>Adds one sample with its own value, for example the time a thread was blocked.</summary>
    public void Add(int tid, ReadOnlySpan<ulong> stack, long value)
    {
        // The sampler calls this for every sample (1000 per second and thread): a stack seen before costs
        // one hash and one compare, and no allocation. Only a new stack is copied.
        Samples++;
        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_lookup, new StackProbe(tid, stack), out _);
        entry = (entry.Count + 1, entry.Value + value);
    }

    public void NameThread(int tid, string name) => _threadNames[tid] = name;

    private readonly struct StackKey(int tid, ulong[] stack)
    {
        public int Tid { get; } = tid;
        public ulong[] Stack { get; } = stack;
    }

    /// <summary>A stack being looked up, not copied yet.</summary>
    private readonly ref struct StackProbe(int tid, ReadOnlySpan<ulong> stack)
    {
        public readonly int Tid = tid;
        public readonly ReadOnlySpan<ulong> Stack = stack;
    }

    private sealed class StackKeyComparer : IEqualityComparer<StackKey>, IAlternateEqualityComparer<StackProbe, StackKey>
    {
        public static readonly StackKeyComparer Instance = new();

        public bool Equals(StackKey x, StackKey y) => x.Tid == y.Tid && x.Stack.AsSpan().SequenceEqual(y.Stack);
        public int GetHashCode(StackKey key) => SampleSet.Hash(key.Tid, key.Stack);
        public bool Equals(StackProbe probe, StackKey key) => probe.Tid == key.Tid && probe.Stack.SequenceEqual(key.Stack);
        public int GetHashCode(StackProbe probe) => SampleSet.Hash(probe.Tid, probe.Stack);
        public StackKey Create(StackProbe probe) => new(probe.Tid, probe.Stack.ToArray());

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
/// raw addresses. Linux uses perf_event_open; Windows (ETW or thread suspension) and macOS (Mach thread
/// state) can implement the same contract later.
/// </summary>
internal interface ISampleSource : IDisposable
{
    /// <summary>Starts sampling. Throws <see cref="ProfilerUnavailableException"/> when the OS refuses.</summary>
    void Start();

    /// <summary>Stops sampling and returns everything recorded.</summary>
    SampleSet Stop();
}
