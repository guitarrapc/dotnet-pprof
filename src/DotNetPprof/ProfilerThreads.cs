using System.Diagnostics;
using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling.Linux;

namespace DotNetPprof;

/// <summary>
/// A thread of the profiler and the time it ran, in ticks of <see cref="Stopwatch"/>. The id alone does not tell whose an
/// event is: Windows soon gives the id of a thread that ended to a new one, so a thread that the profiler starts to stop a
/// recording can have the id of a thread of the app that was recorded.
/// </summary>
internal sealed class ProfilerThread(int id, long since)
{
    // A thread says that it ends a moment before it does. Linux and macOS give its id to no other thread that soon: there the
    // moment is the profiler's too; it can be long where no core is free (over 100 ms on a virtual Mac).
    // On Windows it stays in the profile (a sample at most), rather than a thread of the app left out.
    private static readonly long Ending = OperatingSystem.IsWindows() ? 0 : Stopwatch.Frequency;

    private long _until = long.MaxValue;

    public int Id => id;

    public void Ended() => Interlocked.CompareExchange(ref _until, Stopwatch.GetTimestamp() + Ending, long.MaxValue);

    /// <summary>Whether what thread <paramref name="threadId"/> did at that time was the profiler's work.</summary>
    public bool Was(int threadId, long at) => threadId == id && at >= since && at <= Volatile.Read(ref _until);
}

/// <summary>
/// The profiler's threads of a recording: those that run when it begins, and every one that begins until this is disposed,
/// also when it has ended before the recording is read (the reader of the CPU time, all threads of another recording).
/// </summary>
internal sealed class ProfilerThreadWatch : IDisposable
{
    // Replaced, never changed, as the list it comes from.
    private volatile ProfilerThread[] _threads = [];

    public IReadOnlyList<ProfilerThread> Threads => _threads;

    /// <summary>Only under the lock of <see cref="ProfilerThreads"/>.</summary>
    internal void Add(params ProfilerThread[] threads) => _threads = [.. _threads, .. threads];

    public void Dispose() => ProfilerThreads.Unwatch(this);
}

/// <summary>
/// The profiler's own threads that run while it records: the readers of the OS samplers and of the runtime's events.
/// Their work is not the app's, so no profile counts them, whichever source it comes from.
/// </summary>
internal static partial class ProfilerThreads
{
    // Replaced, never changed: read for every record without a lock. A few threads at most, so a scan is cheapest.
    private static volatile ProfilerThread[] s_threads = [];
    private static readonly Lock Gate = new();
    private static long s_copySystemNanos;

    private static readonly List<ProfilerThreadWatch> Watches = [];

    /// <summary>For a recording, before it begins.</summary>
    public static ProfilerThreadWatch Watch()
    {
        var watch = new ProfilerThreadWatch();
        lock (Gate)
        {
            watch.Add(s_threads);
            Watches.Add(watch);
        }
        return watch;
    }

    /// <summary>For tests: the watches that nobody has disposed.</summary>
    internal static int WatchCount { get { lock (Gate) return Watches.Count; } }

    internal static void Unwatch(ProfilerThreadWatch watch)
    {
        lock (Gate) Watches.Remove(watch);
    }

    public static bool Contains(int id)
    {
        foreach (var thread in s_threads) if (thread.Id == id) return true;
        return false;
    }

    /// <summary>Whether what a thread did at a time (<see cref="Stopwatch"/> ticks) was the work of one of these threads.</summary>
    public static bool Did(this IReadOnlyList<ProfilerThread> threads, int threadId, long at)
    {
        for (var i = 0; i < threads.Count; i++) if (threads[i].Was(threadId, at)) return true;
        return false;
    }

    /// <summary>
    /// Adds the calling thread with its OS id, the one that the kernel's records and the runtime's events have
    /// (0 where it is not known; the thread is not left out then).
    /// </summary>
    /// <param name="since">A time before the thread was started, where its creator knows one: from then on its id is the profiler's.</param>
    public static ProfilerThread AddCurrent(long? since = null) => Add(CurrentId(), since ?? Stopwatch.GetTimestamp());

    internal static ProfilerThread Add(int id, long since)
    {
        var thread = new ProfilerThread(id, since);
        if (id != 0)
            lock (Gate)
            {
                s_threads = [.. s_threads, thread];
                foreach (var watch in Watches) watch.Add(thread);
            }
        return thread;
    }

    public static void Remove(ProfilerThread? thread)
    {
        thread?.Ended();
        lock (Gate) s_threads = [.. s_threads.Where(t => t != thread)];
    }

    /// <summary>
    /// The kernel time that copying the runtime's events has taken in this process so far (Linux), for the kernel time
    /// that is measured and not sampled: see <see cref="Native.NativeRecording"/>.
    /// </summary>
    public static long CopySystemNanos => Volatile.Read(ref s_copySystemNanos);

    public static void AddCopySystemTime(long nanos) => Interlocked.Add(ref s_copySystemNanos, nanos);

    /// <summary>
    /// Runs the work on a thread of its own and not on the thread pool, whose threads can all be blocked: that is often
    /// what is being profiled, and the work would never start. So the work must not wait for the pool either. A caller
    /// that waits for the task synchronously needs no pool thread. Where the OS gives no thread, the caller does the work.
    /// </summary>
    public static Task<T> Run<T>(string name, Func<T> work)
    {
        var before = Stopwatch.GetTimestamp();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Work()
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        }
        // The thread is the profiler's own; the caller's, which does the work where there is no thread, is not.
        void OwnThread()
        {
            var thread = AddCurrent(before);
            try { Work(); }
            finally { Remove(thread); }
        }
        try { new Thread(OwnThread) { IsBackground = true, Name = name }.UnsafeStart(); }
        catch (OutOfMemoryException) { Work(); } // what the runtime throws at a limit of threads (ulimit -u, a container's pids)
        return done.Task;
    }

    internal static int CurrentId()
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
