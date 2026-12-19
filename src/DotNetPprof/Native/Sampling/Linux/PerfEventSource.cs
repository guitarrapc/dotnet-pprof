using System.Runtime.InteropServices;
using static DotNetPprof.Native.Sampling.Linux.LinuxInterop;

namespace DotNetPprof.Native.Sampling.Linux;

/// <summary>
/// Samples the threads of this process with perf_event_open: the kernel interrupts a running thread every
/// <c>period</c> of its CPU time and writes its instruction pointer and its user-space call chain (walked
/// along the frame pointers) into a ring buffer that we map. Same data as <c>perf record -g</c>, taken
/// in-process: no perf binary, and it sees every kind of code (AOT, JIT, memfd, native libraries).
/// </summary>
/// <remarks>
/// One event per thread (pid = tid, cpu = -1), each with its own ring buffer: the kernel does not let a
/// per-thread event be inherited by new threads and mapped at the same time. A reader thread drains the
/// buffers and looks for new threads in /proc/self/task every <see cref="RescanInterval"/>, so a thread
/// that starts and ends between two scans is not seen.
/// </remarks>
/// <summary>What a <see cref="PerfEventSource"/> samples.</summary>
internal enum PerfMode
{
    /// <summary>Every period of a thread's CPU time (task clock): the CPU profile. Needs perf_event_paranoid 2 or lower.</summary>
    Cpu,
    /// <summary>
    /// Every time a thread leaves the CPU without being preempted (it blocks: a lock, I/O, a sleep), with how long it
    /// stayed off: the block (off-CPU) profile. The switch happens in the kernel, so this needs perf_event_paranoid 1 or lower.
    /// </summary>
    OffCpu,
}

internal sealed unsafe class PerfEventSource : ISampleSource
{
    // The reader threads of every running source: no source samples them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> ReaderTids = new();

    private static readonly TimeSpan DrainInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan RescanInterval = TimeSpan.FromMilliseconds(100);

    // include/uapi/linux/perf_event.h
    private const uint PERF_TYPE_SOFTWARE = 1;
    private const ulong PERF_COUNT_SW_TASK_CLOCK = 1;
    private const ulong PERF_COUNT_SW_CONTEXT_SWITCHES = 3;
    private const ulong PERF_SAMPLE_TIME = 1UL << 2;
    private const ulong FlagSampleIdAll = 1UL << 18;
    private const ulong FlagContextSwitch = 1UL << 26;
    private const uint PERF_RECORD_SWITCH = 14;
    private const ushort PERF_RECORD_MISC_SWITCH_OUT = 0x2000;
    private const ushort PERF_RECORD_MISC_SWITCH_OUT_PREEMPT = 0x4000;
    private const ulong PERF_SAMPLE_IP = 1UL << 0;
    private const ulong PERF_SAMPLE_TID = 1UL << 1;
    private const ulong PERF_SAMPLE_CALLCHAIN = 1UL << 5;
    private const ulong FlagExcludeKernel = 1UL << 5;
    private const ulong FlagExcludeHv = 1UL << 6;
    private const ulong FlagExcludeCallchainKernel = 1UL << 21;
    private const nuint PERF_FLAG_FD_CLOEXEC = 8;
    private const uint PERF_ATTR_SIZE_VER5 = 112; // has sample_max_stack (Linux 4.8)
    private const uint PERF_RECORD_LOST = 2;
    private const uint PERF_RECORD_THROTTLE = 5;
    private const uint PERF_RECORD_SAMPLE = 9;
    private const ulong PERF_CONTEXT_MAX = unchecked((ulong)-4095);

    private readonly long _periodNanos;
    private readonly PerfMode _mode;
    // OffCpu: the stack of the switch-out of each thread, until it runs again.
    private readonly Dictionary<int, (ulong Time, ulong[] Stack)> _offCpu = new();
    private readonly int _dataPages;
    private readonly Action? _onRescan;
    private readonly Dictionary<int, RingBuffer> _threads = new();
    private readonly HashSet<int> _refused = new();
    private readonly ManualResetEventSlim _started = new();
    private Exception? _startError;
    private Thread? _reader;
    private volatile bool _stopping;
    private SampleSet _set;
    private int _readerTid;
    private readonly ulong[] _stackScratch = new ulong[1024];

    /// <param name="periodNanos">CPU time between two samples of a thread.</param>
    /// <param name="dataPages">Ring buffer pages per thread, a power of two.</param>
    /// <param name="onRescan">Called on the reader thread at every scan for new threads (the symbolizer looks at the mappings then).</param>
    public PerfEventSource(long periodNanos, int dataPages, Action? onRescan, PerfMode mode = PerfMode.Cpu)
    {
        _mode = mode;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("perf_event_open is Linux only.");
        if (dataPages <= 0 || (dataPages & (dataPages - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataPages), dataPages, "Must be a power of two.");
        _periodNanos = periodNanos;
        _dataPages = dataPages;
        _onRescan = onRescan;
        _set = new SampleSet { PeriodNanos = mode == PerfMode.Cpu ? periodNanos : 1 };
    }

    public void Start()
    {
        _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "dotnet-pprof perf reader" };
        _reader.Start();
        _started.Wait();
        if (_startError is not null)
        {
            _reader.Join();
            throw _startError;
        }
    }

    public SampleSet Stop()
    {
        _stopping = true;
        _reader?.Join();
        return _set;
    }

    public void Dispose()
    {
        if (!_stopping) Stop();
    }

    private void ReaderLoop()
    {
        _readerTid = GetTid();
        ReaderTids[_readerTid] = 0;
        try
        {
            // The first scan runs here, so the reader can leave its own thread out and so a refusal
            // (permissions, seccomp) is thrown by Start.
            Rescan(first: true);
        }
        catch (Exception e)
        {
            _startError = e;
            ReaderTids.TryRemove(_readerTid, out _);
            CloseAll();
            _started.Set();
            return;
        }
        _started.Set();

        var lastScan = Environment.TickCount64;
        try
        {
            while (!_stopping)
            {
                Thread.Sleep(DrainInterval);
                DrainAll();
                if (Environment.TickCount64 - lastScan >= RescanInterval.TotalMilliseconds)
                {
                    lastScan = Environment.TickCount64;
                    Rescan(first: false);
                }
            }
            DrainAll();
            FlushOffCpu();
            _onRescan?.Invoke();
        }
        catch (Exception e)
        {
            // A profiler must not take the app down: keep what was recorded and say why it ended.
            _set.Notes.Add($"sampling stopped early: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            CloseAll();
            ReaderTids.TryRemove(_readerTid, out _);
        }
    }

    private void Rescan(bool first)
    {
        var alive = new HashSet<int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var tid) || ReaderTids.ContainsKey(tid)) continue;
            alive.Add(tid);
            if (_threads.ContainsKey(tid) || _refused.Contains(tid)) continue;
            var buffer = Open(tid, throwOnRefusal: first && _threads.Count == 0);
            if (buffer is null) { _refused.Add(tid); continue; }
            _threads[tid] = buffer;
            var name = ThreadName(tid);
            if (name is not null) _set.NameThread(tid, name);
        }

        // Threads that ended: read what is left, then release the buffer (the tid may be reused).
        foreach (var tid in _threads.Keys.Where(t => !alive.Contains(t)).ToArray())
        {
            Drain(_threads[tid]);
            _threads[tid].Dispose();
            _threads.Remove(tid);
        }
        _refused.IntersectWith(alive);

        if (first && _threads.Count == 0)
            throw new ProfilerUnavailableException("perf_event_open: no thread of this process could be sampled.");
        _onRescan?.Invoke();
    }

    private RingBuffer? Open(int tid, bool throwOnRefusal)
    {
        var attr = stackalloc byte[(int)PERF_ATTR_SIZE_VER5];
        new Span<byte>(attr, (int)PERF_ATTR_SIZE_VER5).Clear();
        *(uint*)(attr + 0) = PERF_TYPE_SOFTWARE;   // type
        *(uint*)(attr + 4) = PERF_ATTR_SIZE_VER5;  // size
        if (_mode == PerfMode.Cpu)
        {
            // The task clock counts the CPU time of this thread only. It is a software event, so it also works
            // in VMs and containers without a hardware PMU, and its period is in nanoseconds.
            *(ulong*)(attr + 8) = PERF_COUNT_SW_TASK_CLOCK; // config
            *(ulong*)(attr + 16) = (ulong)_periodNanos;   // sample_period
            *(ulong*)(attr + 24) = PERF_SAMPLE_IP | PERF_SAMPLE_TID | PERF_SAMPLE_CALLCHAIN; // sample_type
            // User space only: kernel.perf_event_paranoid 2 (the usual default) allows that for our own threads.
            *(ulong*)(attr + 40) = FlagExcludeKernel | FlagExcludeHv | FlagExcludeCallchainKernel;
        }
        else
        {
            // One sample per context switch (its user call chain is where the thread blocked), and switch records
            // with timestamps that tell when it runs again and whether it was preempted.
            *(ulong*)(attr + 8) = PERF_COUNT_SW_CONTEXT_SWITCHES;
            *(ulong*)(attr + 16) = 1;
            *(ulong*)(attr + 24) = PERF_SAMPLE_IP | PERF_SAMPLE_TID | PERF_SAMPLE_TIME | PERF_SAMPLE_CALLCHAIN;
            // The switch is in the kernel, so the kernel cannot be excluded; its frames are left out of the chain.
            *(ulong*)(attr + 40) = FlagExcludeHv | FlagExcludeCallchainKernel | FlagContextSwitch | FlagSampleIdAll;
        }
        *(uint*)(attr + 48) = 0; // wakeup_events: we poll

        var fd = PerfEventOpen(attr, tid, -1, -1, PERF_FLAG_FD_CLOEXEC, out var errno);
        if (fd < 0)
        {
            if (errno == ESRCH) return null; // the thread ended meanwhile
            var error = Refusal(errno, _mode);
            if (throwOnRefusal) throw error;
            _set.Notes.Add($"thread {tid} not sampled: {error.Message}");
            return null;
        }

        var pageSize = Environment.SystemPageSize;
        var length = (nuint)((1 + _dataPages) * pageSize);
        var map = Mmap(null, length, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
        if (map == (void*)-1)
        {
            var mmapErrno = Marshal.GetLastSystemError();
            Close(fd);
            var message = $"mmap of the perf ring buffer failed (errno {mmapErrno}). " +
                "The locked-memory limit for perf buffers is kernel.perf_event_mlock_kb (and RLIMIT_MEMLOCK); " +
                "fewer buffer pages need less.";
            if (throwOnRefusal) throw new ProfilerUnavailableException(message);
            _set.Notes.Add($"thread {tid} not sampled: {message}");
            return null;
        }
        return new RingBuffer(fd, (byte*)map, length, pageSize);
    }

    internal static ProfilerUnavailableException Refusal(int errno, PerfMode mode = PerfMode.Cpu)
    {
        var needed = mode == PerfMode.Cpu ? 2 : 1;
        var what = mode == PerfMode.Cpu
            ? "sampling the user space of your own process"
            : "the block (off-CPU) profile, which samples context switches in the kernel,";
        var paranoidText = ReadSmall("/proc/sys/kernel/perf_event_paranoid");
        var paranoid = int.TryParse(paranoidText, out var level) ? level : (int?)null;
        return errno switch
        {
            EACCES or EPERM when paranoid > needed => new ProfilerUnavailableException(
                $"perf_event_open was refused (errno {errno}): kernel.perf_event_paranoid is {paranoid}, " +
                $"and {what} needs {needed} or lower. " +
                $"Allow it with: sudo sysctl kernel.perf_event_paranoid={needed} (or give the process CAP_PERFMON)."),
            EACCES or EPERM => new ProfilerUnavailableException(
                $"perf_event_open was refused (errno {errno}) although kernel.perf_event_paranoid is {paranoidText ?? "unknown"}. " +
                "In a container the default seccomp profile blocks it: run with --cap-add PERFMON " +
                "(Docker 20.10+, Kubernetes securityContext.capabilities.add: [PERFMON]) or a seccomp profile that allows perf_event_open. " +
                "Otherwise a security module (SELinux, AppArmor) refuses it."),
            ENOENT or ENODEV or EOPNOTSUPP or ENOSYS => new ProfilerUnavailableException(
                $"perf_event_open is not available here (errno {errno}): the kernel has no perf events, " +
                "or the sandbox (gVisor, some VMs) does not provide them."),
            EMFILE => new ProfilerUnavailableException(
                "perf_event_open: too many open files; one file descriptor is needed per thread (ulimit -n)."),
            _ => new ProfilerUnavailableException($"perf_event_open failed (errno {errno})."),
        };
    }

    private void DrainAll()
    {
        foreach (var buffer in _threads.Values) Drain(buffer);
    }

    private void Drain(RingBuffer buffer)
    {
        buffer.Read((type, misc, record) =>
        {
            switch (type)
            {
                case PERF_RECORD_SAMPLE when _mode == PerfMode.OffCpu:
                    ParseSwitchSample(record);
                    break;
                case PERF_RECORD_SAMPLE:
                    ParseSample(record);
                    break;
                case PERF_RECORD_SWITCH when _mode == PerfMode.OffCpu:
                    ParseSwitch(misc, record);
                    break;
                case PERF_RECORD_LOST when record.Length >= 16:
                    _set.Lost += (long)MemoryMarshal.Read<ulong>(record[8..]);
                    break;
                case PERF_RECORD_THROTTLE:
                    _set.Throttled++;
                    break;
            }
        });
    }

    // PERF_RECORD_SAMPLE with IP | TID | CALLCHAIN: u64 ip; u32 pid, tid; u64 nr; u64 ips[nr].
    private void ParseSample(ReadOnlySpan<byte> body)
    {
        if (body.Length < 24) return;
        var ip = MemoryMarshal.Read<ulong>(body);
        var tid = MemoryMarshal.Read<int>(body[12..]);
        var nr = MemoryMarshal.Read<ulong>(body[16..]);
        var chain = MemoryMarshal.Cast<byte, ulong>(body[24..]);
        if ((ulong)chain.Length < nr) return;
        chain = chain[..(int)nr];

        var n = 0;
        foreach (var addr in chain)
        {
            if (addr >= PERF_CONTEXT_MAX) continue; // PERF_CONTEXT_USER and friends mark where a part starts
            if (n == _stackScratch.Length) break;
            _stackScratch[n++] = addr;
        }
        if (n == 0) _stackScratch[n++] = ip;
        _set.Add(tid, _stackScratch.AsSpan(0, n));
    }

    // OffCpu PERF_RECORD_SAMPLE with IP | TID | TIME | CALLCHAIN: u64 ip; u32 pid, tid; u64 time; u64 nr; u64 ips[nr].
    private void ParseSwitchSample(ReadOnlySpan<byte> body)
    {
        if (body.Length < 32) return;
        var tid = MemoryMarshal.Read<int>(body[12..]);
        var time = MemoryMarshal.Read<ulong>(body[16..]);
        var nr = MemoryMarshal.Read<ulong>(body[24..]);
        var chain = MemoryMarshal.Cast<byte, ulong>(body[32..]);
        if ((ulong)chain.Length < nr) return;
        var n = 0;
        foreach (var addr in chain[..(int)nr])
        {
            if (addr >= PERF_CONTEXT_MAX) continue;
            if (n == _stackScratch.Length) break;
            _stackScratch[n++] = addr;
        }
        if (n == 0) return; // no user frames (the leaf ip is in the kernel)
        _offCpu[tid] = (time, _stackScratch.AsSpan(0, n).ToArray());
    }

    // PERF_RECORD_SWITCH: only the sample_id (u32 pid, tid; u64 time); misc says out or in, and preempted.
    private void ParseSwitch(ushort misc, ReadOnlySpan<byte> body)
    {
        if (body.Length < 16) return;
        var tid = MemoryMarshal.Read<int>(body[4..]);
        var time = MemoryMarshal.Read<ulong>(body[8..]);
        if ((misc & PERF_RECORD_MISC_SWITCH_OUT) != 0)
        {
            // Preempted: the thread wanted to run, so that time is not blocking.
            if ((misc & PERF_RECORD_MISC_SWITCH_OUT_PREEMPT) != 0) _offCpu.Remove(tid);
            _lastTime = Math.Max(_lastTime, time);
            return;
        }
        _lastTime = Math.Max(_lastTime, time);
        if (_offCpu.Remove(tid, out var off) && time >= off.Time)
            _set.Add(tid, off.Stack, (long)(time - off.Time));
    }

    private ulong _lastTime;

    /// <summary>Threads still off the CPU when the recording ends count until the last event seen.</summary>
    private void FlushOffCpu()
    {
        foreach (var (tid, off) in _offCpu)
            if (_lastTime > off.Time) _set.Add(tid, off.Stack, (long)(_lastTime - off.Time));
        _offCpu.Clear();
    }

    private void CloseAll()
    {
        foreach (var buffer in _threads.Values) buffer.Dispose();
        _threads.Clear();
    }

    private static string? ThreadName(int tid) => ReadSmall($"/proc/self/task/{tid}/comm");

    private static string? ReadSmall(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>One mapped perf ring buffer: a metadata page, then 2^n data pages.</summary>
    private sealed class RingBuffer(int fd, byte* map, nuint length, int pageSize) : IDisposable
    {
        private byte[] _record = new byte[4096];

        public delegate void RecordHandler(uint type, ushort misc, ReadOnlySpan<byte> record);

        public void Read(RecordHandler handle)
        {
            // struct perf_event_mmap_page: data_head at 1024, data_tail at 1032, data_offset 1040, data_size 1048.
            ref var headRef = ref *(ulong*)(map + 1024);
            ref var tailRef = ref *(ulong*)(map + 1032);
            var dataOffset = *(ulong*)(map + 1040);
            var dataSize = *(ulong*)(map + 1048);
            if (dataSize == 0) { dataOffset = (ulong)pageSize; dataSize = length - (nuint)pageSize; }
            var data = map + dataOffset;

            var head = Volatile.Read(ref headRef); // the kernel's write position (acquire)
            var tail = tailRef;
            while (tail + 8 <= head)
            {
                Copy(data, dataSize, tail, 8, _record);
                var type = MemoryMarshal.Read<uint>(_record);
                var size = MemoryMarshal.Read<ushort>(_record.AsSpan(6));
                if (size < 8 || tail + size > head) break;
                if (_record.Length < size) _record = new byte[size];
                Copy(data, dataSize, tail, size, _record);
                handle(type, MemoryMarshal.Read<ushort>(_record.AsSpan(4)), _record.AsSpan(8, size - 8));
                tail += size;
            }
            Volatile.Write(ref tailRef, tail); // release: the kernel may reuse the space now
        }

        private static void Copy(byte* data, ulong dataSize, ulong position, int count, byte[] target)
        {
            var start = (int)(position & (dataSize - 1));
            var first = Math.Min(count, (int)dataSize - start);
            new ReadOnlySpan<byte>(data + start, first).CopyTo(target);
            if (first < count) new ReadOnlySpan<byte>(data, count - first).CopyTo(target.AsSpan(first));
        }

        public void Dispose()
        {
            Munmap(map, length);
            Close(fd);
        }
    }
}
