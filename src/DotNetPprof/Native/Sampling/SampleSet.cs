namespace DotNetPprof.Native.Sampling;

/// <summary>
/// Where an OS sampler puts what it records: raw instruction addresses, leaf first, per thread.
/// Equal stacks of one thread are merged as they arrive, so memory grows with the number of distinct stacks,
/// not with the length of the recording. This is the boundary between the OS-specific part (the sampler)
/// and the shared part (symbols and pprof).
/// </summary>
internal sealed class SampleSet
{
    private readonly Dictionary<StackKey, (long Count, long Value)> _counts = new();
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
        Samples++;
        var probe = new StackKey(tid, stack.ToArray());
        var (count, sum) = _counts.GetValueOrDefault(probe);
        _counts[probe] = (count + 1, sum + value);
    }

    public void NameThread(int tid, string name) => _threadNames[tid] = name;

    private readonly struct StackKey(int tid, ulong[] stack) : IEquatable<StackKey>
    {
        public int Tid { get; } = tid;
        public ulong[] Stack { get; } = stack;

        public bool Equals(StackKey other) => Tid == other.Tid && Stack.AsSpan().SequenceEqual(other.Stack);
        public override bool Equals(object? obj) => obj is StackKey k && Equals(k);

        public override int GetHashCode()
        {
            var h = new HashCode();
            h.Add(Tid);
            foreach (var x in Stack) h.Add(x);
            return h.ToHashCode();
        }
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
