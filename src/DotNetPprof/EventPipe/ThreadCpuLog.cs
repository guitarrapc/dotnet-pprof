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

    private readonly IThreadCpuSource _source;
    private readonly List<long> _ticks = [];
    private readonly Dictionary<int, ThreadCpu> _threads = [];
    private readonly Dictionary<int, long> _now = [];
    private readonly ManualResetEventSlim _stop = new();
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

    /// <summary>Starts reading the threads of the process, or null where the OS has no way that we know.</summary>
    public static ThreadCpuLog? Start(int pid)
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
        log._reader = new Thread(log.Loop) { IsBackground = true, Name = "dotnet-pprof cpu time" };
        try { log._reader.UnsafeStart(); }
        catch (OutOfMemoryException) { log._reader = null; } // no thread to be had: the readings at the start and the end remain
        return log;
    }

    private void Loop()
    {
        var id = ReaderThreadId = ProfilerThreads.AddCurrent();
        try
        {
            // A reading costs more with more threads: the pause grows with it, so that reading stays below about
            // 4 % of one core (measured on Linux: 0.4 ms for 25 threads, 1.6 ms for 215).
            var wait = IntervalMs;
            while (!_stop.Wait(wait))
            {
                var before = Stopwatch.GetTimestamp();
                Read(before);
                wait = Math.Clamp((int)(Stopwatch.GetElapsedTime(before).TotalMilliseconds * CostFactor), IntervalMs, MaxIntervalMs);
            }
        }
        finally { ProfilerThreads.Remove(id); }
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
                // Only what changed is kept: most threads of a process do nothing most of the time.
                if (thread.Values.Count == 0 || thread.Values[^1].Nanos != nanos) thread.Values.Add((reading, nanos));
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

/// <summary>The readings of one thread: its CPU nanoseconds at the readings where the value changed, oldest first.</summary>
internal sealed class ThreadCpu(string? name)
{
    public string? Name { get; set; } = name;
    public List<(int Reading, long Nanos)> Values { get; } = [];
}

internal interface IThreadCpuSource : IDisposable
{
    /// <summary>The CPU nanoseconds so far of every thread that the process has now, by OS thread id.</summary>
    void Read(Dictionary<int, long> nanos);

    /// <summary>The name of a thread that the last reading had, where the OS knows one.</summary>
    string? Name(int tid);
}

/// <summary>/proc/&lt;pid&gt;/task/&lt;tid&gt;/schedstat: the nanoseconds the scheduler had the thread on a CPU.</summary>
internal sealed class LinuxThreadCpu(int pid) : IThreadCpuSource
{
    private readonly string _tasks = $"/proc/{pid}/task";

    public void Read(Dictionary<int, long> nanos)
    {
        Span<byte> buffer = stackalloc byte[64];
        foreach (var dir in Directory.EnumerateDirectories(_tasks))
        {
            if (!int.TryParse(Path.GetFileName(dir.AsSpan()), out var tid)) continue;
            try
            {
                using var file = File.OpenHandle(dir + "/schedstat");
                var read = RandomAccess.Read(file, buffer, 0);
                var text = buffer[..read];
                var space = text.IndexOf((byte)' ');
                if (space > 0 && System.Buffers.Text.Utf8Parser.TryParse(text[..space], out long value, out _)) nanos[tid] = value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the thread ended meanwhile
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
/// GetThreadTimes on a handle per thread. The handles are kept, so a thread that ended still has its last value (and
/// its id is not given to another thread); which threads there are is asked every 100 ms only, which is the costly part.
/// </summary>
internal sealed partial class WindowsThreadCpu(int pid) : IThreadCpuSource
{
    private const uint ThreadQueryLimitedInformation = 0x0800;
    private const int ListEvery = 5;

    private readonly Dictionary<int, nint> _handles = [];
    private int _readings;

    public void Read(Dictionary<int, long> nanos)
    {
        if (_readings++ % ListEvery == 0)
        {
            using var process = Process.GetProcessById(pid);
            foreach (ProcessThread thread in process.Threads)
            {
                if (_handles.ContainsKey(thread.Id)) continue;
                var handle = OpenThread(ThreadQueryLimitedInformation, 0, (uint)thread.Id);
                if (handle != 0) _handles[thread.Id] = handle;
            }
        }
        foreach (var (tid, handle) in _handles)
            if (GetThreadTimes(handle, out _, out _, out var kernel, out var user) != 0) nanos[tid] = (kernel + user) * 100;
    }

    public unsafe string? Name(int tid)
    {
        try
        {
            if (!_handles.TryGetValue(tid, out var handle) || GetThreadDescription(handle, out var text) < 0 || text is null) return null;
            try { return new string(text) is { Length: > 0 } name ? name : null; }
            finally { LocalFree((nint)text); }
        }
        catch (EntryPointNotFoundException) { return null; } // before Windows 10 1607
    }

    public void Dispose()
    {
        foreach (var handle in _handles.Values) CloseHandle(handle);
        _handles.Clear();
    }

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint OpenThread(uint access, int inherit, uint threadId);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32")]
    private static unsafe partial int GetThreadDescription(nint thread, out char* description);

    [LibraryImport("kernel32")]
    private static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);
}

/// <summary>
/// libproc: the ids of the threads (the 64-bit ones that the runtime writes into its events), and each one's user and
/// system time. The times are in the units of mach_absolute_time, which are not nanoseconds on Apple silicon.
/// </summary>
internal sealed unsafe partial class MacThreadCpu : IThreadCpuSource
{
    private const int ListThreadIds = 28;  // PROC_PIDLISTTHREADIDS
    private const int ThreadId64Info = 15; // PROC_PIDTHREADID64INFO

    private readonly int _pid;
    private readonly double _toNanos;
    private readonly Dictionary<int, string> _names = [];
    private ulong[] _ids = new ulong[256];

    public MacThreadCpu(int pid)
    {
        _pid = pid;
        _toNanos = mach_timebase_info(out var timebase) == 0 && timebase.Denominator != 0 ? (double)timebase.Numerator / timebase.Denominator : 1;
    }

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
            if (proc_pidinfo(_pid, ThreadId64Info, _ids[i], &info, sizeof(ThreadInfo)) < sizeof(ThreadInfo)) continue; // ended meanwhile
            // The runtime writes the 64-bit id, and TraceEvent keeps its low half.
            var tid = unchecked((int)_ids[i]);
            nanos[tid] = (long)((info.UserTime + info.SystemTime) * _toNanos);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct Timebase
    {
        public uint Numerator;
        public uint Denominator;
    }

    [LibraryImport("libproc")]
    private static partial int proc_pidinfo(int pid, int flavor, ulong arg, void* buffer, int size);

    [LibraryImport("libSystem")]
    private static partial int mach_timebase_info(out Timebase info);
}
