using DotNetPprof.Native.Symbols;
using System.Runtime.InteropServices;
using static DotNetPprof.Native.Sampling.Linux.LinuxInterop;

namespace DotNetPprof.Native.Sampling.Linux;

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

/// <summary>
/// Samples the threads of this process with perf_event_open: the kernel interrupts a running thread every
/// <c>period</c> of its CPU time and writes its instruction pointer and its user-space call chain (walked
/// along the frame pointers) into a ring buffer that we map. Same data as <c>perf record -g</c>, taken
/// in-process: no perf binary, and it sees every kind of code (AOT, JIT, memfd, native libraries).
/// </summary>
/// <remarks>
/// Like <c>perf record -p</c> with inheritance: one event per (thread, CPU) for the threads that exist at the
/// start, with <c>inherit</c>, so every thread they create later is followed by the kernel from its first
/// instruction. The events of one CPU all write into one ring buffer (PERF_EVENT_IOC_SET_OUTPUT), so the
/// locked memory is one buffer per CPU, whatever the number of threads. A reader thread drains the buffers
/// every 10 ms.
/// </remarks>
internal sealed unsafe class PerfEventSource : ISampleSource
{
    private static readonly TimeSpan DrainInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan RescanInterval = TimeSpan.FromMilliseconds(100);

    // include/uapi/linux/perf_event.h
    private const uint PERF_TYPE_SOFTWARE = 1;
    private const ulong PERF_COUNT_SW_TASK_CLOCK = 1;
    private const ulong PERF_COUNT_SW_CONTEXT_SWITCHES = 3;
    private const ulong PERF_SAMPLE_TIME = 1UL << 2;
    private const ulong PERF_SAMPLE_REGS_USER = 1UL << 12;
    private const ulong PERF_SAMPLE_STACK_USER = 1UL << 13;
    // arm64 perf registers: x0..x30 are bits 0..30; x30 is the link register.
    private const ulong Arm64LinkRegister = 1UL << 30;
    // On arm64 a leaf function that saves no frame record keeps its return address in x30 only, and the
    // frame-record walk skips its caller: take x30 with each sample.
    private static readonly bool SampleLinkRegister = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    // x64 under JIT, for the cpu profile: the frame pointer, the stack pointer and the innermost part of the stack, for the
    // callers that the walk steps over (OsrCallers). Not for the context switches, which can be hundreds of thousands per second.
    private const ulong X64FrameAndStackPointer = 1UL << 6 | 1UL << 7;
    // The kernel reserves them in the buffer for each sample, about eight times what the rest of it takes. So only with a buffer
    // that is as much larger: lost samples are worse than callers that are missing (and the profile tells both). With half of
    // it, 64 busy threads on 4 cores lost samples in 12 of 45 recordings, up to 7 %; with this, as without the stacks, in none of 21.
    private const int StackBytes = 1024;
    public const int StackDataPages = 256;
    private int SampledStackBytes => _osrCallers is not null ? StackBytes : 0;
    private OsrCallers? _osrCallers;
    private const ulong FlagSampleIdAll = 1UL << 18;
    private const ulong FlagContextSwitch = 1UL << 26;
    private const ulong FlagUseClockId = 1UL << 25;
    private const ulong FlagWatermark = 1UL << 14;
    private const ushort PERF_RECORD_MISC_CPUMODE_MASK = 0x7;
    private const ushort PERF_RECORD_MISC_KERNEL = 0x1;

    /// <summary>Cpu: whether the samples include the time in the kernel (else user space only). Known after <see cref="Start"/>.</summary>
    public bool KernelSampled { get; private set; } = true;

    /// <summary>The kernel time of the whole process while sampling, and of the reader thread (its own cost), in nanoseconds.</summary>
    public (long Process, long Reader) SystemTime { get; private set; }
    private long _processSystemStart;
    private long? _readerSystemStart, _readerSystemEnd;
    private (ulong Time, long Used)? _readerNoted; // see NoteKernelTime
    private long? _processSystemEnd;
    private const int CLOCK_MONOTONIC = 1;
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
    private const ulong FlagInherit = 1UL << 1;
    // Linux 6.0: read() of an event also gives how many of its records were dropped.
    private const ulong PERF_FORMAT_LOST = 1UL << 4;
    // Linux 5.13: only the threads of the process inherit the event, not its child processes.
    private const ulong FlagInheritThread = 1UL << 35;
    private const nuint PERF_EVENT_IOC_SET_OUTPUT = 0x2405;
    private const uint PERF_ATTR_SIZE_VER5 = 112; // has sample_max_stack (Linux 4.8)
    private const uint PERF_RECORD_LOST = 2;
    private const uint PERF_RECORD_THROTTLE = 5;
    private const uint PERF_RECORD_SAMPLE = 9;
    private const ulong PERF_CONTEXT_MAX = unchecked((ulong)-4095);

    private readonly long _periodNanos;
    private readonly PerfMode _mode;
    // OffCpu: the stack of the switch-out of each thread, until it runs again.
    private readonly Dictionary<int, (ulong Time, ulong[] Stack, int Epoch)> _offCpu = new();
    // OffCpu: the same, preempted switches included, for the wall profile's off-CPU part (null when not asked).
    private readonly Dictionary<int, (ulong Time, ulong[] Stack, int Epoch)>? _offAll;
    private readonly SampleSet? _offAllSet;
    private int _dataPages; // halved down to _minDataPages when the locked-memory limit refuses a buffer
    private readonly int _minDataPages;
    private readonly Action? _onRescan;
    private readonly Dictionary<int, RingBuffer> _buffers = new(); // by CPU
    private readonly List<(int Cpu, int Fd)> _redirected = []; // events that write into another event's buffer (the CPU's)
    private int _threadsOpened;
    private readonly ManualResetEventSlim _started = new();
    private Exception? _startError;
    private Thread? _reader;
    private volatile bool _stopping;
    private SampleSet _set;
    private ProfilerThread? _readerThread;
    private readonly ProfilerThreadWatch _ownThreads = ProfilerThreads.Watch();
    private readonly ulong[] _stackScratch = new ulong[1024];
    private static readonly int ProcessId = Environment.ProcessId;
    // inherit_thread until the kernel refuses it (before 5.13); then the records of child processes are left out by their pid.
    internal bool InheritThread { get => _inheritThread; set => _inheritThread = value; }
    private bool _inheritThread = true;
    // PERF_FORMAT_LOST until the kernel refuses it (before 6.0): see CountUnreportedLoss.
    internal bool ReadLost { get => _readLost; set => _readLost = value; }
    private bool _readLost = true;
    private long _otherProcessRecords;

    /// <param name="periodNanos">CPU time between two samples of a thread.</param>
    /// <param name="dataPages">Ring buffer pages per thread, a power of two.</param>
    /// <param name="onRescan">Called on the reader thread at every scan for new threads (the symbolizer looks at the mappings then).</param>
    /// <param name="mode">CPU samples, or off-CPU (context switch) samples.</param>
    /// <param name="withPreempted">OffCpu: also record every off-CPU interval, preempted ones included, in <see cref="AllOffCpu"/>.</param>
    /// <param name="minDataPages">Where the locked-memory limit refuses <paramref name="dataPages"/>, the buffers are halved down to this.</param>
    public PerfEventSource(long periodNanos, int dataPages, Action? onRescan, PerfMode mode = PerfMode.Cpu, bool withPreempted = false,
        int? minDataPages = null)
    {
        if (withPreempted && mode == PerfMode.OffCpu)
        {
            _offAll = new();
            _offAllSet = new SampleSet { PeriodNanos = 1 };
        }
        _mode = mode;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("perf_event_open is Linux only.");
        if (dataPages <= 0 || (dataPages & (dataPages - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataPages), dataPages, "Must be a power of two.");
        _periodNanos = periodNanos;
        _dataPages = dataPages;
        _minDataPages = Math.Min(dataPages, minDataPages ?? dataPages);
        _onRescan = onRescan;
        _set = new SampleSet { PeriodNanos = mode == PerfMode.Cpu ? periodNanos : 1 };
    }

    public void Start()
    {
        var reader = new Thread(ReaderLoop) { IsBackground = true, Name = "dotnet-pprof perf reader" };
        reader.Start();
        _reader = reader;
        _started.Wait();
        if (_startError is not null)
        {
            _reader.Join();
            throw _startError;
        }
    }

    // The window the samples count in (CLOCK_MONOTONIC, the clock of Stopwatch on Linux).
    private ulong _from;
    private ulong _to = ulong.MaxValue;

    /// <summary>The samples count only from <see cref="OpenWindow"/> on: other parts of the recording start after this one.</summary>
    internal bool WaitForWindow { init { if (value) _from = ulong.MaxValue; } }

    public string CpuComment => NativeProfileConverter.OsCpuComment;

    /// <summary>The samples from <paramref name="start"/> on count.</summary>
    public long OpenWindow(long start)
    {
        // The kernel time of the process from the same point (AddUnsampledKernelTime); the reader takes its own.
        _processSystemStart = SystemTimeNanos(thread: false);
        Volatile.Write(ref _from, (ulong)start);
        return start;
    }

    /// <summary>The samples up to <paramref name="end"/> count; <see cref="Stop"/> follows.</summary>
    public long CloseWindow(long end)
    {
        Volatile.Write(ref _to, (ulong)end); // first: the reader takes nothing from after it
        _processSystemEnd = SystemTimeNanos(thread: false);
        return end;
    }

    private bool InWindow(ulong time) => time >= Volatile.Read(ref _from) && time <= Volatile.Read(ref _to);

    /// <summary>Adds the part of an off-CPU interval that is inside the window, if any is.</summary>
    private void AddInterval(SampleSet set, int tid, (ulong Time, ulong[] Stack, int Epoch) off, ulong end)
    {
        var from = Math.Max(off.Time, Volatile.Read(ref _from));
        end = Math.Min(end, Volatile.Read(ref _to));
        if (end >= from) set.Add(tid, off.Stack, (long)(end - from), off.Epoch);
    }

    public SampleSet Stop()
    {
        _stopping = true;
        _reader?.Join();
        if (_otherProcessRecords > 0)
            _set.Note(QualityIssueKind.ChildProcessesExcluded, $"{_otherProcessRecords} records of child processes left out (this kernel has no inherit_thread)", degrades: false);
        if (_offAllSet is not null)
        {
            foreach (var (tid, name) in _set.ThreadNames) _offAllSet.NameThread(tid, name);
            // One stream of records makes both: the same records and losses. The intervals left out are each set's own
            // (the wall set has the preempted ones too), so each is judged by its own share.
            (_offAllSet.Records, _offAllSet.Lost, _offAllSet.Throttled) = (_set.Records, _set.Lost, _set.Throttled);
            _offAllSet.Notes.AddRange(_set.Notes);
        }
        return _set;
    }

    /// <summary>
    /// With <c>withPreempted</c>: every interval a thread spent off the CPU, blocked or preempted (waiting for a
    /// core), with its stack. The off-CPU half of the wall profile. Valid after <see cref="Stop"/>.
    /// </summary>
    public SampleSet? AllOffCpu => _offAllSet;

    public void Dispose()
    {
        if (!_stopping) Stop();
        _ownThreads.Dispose(); // where the start failed, there may be no reader that did it
    }

    private void ReaderLoop()
    {
        _readerThread = ProfilerThreads.AddCurrent();
        try
        {
            // The first scan runs here, so the reader can leave its own thread out and so a refusal
            // (permissions, seccomp) is thrown by Start.
            Rescan(first: true);
            ThreadsRefused = _set.Notes.Count(n => n.Kind == QualityIssueKind.ThreadsNotSampled);
        }
        catch (Exception e)
        {
            _startError = e;
            ProfilerThreads.Remove(_readerThread);
            _ownThreads.Dispose();
            CloseAll();
            _started.Set();
            return;
        }
        _processSystemStart = SystemTimeNanos(thread: false);
        (_readerSystemStart, _readerNoted) = (null, null); // of the start
        NoteKernelTime();
        _started.Set();

        var lastScan = Environment.TickCount64;
        try
        {
            var poll = _buffers.Values.Select(b => new PollFd { Fd = b.Fd, Events = POLLIN }).ToArray();
            while (!_stopping)
            {
                // Sleeps up to the drain interval, less when a buffer fills up.
                fixed (PollFd* fds = poll) Poll(fds, (nuint)poll.Length, (int)DrainInterval.TotalMilliseconds);
                NoteKernelTime();
                DrainAll();
                NoteKernelTime();
                if (Environment.TickCount64 - lastScan >= RescanInterval.TotalMilliseconds)
                {
                    lastScan = Environment.TickCount64;
                    Rescan(first: false);
                }
            }
            NoteKernelTime();
            DrainAll(final: true);
            NoteKernelTime();
            SystemTime = ((_processSystemEnd ?? SystemTimeNanos(thread: false)) - _processSystemStart, _readerSystemStart is { } start ? (_readerSystemEnd ?? SystemTimeNanos(thread: true)) - start : 0);
            FlushOffCpu();
            _onRescan?.Invoke();
        }
        catch (Exception e)
        {
            // A profiler must not take the app down: keep what was recorded and say why it ended.
            _set.Note(QualityIssueKind.SamplingStoppedEarly, $"sampling stopped early: {e.GetType().Name}: {e.Message}", degrades: true);
        }
        finally
        {
            CloseAll();
            _ownThreads.Dispose();
            ProfilerThreads.Remove(_readerThread);
        }
    }

    // Only the reader's thread can read its own kernel time, and the window opens and closes while it sleeps or works. So it
    // looks before and after everything that takes time, and what it used in between counts by the part of the time that is
    // in the window. (The end is never before the start then, also when both are in the same step.)
    private void NoteKernelTime()
    {
        // The window's times first: one that is seen here is before now. The end before the start: the window can open and
        // close between the two reads, and with an end there is always a start then.
        var to = Volatile.Read(ref _to);
        var from = Volatile.Read(ref _from);
        var (time, used) = ((ulong)System.Diagnostics.Stopwatch.GetTimestamp(), SystemTimeNanos(thread: true));
        if (from != ulong.MaxValue) _readerSystemStart ??= At(from);
        if (to != ulong.MaxValue && _readerSystemStart is not null) _readerSystemEnd ??= At(to);
        _readerNoted = (time, used);

        long At(ulong moment)
        {
            if (_readerNoted is not var (before, usedBefore) || moment >= time) return used;
            return moment <= before ? usedBefore : usedBefore + (long)((used - usedBefore) * ((double)(moment - before) / (time - before)));
        }
    }

    private void Rescan(bool first)
    {
        if (first) CheckDescriptorBudget();
        foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var tid) || ProfilerThreads.Contains(tid)) continue;
            // Only the threads of the start are opened: the ones created later inherit their events.
            if (first && OpenThread(tid, throwOnRefusal: _threadsOpened == 0)) _threadsOpened++;
            if (!_set.ThreadNames.ContainsKey(tid) && ThreadName(tid) is { } name) _set.NameThread(tid, name);
        }
        if (first && _threadsOpened == 0)
            throw new ProfilerUnavailableException("perf_event_open: no thread of this process could be sampled.");
        NoteKernelTime();
        _onRescan?.Invoke();
        NoteKernelTime();
    }

    /// <summary>
    /// The sampler opens one file descriptor per thread and CPU. Running out of descriptors would break the app
    /// (the runtime itself fails without one, and so does the app's next socket or file), so the start is refused
    /// when the descriptors would not fit into what is free under <c>ulimit -n</c>, with room left for the app.
    /// </summary>
    private void CheckDescriptorBudget()
    {
        if (LinuxInterop.OpenFileLimit() is not { } limit) return;
        _cpus ??= OnlineCpus();
        var threads = 0;
        foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
            if (int.TryParse(Path.GetFileName(dir), out var tid) && !ProfilerThreads.Contains(tid)) threads++;
        var open = Directory.EnumerateFileSystemEntries("/proc/self/fd").LongCount();
        var needed = (long)threads * _cpus.Length;
        var headroom = Math.Max(MinFreeDescriptors, limit / 4);
        if (open + needed + headroom <= limit) return;
        throw new ProfilerUnavailableException(
            $"perf_event needs {needed} file descriptors ({threads} threads x {_cpus.Length} CPUs), but ulimit -n is {limit} " +
            $"with {open} open, and {headroom} must stay free for the app. Raise the limit (ulimit -n, systemd LimitNOFILE, " +
            "docker --ulimit nofile) to at least " + (open + needed + headroom) + ".");
    }

    // The descriptors that always stay free for the app, at the least (a quarter of the limit when that is more).
    private const long MinFreeDescriptors = 256;

    private static int[] OnlineCpus()
    {
        // "0-3,8-11"
        var cpus = new List<int>();
        var text = File.ReadAllText("/sys/devices/system/cpu/online").Trim();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split('-');
            var from = int.Parse(range[0]);
            var to = range.Length > 1 ? int.Parse(range[1]) : from;
            for (var c = from; c <= to; c++) cpus.Add(c);
        }
        return cpus.ToArray();
    }

    private int[]? _cpus;

    /// <summary>Opens one event per CPU for the thread. False when the thread ended meanwhile or was refused.</summary>
    private bool OpenThread(int tid, bool throwOnRefusal)
    {
        _cpus ??= OnlineCpus();
        while (true)
        {
            var result = TryOpenThread(tid, throwOnRefusal);
            if (result is not null) return result.Value;
            // Over the locked-memory limit, which all the buffers share: every buffer smaller, from the first CPU on
            // (the buffers are mapped with the first thread, so nothing else is open yet). The events are opened again
            // for their wakeup watermark.
            CloseAll();
            _dataPages /= 2;
            _set.Note(QualityIssueKind.BufferReduced, $"ring buffers reduced to {_dataPages * Environment.SystemPageSize / 1024} KB per CPU (locked-memory limit)", degrades: false);
        }
    }

    /// <summary>True when opened, false when not, null when a buffer was over the locked-memory limit and can be smaller.</summary>
    private bool? TryOpenThread(int tid, bool throwOnRefusal)
    {
        foreach (var cpu in _cpus!)
        {
            var fd = OpenEvent(tid, cpu, throwOnRefusal);
            if (fd < 0) return false;
            if (!_buffers.ContainsKey(cpu))
            {
                RingBuffer? buffer;
                int mmapErrno;
                try { buffer = Map(fd, throwOnRefusal && _dataPages <= _minDataPages, out mmapErrno); }
                catch
                {
                    // Not in _buffers yet, so CloseAll would not close it.
                    Close(fd);
                    throw;
                }
                if (buffer is null)
                {
                    Close(fd);
                    if (_dataPages > _minDataPages && mmapErrno is EPERM or ENOMEM) return null;
                    return false;
                }
                _buffers[cpu] = buffer;
            }
            else if (Ioctl(fd, PERF_EVENT_IOC_SET_OUTPUT, _buffers[cpu].Fd) != 0)
            {
                var errno = Marshal.GetLastSystemError();
                Close(fd);
                _set.Note(QualityIssueKind.ThreadsNotSampled, $"thread {tid}: PERF_EVENT_IOC_SET_OUTPUT failed (errno {errno})", degrades: true);
                return false;
            }
            else
            {
                _redirected.Add((cpu, fd));
            }
        }
        return true;
    }

    private int OpenEvent(int tid, int cpu, bool throwOnRefusal)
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
            // The time tells which method was in reused code memory when the sample was taken (JitCodeHistory).
            *(ulong*)(attr + 24) = PERF_SAMPLE_IP | PERF_SAMPLE_TID | PERF_SAMPLE_TIME | PERF_SAMPLE_CALLCHAIN | RegsUser | (SampledStackBytes > 0 ? PERF_SAMPLE_STACK_USER : 0); // sample_type
            // With the kernel where allowed (perf_event_paranoid 1, CAP_PERFMON): time in system calls and page faults
            // counts, at the user stack that entered the kernel. Otherwise user space only, which perf_event_paranoid 2
            // (the usual default) allows for our own threads; the kernel time is then measured, not sampled.
            *(ulong*)(attr + 40) = FlagInherit | FlagExcludeHv | FlagExcludeCallchainKernel | FlagUseClockId | (KernelSampled ? 0 : FlagExcludeKernel) |
                FlagSampleIdAll; // the time of the records about lost ones: whether they are of the recording
            *(int*)(attr + 92) = CLOCK_MONOTONIC;
        }
        else
        {
            // One sample per context switch (its user call chain is where the thread blocked), and switch records
            // with timestamps that tell when it runs again and whether it was preempted.
            *(ulong*)(attr + 8) = PERF_COUNT_SW_CONTEXT_SWITCHES;
            *(ulong*)(attr + 16) = 1;
            *(ulong*)(attr + 24) = PERF_SAMPLE_IP | PERF_SAMPLE_TID | PERF_SAMPLE_TIME | PERF_SAMPLE_CALLCHAIN | RegsUser;
            // The switch is in the kernel, so the kernel cannot be excluded; its frames are left out of the chain.
            *(ulong*)(attr + 40) = FlagInherit | FlagExcludeHv | FlagExcludeCallchainKernel | FlagContextSwitch | FlagSampleIdAll | FlagUseClockId;
            // CLOCK_MONOTONIC, the clock of Stopwatch on Linux: the reader can tell which records are surely all in.
            *(int*)(attr + 92) = CLOCK_MONOTONIC;
        }
        // wakeup_watermark: the reader is woken when a buffer is half full, so a burst does not overflow it
        // before the next drain (otherwise every 10 ms).
        *(ulong*)(attr + 40) |= FlagWatermark;
        // A child process (Process.Start forks) would inherit the events too, and its samples would be named from
        // the mappings of this process.
        if (_inheritThread) *(ulong*)(attr + 40) |= FlagInheritThread;
        if (_readLost) *(ulong*)(attr + 32) = PERF_FORMAT_LOST; // read_format
        *(uint*)(attr + 48) = (uint)(_dataPages * Environment.SystemPageSize / 2);
        if (RegsUser != 0) *(ulong*)(attr + 80) = SampleLinkRegister ? Arm64LinkRegister : X64FrameAndStackPointer; // sample_regs_user
        *(uint*)(attr + 88) = (uint)SampledStackBytes; // sample_stack_user

        var fd = PerfEventOpen(attr, tid, cpu, -1, PERF_FLAG_FD_CLOEXEC, out var errno);
        if (fd >= 0) return fd;
        if (errno == ESRCH) return -1; // the thread ended meanwhile
        if (_readLost && _buffers.Count == 0 && errno == EINVAL)
        {
            // The first event: a kernel before 6.0 does not know PERF_FORMAT_LOST.
            _readLost = false;
            return OpenEvent(tid, cpu, throwOnRefusal);
        }
        if (_inheritThread && _buffers.Count == 0 && errno is EINVAL or E2BIG)
        {
            // The first event: a kernel before 5.13 does not know inherit_thread. The pid of each record tells
            // the child processes apart then.
            _inheritThread = false;
            return OpenEvent(tid, cpu, throwOnRefusal);
        }
        if (_mode == PerfMode.Cpu && KernelSampled && _buffers.Count == 0 && errno is EACCES or EPERM)
        {
            // The first event: the kernel is not allowed here, user space may be.
            KernelSampled = false;
            return OpenEvent(tid, cpu, throwOnRefusal);
        }
        var error = Refusal(errno, _mode);
        if (throwOnRefusal) throw error;
        _set.Note(QualityIssueKind.ThreadsNotSampled, $"thread {tid} not sampled: {error.Message}", degrades: true);
        return -1;
    }

    /// <summary>Tests only: every mmap of a ring buffer fails with this errno (the locked-memory limit, EPERM).</summary>
    internal static int? TestMmapErrno;

    /// <summary>Tests only: the data pages that all ring buffers may have together on each CPU, like the locked-memory limit; more is EPERM.</summary>
    internal static int? TestMaxTotalDataPages;
    private static long s_mappedDataPages;

    /// <summary>Tests only: no part of the stacks is taken (<see cref="NativeRecording.TakeStacks"/>), as before there was any.</summary>
    internal static bool TestNoStacks;

    /// <summary>Tests only: an mmap of more data pages than this fails with EPERM, like the locked-memory limit.</summary>
    internal static int? TestMaxDataPages;

    /// <summary>The data pages of the smallest ring buffer mapped (after any fallback).</summary>
    internal int DataPages => _dataPages;

    private RingBuffer? Map(int fd, bool throwOnRefusal, out int mmapErrno)
    {
        var pageSize = Environment.SystemPageSize;
        var length = (nuint)((1 + _dataPages) * pageSize);
        var testErrno = TestMmapErrno ?? (_dataPages > TestMaxDataPages || Volatile.Read(ref s_mappedDataPages) + _dataPages > TestMaxTotalDataPages * (long)_cpus!.Length ? EPERM : null);
        var map = testErrno is null ? Mmap(null, length, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0) : (void*)-1;
        mmapErrno = 0;
        if (map != (void*)-1) Interlocked.Add(ref s_mappedDataPages, _dataPages);
        if (map != (void*)-1) return new RingBuffer(fd, (byte*)map, length, pageSize, SampledStackBytes);
        mmapErrno = testErrno ?? Marshal.GetLastSystemError();
        var message = $"mmap of the perf ring buffer failed (errno {mmapErrno}). " +
            "The locked-memory limit for perf buffers is kernel.perf_event_mlock_kb (and RLIMIT_MEMLOCK, ulimit -l).";
        if (throwOnRefusal) throw new ProfilerUnavailableException(message);
        if (_dataPages <= _minDataPages) _set.Note(QualityIssueKind.ThreadsNotSampled, message, degrades: true);
        return null;
    }

    internal static ProfilerUnavailableException Refusal(int errno, PerfMode mode = PerfMode.Cpu)
    {
        var needed = mode == PerfMode.Cpu ? 2 : 1;
        var what = mode == PerfMode.Cpu
            ? "sampling the user space of your own process"
            : "the block (off-CPU) and OS wall profiles, which sample context switches in the kernel,";
        var paranoidText = ReadSmall("/proc/sys/kernel/perf_event_paranoid");
        var paranoid = int.TryParse(paranoidText, out var level) ? level : (int?)null;
        return errno switch
        {
            EACCES or EPERM when paranoid > needed => new ProfilerUnavailableException(
                $"perf_event_open was refused (errno {errno}): kernel.perf_event_paranoid is {paranoid}, " +
                $"and {what} {(mode == PerfMode.Cpu ? "needs" : "need")} {needed} or lower. " +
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

    private void DrainAll(bool final = false)
    {
        // Records of one thread can be in different CPU buffers (it blocks on one CPU, wakes on another).
        // Everything written before this point is in some buffer once all are read: process those in time order.
        var safe = (ulong)System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var buffer in _buffers.Values) Drain(buffer);
        if (final) CountUnreportedLoss();
        if (_mode == PerfMode.OffCpu) ProcessSwitches(final ? ulong.MaxValue : safe);
    }

    private RingBuffer.RecordHandler? _onRecord;

    private Action? _onHead;

    // The epoch starts are read after the kernel's write position: every reuse of code memory older than a sample
    // in the buffer is known then.
    private void Drain(RingBuffer buffer)
    {
        _clock = buffer.Clock;
        buffer.Read(_onRecord ??= OnRecord, _onHead ??= () => JitCode?.Update());
        _clock.Published = (ulong)System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>What tells when the records of a buffer were lost.</summary>
    private sealed class BufferClock
    {
        /// <summary>The time of the last record read: the records lost after it are younger.</summary>
        public ulong LastTime;
        /// <summary>When the last read gave its space back (just after): a buffer full until then takes records again.</summary>
        public ulong Published;
        /// <summary>The records that the kernel reported as lost, in or out of the recording.</summary>
        public long Lost;
    }

    // Of the buffer being read.
    private BufferClock _clock = new();

    /// <summary>
    /// The kernel reports lost records only together with the next record that fits: when none follows (the process went
    /// quiet after a burst, or the recording ended in it), no record says so. The events themselves have the count.
    /// </summary>
    private void CountUnreportedLoss()
    {
        foreach (var (cpu, buffer) in _buffers)
        {
            _clock = buffer.Clock;
            long lost;
            if (_readLost)
            {
                lost = LostRecords(buffer.Fd) - _clock.Lost;
                foreach (var (redirectedCpu, fd) in _redirected)
                    if (redirectedCpu == cpu) lost += LostRecords(fd);
            }
            else
            {
                // An older kernel has no count. A buffer without room for one more sample has most likely refused some.
                lost = buffer.WasFull ? 1 : 0;
            }
            if (lost <= 0) continue;
            UnreportedLoss += lost;
            OnLost(_clock.LastTime, (ulong)System.Diagnostics.Stopwatch.GetTimestamp(), lost);
        }
    }

    /// <summary>The threads that were there at the start and that the kernel did not let us sample. Valid after <see cref="Start"/>.</summary>
    internal int ThreadsRefused { get; private set; }

    /// <summary><see cref="SampleSet.NoStackBytes"/></summary>
    internal string NoStackBytes { set => _set.NoStackBytes = value; }

    /// <summary>The records lost that no record of the buffers told of (at least that many, on a kernel without a count).</summary>
    internal long UnreportedLoss { get; private set; }

    private static long LostRecords(int fd)
    {
        var values = stackalloc ulong[2]; // value, lost
        return LinuxInterop.Read(fd, values, 16) == 16 ? (long)values[1] : 0;
    }

    /// <summary>The methods that take memory of earlier ones (JIT).</summary>
    public JitCodeHistory? JitCode
    {
        get => _jitCode;
        init
        {
            _jitCode = value;
            if (value is not null && TakesStacks) (_osrCallers, _set.StackBytes) = (new OsrCallers(value), StackBytes);
        }
    }
    private readonly JitCodeHistory? _jitCode;
    private bool TakesStacks => _mode == PerfMode.Cpu && OsrCallers.Supported && _minDataPages >= StackDataPages;

    /// <summary>The epoch (<see cref="JitCodeHistory"/>) of a stack at its time (CLOCK_MONOTONIC, the clock of Stopwatch on Linux).</summary>
    private int Epoch(ulong time, ReadOnlySpan<ulong> stack) =>
        JitCode?.EpochOf((long)time, stack) ?? 0;

    private void OnRecord(uint type, ushort misc, ReadOnlySpan<byte> record)
    {
        var time = RecordTime(type, record);
        var previous = _clock.LastTime;
        _clock.LastTime = Math.Max(previous, time);
        // A sample has the pid after the ip; a switch record has it first (sample_id). Records of child processes
        // (a kernel without inherit_thread) are left out.
        var pidOffset = type == PERF_RECORD_SAMPLE ? 8 : type == PERF_RECORD_SWITCH ? 0 : -1;
        if (pidOffset >= 0 && record.Length >= pidOffset + 4 && MemoryMarshal.Read<int>(record[pidOffset..]) != ProcessId)
        {
            if (InWindow(time)) _otherProcessRecords++;
            return;
        }
        // A sampler that starts later makes its reader thread while this one samples, as the runtime's session does, and
        // the new thread inherits the events: its work is the profiler's, not the app's.
        if (pidOffset >= 0 && record.Length >= pidOffset + 8 && IsOwn(MemoryMarshal.Read<int>(record[(pidOffset + 4)..]), (long)time)) return;
        // A record outside the window counts nowhere, by its own time and not by when it is read here. (The switches are
        // read all the same: a thread may be off the CPU across the start or the end.)
        switch (type)
        {
            case PERF_RECORD_SAMPLE when _mode == PerfMode.OffCpu:
                if (InWindow(time)) _set.Records++;
                ParseSwitchSample(record);
                break;
            case PERF_RECORD_SAMPLE:
                if (!InWindow(time)) break;
                _set.Records++;
                ParseSample(record, (misc & PERF_RECORD_MISC_CPUMODE_MASK) == PERF_RECORD_MISC_KERNEL);
                break;
            case PERF_RECORD_SWITCH when _mode == PerfMode.OffCpu:
                if (InWindow(time)) _set.Records++;
                ParseSwitch(misc, record);
                break;
            case PERF_RECORD_LOST when record.Length >= 16:
                var lost = (long)MemoryMarshal.Read<ulong>(record[8..]); // u64 id, lost
                _clock.Lost += lost;
                OnLost(previous, LostUntil(previous, time), lost);
                break;
            case PERF_RECORD_THROTTLE:
                if (InWindow(time)) _set.Throttled++;
                break;
        }
    }

    /// <summary>
    /// When the record was written. Samples have it in their body, a throttle record starts with it; every other one ends
    /// with the sample_id (FlagSampleIdAll: u32 pid, tid; u64 time).
    /// </summary>
    // Also a thread that ended before its last records were read.
    private bool IsOwn(int tid, long time) => ProfilerThreads.Contains(tid) || _ownThreads.Threads.Did(tid, time);

    private static ulong RecordTime(uint type, ReadOnlySpan<byte> record)
    {
        var at = type switch { PERF_RECORD_SAMPLE => 16, PERF_RECORD_THROTTLE => 0, _ => record.Length - 8 };
        return at < 0 || record.Length < at + 8 ? 0 : MemoryMarshal.Read<ulong>(record[at..]);
    }

    /// <summary>
    /// The latest time of the records lost between two records of the buffer. The report comes with the next record that
    /// fits, which can be much later: the buffer was full until its last read gave the space back, and no longer.
    /// </summary>
    private ulong LostUntil(ulong after, ulong reported)
    {
        var until = _clock.Published != 0 && after <= _clock.Published ? Math.Min(reported, _clock.Published) : reported;
        return Math.Max(after + 1, until);
    }

    /// <summary>
    /// The kernel dropped <paramref name="count"/> records of one buffer, after the record before (<paramref name="after"/>)
    /// and up to <paramref name="time"/>. They count when they can be of the recording.
    /// </summary>
    private void OnLost(ulong after, ulong time, long count)
    {
        // After the end: every switch of the recording was read, and a thread still off the CPU was off until the end.
        if (after > Volatile.Read(ref _to)) return;
        if (time >= Volatile.Read(ref _from)) _set.Lost += count;
        if (_mode == PerfMode.OffCpu) _switches.Add((time, SwitchKind.Lost, 0, null));
    }

    private ulong RegsUser => SampleLinkRegister || SampledStackBytes > 0 ? PERF_SAMPLE_REGS_USER : 0;

    // The kernel walks at most kernel.perf_event_max_stack user frames (127 by default; root can raise it).
    private static readonly int MaxStack = int.TryParse(ReadSmall("/proc/sys/kernel/perf_event_max_stack"), out var max) && max > 0 ? max : 127;

    /// <summary>A walk that reached the kernel's limit was cut: its root becomes a frame that says so, not a wrong caller.</summary>
    private int MarkTruncated(int frames, int n)
    {
        if (frames < MaxStack || n == _stackScratch.Length) return n;
        _stackScratch[n++] = SampleSet.TruncatedFrame;
        return n;
    }

    /// <summary>The depth limit of the kernel's stack walk, for the profile's note.</summary>
    public static int StackLimit => MaxStack;

    /// <summary>
    /// After the call chain, with REGS_USER: u64 abi; the u64 registers if abi is not 0. arm64: appends x30, tagged, so the
    /// converter can put the caller of a leaf without a frame record back. x64 with STACK_USER (u64 size; the bytes; u64
    /// how many of them are the stack's, where size is not 0): appends the callers of OSR methods, tagged.
    /// </summary>
    private int AppendRegister(ReadOnlySpan<byte> rest, int n)
    {
        if (SampledStackBytes > 0)
        {
            if (rest.Length < 40 || MemoryMarshal.Read<ulong>(rest) == 0) return n;
            var size = MemoryMarshal.Read<ulong>(rest[24..]);
            if (size == 0 || size > StackBytes || (ulong)rest.Length < 40 + size) return n;
            var used = Math.Min(size, MemoryMarshal.Read<ulong>(rest[(32 + (int)size)..]));
            var memory = MemoryMarshal.Cast<byte, ulong>(rest.Slice(32, (int)used & ~7));
            return _osrCallers!.Append(_stackScratch, n, MemoryMarshal.Read<ulong>(rest[8..]), MemoryMarshal.Read<ulong>(rest[16..]), memory);
        }
        if (!SampleLinkRegister || n == 0 || n == _stackScratch.Length || rest.Length < 16) return n;
        if (MemoryMarshal.Read<ulong>(rest) == 0) return n; // PERF_SAMPLE_REGS_ABI_NONE: no user registers
        var lr = MemoryMarshal.Read<ulong>(rest[8..]);
        if (lr == 0 || lr >= PERF_CONTEXT_MAX) return n;
        _stackScratch[n++] = lr | SampleSet.LinkRegisterTag;
        return n;
    }

    // PERF_RECORD_SAMPLE with IP | TID | TIME | CALLCHAIN: u64 ip; u32 pid, tid; u64 time; u64 nr; u64 ips[nr].
    private void ParseSample(ReadOnlySpan<byte> body, bool inKernel)
    {
        if (body.Length < 32) return;
        var ip = MemoryMarshal.Read<ulong>(body);
        var tid = MemoryMarshal.Read<int>(body[12..]);
        var time = MemoryMarshal.Read<ulong>(body[16..]);
        var nr = MemoryMarshal.Read<ulong>(body[24..]);
        var chain = MemoryMarshal.Cast<byte, ulong>(body[32..]);
        if ((ulong)chain.Length < nr) return;
        chain = chain[..(int)nr];

        var n = 0;
        // In the kernel the chain holds the user part only: the kernel is one frame on top of it.
        if (inKernel) _stackScratch[n++] = SampleSet.KernelFrame;
        var frames = 0;
        foreach (var addr in chain)
        {
            if (addr >= PERF_CONTEXT_MAX) continue; // PERF_CONTEXT_USER and friends mark where a part starts
            if (n == _stackScratch.Length) break;
            _stackScratch[n++] = addr;
            frames++;
        }
        if (n == 0) _stackScratch[n++] = ip;
        n = MarkTruncated(frames, n);
        n = AppendRegister(body[(32 + (int)nr * 8)..], n);
        _set.Add(tid, _stackScratch.AsSpan(0, n), _set.PeriodNanos, Epoch(time, _stackScratch.AsSpan(0, n)));
    }

    // At equal times: the records lost are older than the record that came with the report, and the sample of a switch
    // comes just before its switch-out record.
    internal enum SwitchKind { Lost, OutSample, OutPreempted, Out, In }

    /// <summary>Tests: pairs these switch records as the reader would (no perf_event); <see cref="Stop"/> then returns the sets.</summary>
    internal void TestReplay(IEnumerable<(ulong Time, SwitchKind Kind, int Tid, ulong[]? Stack)> switches)
    {
        foreach (var s in switches)
        {
            var previous = _clock.LastTime;
            _clock.LastTime = s.Time;
            if (s.Kind == SwitchKind.Lost)
            {
                OnLost(previous, s.Time, 1);
                continue;
            }
            if (InWindow(s.Time)) _set.Records++;
            _switches.Add(s);
        }
        ProcessSwitches(ulong.MaxValue);
        FlushOffCpu();
    }

    /// <summary>Tests: one drain of these buffers, with the records as the kernel writes them (type, misc, body).</summary>
    /// <param name="safe">When the drain began; <see cref="ulong.MaxValue"/> for the last one.</param>
    /// <param name="published">When it gave the space of the buffers back.</param>
    /// <param name="buffers">What was read, per buffer.</param>
    internal void TestDrain(ulong safe, ulong published, params (int Buffer, (uint Type, ushort Misc, byte[] Body)[] Records)[] buffers)
    {
        foreach (var (buffer, records) in buffers)
        {
            if (!_testClocks.TryGetValue(buffer, out var clock)) _testClocks[buffer] = clock = new();
            _clock = clock;
            foreach (var (type, misc, body) in records) OnRecord(type, misc, body);
            _clock.Published = published;
        }
        if (_mode == PerfMode.OffCpu) ProcessSwitches(safe);
        if (safe == ulong.MaxValue) FlushOffCpu();
    }

    private readonly Dictionary<int, BufferClock> _testClocks = [];

    // A thread blocks at the same few places again and again: each distinct stack is one array, kept until the end.
    private readonly HashSet<ulong[]>.AlternateLookup<ReadOnlySpan<ulong>> _interned = new HashSet<ulong[]>(StackComparer.Instance).GetAlternateLookup<ReadOnlySpan<ulong>>();

    private ulong[] Intern(ReadOnlySpan<ulong> stack)
    {
        if (_interned.TryGetValue(stack, out var known)) return known;
        var copy = stack.ToArray();
        _interned.Add(copy);
        return copy;
    }

    private sealed class StackComparer : IEqualityComparer<ulong[]>, IAlternateEqualityComparer<ReadOnlySpan<ulong>, ulong[]>
    {
        public static readonly StackComparer Instance = new();
        public bool Equals(ulong[]? x, ulong[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(ulong[] stack) => SampleSet.Hash(0, stack);
        public bool Equals(ReadOnlySpan<ulong> probe, ulong[] stack) => probe.SequenceEqual(stack);
        public int GetHashCode(ReadOnlySpan<ulong> probe) => SampleSet.Hash(0, probe);
        public ulong[] Create(ReadOnlySpan<ulong> probe) => probe.ToArray();
    }
    private readonly List<(ulong Time, SwitchKind Kind, int Tid, ulong[]? Stack)> _switches = [];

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
        n = MarkTruncated(n, n);
        n = AppendRegister(body[(32 + (int)nr * 8)..], n);
        // No user frames (the thread was in the kernel only): still a switch, but nothing to attribute it to.
        _switches.Add((time, SwitchKind.OutSample, tid, n == 0 ? null : Intern(_stackScratch.AsSpan(0, n))));
    }

    // PERF_RECORD_SWITCH: only the sample_id (u32 pid, tid; u64 time); misc says out or in, and preempted.
    private void ParseSwitch(ushort misc, ReadOnlySpan<byte> body)
    {
        if (body.Length < 16) return;
        var tid = MemoryMarshal.Read<int>(body[4..]);
        var time = MemoryMarshal.Read<ulong>(body[8..]);
        var kind = (misc & PERF_RECORD_MISC_SWITCH_OUT) == 0 ? SwitchKind.In
            : (misc & PERF_RECORD_MISC_SWITCH_OUT_PREEMPT) != 0 ? SwitchKind.OutPreempted : SwitchKind.Out;
        _switches.Add((time, kind, tid, null));
    }

    /// <summary>Pairs each switch-out with the next switch-in of the same thread, for the records older than <paramref name="upTo"/>.</summary>
    private void ProcessSwitches(ulong upTo)
    {
        _switches.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Kind.CompareTo(b.Kind));
        var done = 0;
        foreach (var (time, kind, tid, stack) in _switches)
        {
            if (time >= upTo) break;
            done++;
            _lastTime = Math.Max(_lastTime, time);
            switch (kind)
            {
                case SwitchKind.OutSample:
                    // It ran again before the window, unseen: that wait is no part of the recording.
                    _unknownOff.Remove(tid);
                    _unknownOffAll.Remove(tid);
                    if (stack is not null)
                    {
                        var epoch = Epoch(time, stack);
                        _offCpu[tid] = (time, stack, epoch);
                        if (_offAll is not null) _offAll[tid] = (time, stack, epoch);
                    }
                    else
                    {
                        _offCpu.Remove(tid);
                        _offAll?.Remove(tid);
                    }
                    break;
                case SwitchKind.OutPreempted:
                    _offCpu.Remove(tid); // it wanted to run: that time is not blocking (but it is wall time)
                    break;
                case SwitchKind.Lost:
                    // Records were lost before this point: the switch-in of any thread still off the CPU may be among
                    // them, and pairing its switch-out with a later switch-in would count time it ran. Drop those.
                    Discard(_set, _offCpu, _unknownOff, time);
                    if (_offAll is not null) Discard(_offAllSet!, _offAll, _unknownOffAll, time);
                    break;
                case SwitchKind.In:
                    if (_offCpu.Remove(tid, out var off) && time >= off.Time)
                        AddInterval(_set, tid, off, time);
                    if (_unknownOff.Remove(tid) && time >= Volatile.Read(ref _from)) _set.Discarded++;
                    if (_unknownOffAll.Remove(tid) && time >= Volatile.Read(ref _from)) _offAllSet!.Discarded++;
                    if (_offAll is not null && _offAll.Remove(tid, out var all) && time >= all.Time)
                        AddInterval(_offAllSet!, tid, all, time);
                    break;
            }
        }
        _switches.RemoveRange(0, done);
    }

    // The threads off the CPU when records were lost before the window. Their wait is of the recording only if it goes on
    // into it, which their next switch-in tells, or that they never came back; then it is one left out, because where or
    // since when it waits is not known.
    private readonly HashSet<int> _unknownOff = [];
    private readonly HashSet<int> _unknownOffAll = [];

    /// <summary>Leaves out the intervals of the threads off the CPU at a loss, and counts the ones that can be of the recording.</summary>
    private void Discard(SampleSet set, Dictionary<int, (ulong Time, ulong[] Stack, int Epoch)> off, HashSet<int> unknown, ulong lost)
    {
        var beforeWindow = lost < Volatile.Read(ref _from);
        foreach (var (tid, interval) in off)
        {
            if (beforeWindow) unknown.Add(tid);
            else if (interval.Time <= Volatile.Read(ref _to)) set.Discarded++;
        }
        off.Clear();
    }

    /// <summary>Whether the thread still exists (tests replace it: their threads do not).</summary>
    internal Func<int, bool> IsAlive { get; init; } = tid => Directory.Exists($"/proc/self/task/{tid}");

    private ulong _lastTime;

    /// <summary>
    /// Threads still off the CPU when the recording ends count until its end (without a window, the last event seen).
    /// </summary>
    private void FlushOffCpu()
    {
        var end = Volatile.Read(ref _to) is var to && to != ulong.MaxValue ? to : _lastTime;
        foreach (var (tid, off) in _offCpu)
            if (end > off.Time) AddInterval(_set, tid, off, end);
        _offCpu.Clear();
        // Off the CPU at a loss before the window, and not seen since: a wait over the whole recording, unless the thread ended.
        _set.Discarded += _unknownOff.Count(IsAlive);
        _unknownOff.Clear();
        if (_offAll is null) return;
        foreach (var (tid, off) in _offAll)
            if (end > off.Time) AddInterval(_offAllSet!, tid, off, end);
        _offAll.Clear();
        _offAllSet!.Discarded += _unknownOffAll.Count(IsAlive);
        _unknownOffAll.Clear();
    }

    private void CloseAll()
    {
        foreach (var (_, fd) in _redirected) Close(fd);
        _redirected.Clear();
        foreach (var buffer in _buffers.Values) buffer.Dispose();
        _buffers.Clear();
    }

    private static string? ThreadName(int tid) => ReadSmall($"/proc/self/task/{tid}/comm");

    private static string? ReadSmall(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>One mapped perf ring buffer: a metadata page, then 2^n data pages.</summary>
    private sealed class RingBuffer(int fd, byte* map, nuint length, int pageSize, int stackBytes) : IDisposable
    {
        public int Fd => fd;

        public BufferClock Clock { get; } = new();

        /// <summary>At the last read, one more sample of the deepest stack may not have fitted.</summary>
        public bool WasFull { get; private set; }

        private byte[] _record = new byte[4096]; // a record that wraps around the end of the buffer

        public delegate void RecordHandler(uint type, ushort misc, ReadOnlySpan<byte> record);

        public void Read(RecordHandler handle, Action? afterHead = null)
        {
            // struct perf_event_mmap_page: data_head at 1024, data_tail at 1032, data_offset 1040, data_size 1048.
            ref var headRef = ref *(ulong*)(map + 1024);
            ref var tailRef = ref *(ulong*)(map + 1032);
            var dataOffset = *(ulong*)(map + 1040);
            var dataSize = *(ulong*)(map + 1048);
            if (dataSize == 0) { dataOffset = (ulong)pageSize; dataSize = length - (nuint)pageSize; }
            var data = map + dataOffset;

            var head = Volatile.Read(ref headRef); // the kernel's write position (acquire)
            afterHead?.Invoke();
            var tail = tailRef;
            // struct perf_event_header, ip, pid, tid, time, nr, the chain with its context marks, abi, the registers, the stack.
            var largest = (ulong)(8 + 32 + (MaxStack + 8) * 8 + 24 + (stackBytes == 0 ? 0 : 16 + stackBytes));
            WasFull = dataSize - (head - tail) < Math.Min(largest, dataSize / 2);
            while (tail + 8 <= head)
            {
                // Records are 8-byte aligned and the data size is a power of two: a header never wraps.
                var at = (int)(tail & (dataSize - 1));
                var type = *(uint*)(data + at);
                var misc = *(ushort*)(data + at + 4);
                var size = *(ushort*)(data + at + 6);
                if (size < 8 || tail + size > head) break;
                if ((ulong)at + size <= dataSize)
                {
                    // Read in place: the kernel does not write there before the tail moves past it.
                    handle(type, misc, new ReadOnlySpan<byte>(data + at + 8, size - 8));
                }
                else
                {
                    if (_record.Length < size) _record = new byte[size];
                    Copy(data, dataSize, tail, size, _record);
                    handle(type, misc, _record.AsSpan(8, size - 8));
                }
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
            Interlocked.Add(ref s_mappedDataPages, -(long)(length / (nuint)pageSize - 1));
            Close(fd);
        }
    }
}
