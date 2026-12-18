namespace DotNetPprof;

public enum ProfileKind
{
    /// <summary>Samples of threads that run managed code (an on-CPU approximation).</summary>
    Cpu,
    /// <summary>Samples of all managed threads, also blocked or waiting ones (wall clock).</summary>
    Wall,
    /// <summary>Allocation sampling (GC AllocationTick, about every 100 KB per heap).</summary>
    Allocs,
    /// <summary>Lock contention: count and wait time, at the stack that waited.</summary>
    Mutex,
}

/// <summary>Another profile is being recorded in this process. Like Go, only one runs at a time.</summary>
public sealed class ProfilerBusyException(string message) : Exception(message);

/// <summary>The runtime's diagnostics port cannot be reached, so no EventPipe session can start.</summary>
public sealed class ProfilerUnavailableException(string message, Exception inner) : Exception(message, inner);
