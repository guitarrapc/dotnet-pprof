using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling.Linux;

namespace DotNetPprof;

/// <summary>
/// The profiler's own threads that run while it records: the readers of the OS samplers and of the runtime's events.
/// Their work is not the app's, so no profile counts them, whichever source it comes from.
/// </summary>
internal static partial class ProfilerThreads
{
    // Replaced, never changed: read for every record without a lock. A few threads at most, so a scan is cheapest.
    private static volatile int[] s_ids = [];
    private static readonly Lock Gate = new();
    private static long s_copySystemNanos;

    /// <summary>The OS ids of the threads that run now.</summary>
    public static int[] Ids => s_ids;

    public static bool Contains(int id) => s_ids.AsSpan().Contains(id);

    /// <summary>
    /// Adds the calling thread and returns its OS id, the one that the kernel's records and the runtime's events have
    /// (0 where it is not known; the thread is not left out then).
    /// </summary>
    public static int AddCurrent()
    {
        var id = CurrentId();
        if (id != 0)
            lock (Gate) s_ids = [.. s_ids, id];
        return id;
    }

    public static void Remove(int id)
    {
        lock (Gate) s_ids = [.. s_ids.Where(i => i != id)];
    }

    /// <summary>
    /// The kernel time that copying the runtime's events has taken in this process so far (Linux), for the kernel time
    /// that is measured and not sampled: see <see cref="Native.NativeRecording"/>.
    /// </summary>
    public static long CopySystemNanos => Volatile.Read(ref s_copySystemNanos);

    public static void AddCopySystemTime(long nanos) => Interlocked.Add(ref s_copySystemNanos, nanos);

    private static int CurrentId()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return LinuxInterop.GetTid();
            if (OperatingSystem.IsWindows()) return (int)GetCurrentThreadId();
            // The runtime writes the 64-bit id, and TraceEvent keeps its low half.
            if (OperatingSystem.IsMacOS()) return pthread_threadid_np(0, out var id) == 0 ? unchecked((int)id) : 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return 0;
    }

    [LibraryImport("kernel32")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("libSystem")]
    private static partial int pthread_threadid_np(nint thread, out ulong id);
}
