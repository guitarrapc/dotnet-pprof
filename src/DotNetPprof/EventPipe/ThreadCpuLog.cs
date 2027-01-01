using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DotNetPprof.EventPipe;

/// <summary>
/// The CPU time that the OS counted for each thread of a process, read about every <see cref="IntervalMs"/> ms while a
/// recording runs. The runtime's SampleProfiler says where a thread was; it cannot say how much CPU the thread used
/// (it counts a thread that waits for a core, and one that only waits in managed code, as running). The cpu profile
/// takes the amount from here and the place from there: <see cref="ProfileConverter"/>.
/// </summary>
internal sealed class ThreadCpuLog : IDisposable
{
    /// <summary>
    /// Short against the time a thread stays in one kind of work, long against the cost of a reading (a file per
    /// thread on Linux, a call per thread elsewhere).
    /// </summary>
    public const int IntervalMs = 20;

    private const int CostFactor = 25;
    private const int MaxIntervalMs = 200;

    /// <summary>A thread that was there at the reading before and is gone now.</summary>
    public const long Gone = -1;

    /// <summary>A thread that was there at this reading, but its CPU time could not be read (on Linux: no free file descriptor).</summary>
    public const long Unread = -2;

    private readonly IThreadCpuSource _source;
    private readonly List<long> _ticks = [];
    private readonly Dictionary<int, ThreadCpu> _threads = [];
    private readonly Dictionary<int, long> _now = [];
    private readonly HashSet<int> _sessionThreads = [];
    // No spinning before the wait: it is waited for every 20 ms, and a library does not burn CPU time to wait.
    private readonly ManualResetEventSlim _stop = new(false, spinCount: 0);
    private readonly Lock _gate = new();
    private Thread? _reader;
    private bool _stopped;

    /// <summary>The Stopwatch timestamp of each reading.</summary>
    public IReadOnlyList<long> Ticks => _ticks;

    /// <summary>What was read for each thread, by its OS id (the one in the runtime's events).</summary>
    public IReadOnlyDictionary<int, ThreadCpu> Threads => _threads;

    /// <summary>The OS id of the thread that reads, which is the profiler's own (0 before it runs).</summary>
    public int ReaderThreadId { get; private set; }

    internal ThreadCpuLog(IThreadCpuSource source) => _source = source;

    /// <summary>A log made of readings, for tests.</summary>
    internal static ThreadCpuLog Of(params (long Ticks, (int Tid, long Nanos)[] Threads)[] readings)
    {
        var source = new FixedSource();
        var log = new ThreadCpuLog(source);
        foreach (var (ticks, threads) in readings)
        {
            source.Next = threads;
            log.Read(ticks);
        }
        return log;
    }

    /// <summary>Tests only: as on an OS where the CPU time of a thread cannot be read.</summary>
    internal static bool TestUnavailable;

    /// <summary>
    /// The threads that appeared between <see cref="Prepare"/> and <see cref="Begin"/>, while the runtime started its
    /// session: its own threads that take and write the samples are among them.
    /// </summary>
    public IReadOnlySet<int> SessionThreads => _sessionThreads;

    /// <summary>
    /// A first look at the threads of the process, before the runtime's session starts, or null where the OS has no
    /// way that we know to read a thread's CPU time. Nothing is read in between until <see cref="Begin"/>.
    /// </summary>
    public static ThreadCpuLog? Prepare(int pid)
    {
        if (TestUnavailable) return null;
        IThreadCpuSource? source = null;
        try
        {
            if (OperatingSystem.IsLinux()) source = new LinuxThreadCpu(pid);
            else if (OperatingSystem.IsWindows()) source = new WindowsThreadCpu(pid);
            else if (OperatingSystem.IsMacOS()) source = new MacThreadCpu(pid);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) { }
        if (source is null) return null;
        var log = new ThreadCpuLog(source);
        log.Read(Stopwatch.GetTimestamp());
        return log;
    }

    /// <summary>The runtime's session runs: the readings begin.</summary>
    public void Begin()
    {
        HashSet<int> before;
        lock (_gate) before = [.. _threads.Keys];
        Read(Stopwatch.GetTimestamp());
        lock (_gate)
        {
            if (_ticks.Count >= 2) // both readings worked
                foreach (var tid in _threads.Keys) if (!before.Contains(tid)) _sessionThreads.Add(tid);
        }
        // Above the app's threads: with more busy threads than cores, which is when the readings matter most, a
        // reader of normal priority waits for a core like the others, and the readings come many intervals apart.
        var starting = Stopwatch.GetTimestamp();
        _reader = new Thread(() => Loop(starting)) { IsBackground = true, Name = "dotnet-pprof cpu time", Priority = ThreadPriority.Highest };
        try { _reader.UnsafeStart(); }
        catch (OutOfMemoryException) { _reader = null; } // no thread to be had: the readings at the start and the end remain
    }

    private void Loop(long starting)
    {
        var thread = ProfilerThreads.AddCurrent(starting);
        ReaderThreadId = thread.Id;
        try
        {
            // A reading costs more with more threads: the pause grows with it, so that reading stays below about
            // 4 % of one core (measured on Linux: 0.4 ms for 25 threads, 1.6 ms for 215).
            var wait = IntervalMs;
            while (!_stop.Wait(wait))
            {
                var reading = Stopwatch.GetTimestamp();
                Read(reading);
                wait = Math.Clamp((int)(Stopwatch.GetElapsedTime(reading).TotalMilliseconds * CostFactor), IntervalMs, MaxIntervalMs);
            }
        }
        finally { ProfilerThreads.Remove(thread); }
    }

    /// <summary>Forgets what was read so far and reads again: the log begins now.</summary>
    public void Restart()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _ticks.Clear();
            _threads.Clear();
        }
        Read(Stopwatch.GetTimestamp());
    }

    /// <summary>The last reading. The log does not change after it.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stop.Set();
        }
        _reader?.Join();
        Read(Stopwatch.GetTimestamp());
        lock (_gate)
        {
            _stopped = true;
            // A thread is named a moment after it starts, so the name from its first reading can be the process's.
            foreach (var (tid, thread) in _threads)
                if (thread.Values[^1].Nanos != Gone && _source.Name(tid) is { } name) thread.Name = name;
            _source.Finish(_threads);
        }
        _source.Dispose();
    }

    public void Dispose() => Stop();

    private void Read(long ticks)
    {
        lock (_gate)
        {
            if (_stopped) return;
            _now.Clear();
            try { _source.Read(_now); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
                or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // A reading that failed says nothing: not that the threads are gone.
                return;
            }
            var reading = _ticks.Count;
            _ticks.Add(ticks);
            foreach (var (tid, nanos) in _now)
            {
                if (!_threads.TryGetValue(tid, out var thread)) _threads[tid] = thread = new ThreadCpu(_source.Name(tid));
                // Only what changed is kept: most threads of a process do nothing most of the time. A reading that failed is always
                // kept, as one that is missing here had the value of the one before.
                if (thread.Values.Count == 0 || thread.Values[^1].Nanos != nanos || nanos == Unread) thread.Values.Add((reading, nanos));
            }
            foreach (var (tid, thread) in _threads)
                if (thread.Values[^1].Nanos != Gone && !_now.ContainsKey(tid)) thread.Values.Add((reading, Gone));
        }
    }

    private sealed class FixedSource : IThreadCpuSource
    {
        public (int Tid, long Nanos)[] Next = [];
        public void Read(Dictionary<int, long> nanos) { foreach (var (tid, n) in Next) nanos[tid] = n; }
        public string? Name(int tid) => null;
        public void Dispose() { }
    }
}

/// <summary>The readings of one thread: its CPU nanoseconds at the readings where the value changed (or <see cref="ThreadCpuLog.Gone"/>), and every <see cref="ThreadCpuLog.Unread"/> one, oldest first.</summary>
internal sealed class ThreadCpu(string? name)
{
    public string? Name { get; set; } = name;
    public List<(int Reading, long Nanos)> Values { get; } = [];
}

internal interface IThreadCpuSource : IDisposable
{
    /// <summary>
    /// The CPU nanoseconds so far of every thread that the process has now, by OS thread id. <see cref="ThreadCpuLog.Unread"/>
    /// for a thread that is there and whose time cannot be read: one that is left out is taken to have ended.
    /// </summary>
    void Read(Dictionary<int, long> nanos);

    /// <summary>The name of a thread that the last reading had, where the OS knows one.</summary>
    string? Name(int tid);

    /// <summary>After the last reading: the values that could only be put into nanoseconds now.</summary>
    void Finish(IReadOnlyDictionary<int, ThreadCpu> threads) { }
}

/// <summary>/proc/&lt;pid&gt;/task/&lt;tid&gt;/schedstat: the nanoseconds the scheduler had the thread on a CPU.</summary>
internal sealed class LinuxThreadCpu(int pid) : IThreadCpuSource
{
    private readonly string _tasks = $"/proc/{pid}/task";

    /// <summary>For tests: reading this thread fails as without a free file descriptor.</summary>
    internal int FailingThread;

    public void Read(Dictionary<int, long> nanos)
    {
        Span<byte> buffer = stackalloc byte[64];
        foreach (var dir in Directory.EnumerateDirectories(_tasks))
        {
            if (!int.TryParse(Path.GetFileName(dir.AsSpan()), out var tid)) continue;
            try
            {
                if (tid == FailingThread) throw new IOException("(test)");
                using var file = File.OpenHandle(dir + "/schedstat");
                var read = RandomAccess.Read(file, buffer, 0);
                var text = buffer[..read];
                var space = text.IndexOf((byte)' ');
                if (space > 0 && System.Buffers.Text.Utf8Parser.TryParse(text[..space], out long value, out _)) nanos[tid] = value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (Directory.Exists(dir)) nanos[tid] = ThreadCpuLog.Unread; // else it ended meanwhile
            }
        }
    }

    public string? Name(int tid)
    {
        try { return File.ReadAllText($"{_tasks}/{tid}/comm").Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose() { }
}

/// <summary>
/// QueryThreadCycleTime on a handle per thread. GetThreadTimes moves in steps of 15.6 ms, which is most of the time
/// between two readings: a thread that works for 2 ms had 0 or 15.6 ms there. The cycles are exact; what a cycle is in
/// nanoseconds is measured once per process, on a thread that spins for a known time.
/// The handles are kept, so a thread that ended still has its last value, and its id is not given to another thread.
/// Which threads there are comes from a snapshot of this one process (PssCaptureSnapshot: 0.3 to 0.5 ms; listing them
/// with Process.Threads walks every process of the machine and took 18.6 ms on a desktop PC).
/// </summary>
internal sealed unsafe partial class WindowsThreadCpu : IThreadCpuSource
{
    private const uint ThreadQueryLimitedInformation = 0x0800;
    private const uint ProcessQueryInformation = 0x0400, ProcessVmRead = 0x0010;
    private const uint PssCaptureThreads = 0x80;
    private const int PssWalkThreads = 3;
    private const int ThreadEntrySize = 120, ThreadEntryThreadId = 20; // PSS_THREAD_ENTRY, 64-bit
    private static readonly TimeSpan ListEvery = TimeSpan.FromMilliseconds(100);

    private readonly int _pid;
    private readonly nint _process;
    private readonly Dictionary<int, nint> _handles = [];
    private readonly HashSet<int> _unopened = []; // in the last list, and no handle could be had
    private long _listed;
    private int _readings;

    public WindowsThreadCpu(int pid)
    {
        _pid = pid;
        _process = OpenProcess(ProcessQueryInformation | ProcessVmRead, 0, (uint)pid);
    }

    public void Read(Dictionary<int, long> cycles)
    {
        // The first readings are the ones that tell which threads the runtime started for its session.
        if (_readings++ < 3 || Stopwatch.GetElapsedTime(_listed) >= ListEvery)
        {
            _listed = Stopwatch.GetTimestamp();
            _unopened.Clear();
            if (!ListFromSnapshot())
            {
                using var process = Process.GetProcessById(_pid);
                foreach (ProcessThread thread in process.Threads) Open(thread.Id);
            }
        }
        foreach (var (tid, handle) in _handles)
            cycles[tid] = QueryThreadCycleTime(handle, out var c) != 0 ? (long)c : ThreadCpuLog.Unread;
        foreach (var tid in _unopened) cycles[tid] = ThreadCpuLog.Unread; // one that has ended is not in the next list
    }

    private bool ListFromSnapshot()
    {
        if (_process == 0 || nint.Size != 8) return false;
        try
        {
            if (PssCaptureSnapshot(_process, PssCaptureThreads, 0, out var snapshot) != 0) return false;
            try
            {
                if (PssWalkMarkerCreate(0, out var marker) != 0) return false;
                try
                {
                    var entry = stackalloc byte[ThreadEntrySize];
                    var any = false;
                    while (PssWalkSnapshot(snapshot, PssWalkThreads, marker, entry, ThreadEntrySize) == 0)
                    {
                        Open(*(int*)(entry + ThreadEntryThreadId));
                        any = true;
                    }
                    return any;
                }
                finally { PssWalkMarkerFree(marker); }
            }
            finally { PssFreeSnapshot(GetCurrentProcess(), snapshot); }
        }
        catch (EntryPointNotFoundException) { return false; } // before Windows 8.1
    }

    private void Open(int tid)
    {
        if (_handles.ContainsKey(tid)) return;
        var handle = OpenThread(ThreadQueryLimitedInformation, 0, (uint)tid);
        if (handle == 0) _unopened.Add(tid);
        else _handles[tid] = handle;
    }

    public void Finish(IReadOnlyDictionary<int, ThreadCpu> threads)
    {
        var perCycle = s_nanosPerCycle.Value;
        foreach (var thread in threads.Values)
            for (var i = 0; i < thread.Values.Count; i++)
                if (thread.Values[i].Nanos >= 0) // neither Gone nor Unread
                    thread.Values[i] = (thread.Values[i].Reading, (long)(thread.Values[i].Nanos * perCycle));
    }

    // The cycles of this thread while it spins for a known time: the counter runs at one rate on every core, so one
    // measurement serves the process. The fewest nanoseconds per cycle of several short spins is the one that nothing
    // interrupted. Not the threads' GetThreadTimes over their cycles: those times are counted at the clock's ticks,
    // and for threads that run in short pieces the sum is off by a quarter either way (measured).
    private static readonly Lazy<double> s_nanosPerCycle = new(() =>
    {
        double most = 0;
        for (var round = 0; round < 16; round++)
        {
            QueryThreadCycleTime(GetCurrentThread(), out var c0);
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 1) { }
            QueryThreadCycleTime(GetCurrentThread(), out var c1);
            most = Math.Max(most, (c1 - c0) / Stopwatch.GetElapsedTime(start).TotalNanoseconds);
        }
        return most > 0 ? 1 / most : 0;
    });

    public string? Name(int tid)
    {
        return _handles.TryGetValue(tid, out var handle) ? Native.Sampling.Windows.WindowsInterop.ThreadName(handle) : null;
    }

    public void Dispose()
    {
        foreach (var handle in _handles.Values) CloseHandle(handle);
        _handles.Clear();
        if (_process != 0) CloseHandle(_process);
    }

    [LibraryImport("kernel32")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint OpenProcess(uint access, int inherit, uint processId);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint OpenThread(uint access, int inherit, uint threadId);

    [LibraryImport("kernel32")]
    private static partial int QueryThreadCycleTime(nint thread, out ulong cycles);


    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32")]
    private static partial int PssCaptureSnapshot(nint process, uint flags, uint contextFlags, out nint snapshot);

    [LibraryImport("kernel32")]
    private static partial int PssFreeSnapshot(nint process, nint snapshot);

    [LibraryImport("kernel32")]
    private static partial int PssWalkMarkerCreate(nint allocator, out nint marker);

    [LibraryImport("kernel32")]
    private static partial int PssWalkMarkerFree(nint marker);

    [LibraryImport("kernel32")]
    private static partial int PssWalkSnapshot(nint snapshot, int kind, nint marker, byte* buffer, int length);
}

/// <summary>
/// libproc: the ids of the threads (the 64-bit ones that the runtime writes into its events), and each one's user and
/// system time, in nanoseconds (also on Apple silicon, where mach_absolute_time has another unit: measured).
/// </summary>
internal sealed unsafe partial class MacThreadCpu : IThreadCpuSource
{
    private const int ListThreadIds = 28;  // PROC_PIDLISTTHREADIDS
    private const int ThreadId64Info = 15; // PROC_PIDTHREADID64INFO

    private readonly int _pid;
    private readonly Dictionary<int, string> _names = [];
    private ulong[] _ids = new ulong[256];

    public MacThreadCpu(int pid) => _pid = pid;

    public void Read(Dictionary<int, long> nanos)
    {
        int count;
        while (true)
        {
            int bytes;
            fixed (ulong* ids = _ids) bytes = proc_pidinfo(_pid, ListThreadIds, 0, ids, _ids.Length * sizeof(ulong));
            if (bytes <= 0) throw new IOException($"proc_pidinfo could not list the threads of process {_pid}");
            count = bytes / sizeof(ulong);
            if (count < _ids.Length) break;
            _ids = new ulong[_ids.Length * 2]; // a full buffer may have left some out
        }
        ThreadInfo info;
        for (var i = 0; i < count; i++)
        {
            // The runtime writes the 64-bit id, and TraceEvent keeps its low half.
            var tid = unchecked((int)_ids[i]);
            if (proc_pidinfo(_pid, ThreadId64Info, _ids[i], &info, sizeof(ThreadInfo)) < sizeof(ThreadInfo))
            {
                nanos[tid] = ThreadCpuLog.Unread; // one that ended meanwhile is not in the next list
                continue;
            }
            nanos[tid] = (long)(info.UserTime + info.SystemTime);
            if (!_names.ContainsKey(tid))
            {
                var name = new ReadOnlySpan<byte>(info.Name, 64);
                var end = name.IndexOf((byte)0);
                _names[tid] = Encoding.UTF8.GetString(end < 0 ? name : name[..end]);
            }
        }
    }

    public string? Name(int tid) => _names.TryGetValue(tid, out var name) && name.Length > 0 ? name : null;

    public void Dispose() { }

    // struct proc_threadinfo (sys/proc_info.h)
    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInfo
    {
        public ulong UserTime;
        public ulong SystemTime;
        public int CpuUsage;
        public int Policy;
        public int RunState;
        public int Flags;
        public int SleepTime;
        public int CurrentPriority;
        public int Priority;
        public int MaxPriority;
        public fixed byte Name[64];
    }

    [LibraryImport("libproc")]
    private static partial int proc_pidinfo(int pid, int flavor, ulong arg, void* buffer, int size);

}
