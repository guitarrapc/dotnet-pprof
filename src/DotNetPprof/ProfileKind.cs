namespace DotNetPprof;

public enum ProfileKind
{
    /// <summary>
    /// On-CPU time. On Linux, macOS and Windows x64: every thread, all code, the time in the kernel included. Elsewhere
    /// the runtime's approximation (threads running managed code), marked so in the profile's comments.
    /// </summary>
    Cpu,
    /// <summary>Samples of all managed threads, also blocked or waiting ones (wall clock).</summary>
    Wall,
    /// <summary>
    /// Allocations: a random sample of the objects (GC AllocationSampled, about one per 100 KB), each scaled to the
    /// objects and bytes it stands for, so alloc_objects and alloc_space are unbiased estimates.
    /// </summary>
    Allocs,
    /// <summary>Lock contention: count and wait time, at the stack that waited.</summary>
    Mutex,
    /// <summary>
    /// Live heap: the sampled allocations of the recording that are still alive at its end (after a full GC),
    /// by allocation stack. Like Go's heap profile (inuse_space), limited to the recording window, so it shows
    /// what the app keeps while it runs: the shape of a leak. In-process only.
    /// </summary>
    Heap,
    /// <summary>
    /// Off-CPU time, like Go's block profile: where threads leave the CPU without being preempted (a lock, I/O,
    /// a sleep, a wait) and how long they stay off. Sampled by the OS (Linux perf_event context switches), so it
    /// works the same under JIT and NativeAOT. Needs kernel.perf_event_paranoid 1 or lower (or CAP_PERFMON).
    /// </summary>
    Block,
    /// <summary>
    /// A CPU or kernel event (<see cref="PprofOptions.Event"/>): cycles, instructions, cache or TLB misses, page faults.
    /// Sampled by the OS (Linux perf_event) every so many occurrences in a thread, at the stack where they happen.
    /// Hardware events need a PMU, which many VMs do not expose.
    /// </summary>
    Event,
}

/// <summary>Who takes the samples of the CPU profile.</summary>
public enum CpuSampler
{
    /// <summary>
    /// The OS on Linux (JIT and NativeAOT) and on macOS (JIT), where it can sample the current process. Under JIT, where it
    /// cannot (another OS, another process, perf_event refused), as <see cref="Runtime"/>; where the OS sampler was
    /// refused the profile is degraded (<see cref="QualityIssueKind.SamplerFallback"/>) and says how to allow it.
    /// On Windows it is <see cref="Runtime"/>: the Windows sampler stops threads of the app for some microseconds, so
    /// it runs only where <see cref="Os"/> asks for it.
    /// </summary>
    Auto,
    /// <summary>
    /// The .NET runtime's SampleProfiler (EventPipe) for where each thread was, with source lines, and the CPU time
    /// that the OS counted for the thread for how much it used. Totals and functions that run for milliseconds are
    /// right; the share of a function is approximate where code runs for a few milliseconds or less at a time, and native code has
    /// no frames of its own (<see cref="QualityIssueKind.RuntimeSampler"/>). JIT only.
    /// </summary>
    Runtime,
    /// <summary>
    /// The operating system: the real CPU time of every thread, also in native libraries and in code generated at run
    /// time. Linux (JIT and NativeAOT): perf_event, with an address per frame (-addresses, -disasm); call stacks follow
    /// frame pointers, and under JIT the names of managed code come from the runtime's jitdump, turned on for the
    /// recording. macOS and Windows x64 (JIT): the threads that are on a CPU are stopped for some microseconds, about
    /// every millisecond (macOS) or some hundred times a second for the whole process (Windows); on Windows only this
    /// value turns that sampler on. Refused elsewhere for now.
    /// </summary>
    Os,
}

/// <summary>Another profile is being recorded in this process. Like Go, only one runs at a time.</summary>
public sealed class ProfilerBusyException(string message) : Exception(message);

/// <summary>The runtime's diagnostics port cannot be reached, so no EventPipe session can start.</summary>
public sealed class ProfilerUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The OS dropped so many of the recorded events (its buffers were full) that the profile's values would be wrong,
/// so it is not written. The other profiles of the same recording are.
/// </summary>
public sealed class ProfileDataLostException : Exception
{
    public ProfileDataLostException(string message) : base(message) { }

    internal ProfileDataLostException(string message, RecordingQuality quality) : base(message) => Quality = quality;

    /// <summary>What was recorded before the profile was refused: how much was lost, and why.</summary>
    public RecordingQuality? Quality { get; }
}
