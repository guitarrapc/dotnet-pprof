using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static DotNetPprof.Native.Sampling.Windows.WindowsInterop;

namespace DotNetPprof.Native.Sampling.Windows;

/// <summary>
/// Samples the threads of this process on Windows, without administrator rights: at random moments, some hundred times a second, each thread
/// that is on a CPU at that moment is suspended for some microseconds, its registers and its stack are copied, and it
/// runs on. A sample has the CPU time that the thread used since its sample before (QueryThreadCycleTime).
/// </summary>
/// <remarks>
/// The loop is native code (native/dotnet_pprof_sampler.c says why, and what it may do while a thread is suspended). The
/// reader thread here lists the threads of the process and walks the copied stacks (<see cref="X64Unwinder"/>).
/// </remarks>
/// <remarks>
/// Every method here, and of <see cref="X64Unwinder"/> and <see cref="X64Code"/>, is compiled once and optimized
/// (AggressiveOptimization), not in the tiers of the runtime. This code first runs when a recording begins, in the middle
/// of the app's life, and with tiers the runtime compiles it a second time after 30 calls. In an app that makes and drops
/// code all the time (dynamic methods, collectible assemblies) code that is compiled a second time during a recording
/// sets off a state of the .NET 10 runtime in which a table of its own grows without end (docs/native.md, How it works on
/// Windows). Without tiers for this code that began later in SamplerStress stress, not never: the class library's code
/// that is called from here is still compiled in tiers.
/// </remarks>
internal sealed unsafe class WindowsCpuSource : ISampleSource
{
    private const int MaxThreads = 8192;
    private const int RingBytes = 16 << 20;
    private const int MaxStackBytes = 64 << 10;
    private const int MaxFrames = 1024;
    // So many samples of a thread share the CPU time that it used from the first to the last of them, each by the time
    // between two looks when it was taken: every moment of the thread on a CPU had the same chance to be seen. The time since
    // the sample before, given to one sample alone, has the same mean, but varies much more for work in short pieces.
    private const int SharingSamples = 16;
    private const int SharingFrames = 4096;
    private const uint WatchMilliseconds = 20;
    private static readonly TimeSpan DrainInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan ListInterval = TimeSpan.FromMilliseconds(20);

    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMilliseconds(100);

    private static readonly uint s_processors = (uint)Math.Clamp(Environment.ProcessorCount, 1, 64);

    private sealed class ThreadState
    {
        public required int Tid;
        public required nint Handle;
        public int Slot = -1;
        public bool Own;            // the profiler's: not sampled, and its CPU time is not the app's
        // Cycles since the start of the thread:
        public ulong Baseline;      // when the window opened (or it was first seen, if that was later), or 0 for a thread that started in it
        public ulong Last;          // at its last sample in the window,
        public long LastTime;       // which was then
        public ulong? AtClose;      // as the window closed, a moment after its end
        public ulong? End;          // at the end of the window, or of the thread
        public ulong Sampled;       // those that samples in the window have
        public ulong Total => End.GetValueOrDefault() is var end && end > Baseline ? end - Baseline : 0;
        public string? Name;
        public long Looks;          // samples taken of it
        public ulong WokenBefore;   // looks that left it out before the window opened (NativeSlot.Woken),
        public ulong? WokenEnd;     // and until it closed
        public bool Counted;        // it ended, or the recording did, while the window was open: its CPU time is the window's

        // The samples whose values are not given yet.
        public readonly List<ulong> Frames = [];
        public readonly List<(int Frames, long Interval)> Samples = [];
        public ulong Cycles;
    }

    private readonly long _periodNanos;
    private readonly SampleSet _set;
    private readonly X64Unwinder _unwinder = new();
    private readonly ulong[] _frames = new ulong[MaxFrames];
    private readonly Dictionary<int, ThreadState> _threads = [];
    // Of the threads that are done, in cycles. Nothing is kept per thread that has ended: an app can start and end
    // threads for as long as it is recorded.
    private ulong _total, _without, _counted;
    private ulong _atTicks; // of threads that were often found just woken: see QualityIssueKind.StartsAtClockTicks
    private readonly Stack<int> _freeSlots = new();
    private readonly List<ThreadState> _retiring = [];
    private readonly HashSet<int> _listed = [];
    private readonly ManualResetEvent _stop = new(false), _watchStop = new(false);
    private readonly AutoResetEvent _data = new(false);
    private readonly Lock _gate = new();
    // The threads of the last list, for the end of the window, which waits for no lock: whoever holds one can lose its core.
    // CloseWindow sets _to and then takes this array. The reader replaces it, and closes the handles of the threads that are
    // no longer in it only at the next list, if _to is not set by then: so either CloseWindow has the new array, or the
    // handles stay open to the end (Dispose).
    private ThreadState[] _current = [];
    private readonly List<ThreadState> _ended = []; // without a slot, gone from _threads, handle still open
    private readonly ProfilerThreadWatch _own = ProfilerThreads.Watch();
    private int _running;
    private NativeSampler* _native;
    private nint _process, _timer;
    private Exception? _readerError;
    private ulong _missed; // cycles of looks that could not stop the thread
    private Thread? _loop, _watch, _reader;
    private volatile bool _done;
    private bool _disposed;
    private uint _loopResult;
    private long _from = long.MaxValue, _to = long.MaxValue; // under _gate
    private long _closed, _closing; // when the process's cycles had been read at the end of the window, and the ticks from before that until the threads' were
    private ulong _processCycles; // of the process: when the window opened, then those in the window
    private long _opened; // the system time at which the window opened, as the creation times of threads have it
    private (ulong Ticks, ulong Lost) _atOpen, _atClose; // the counters of the loop, which counts from its start
    private int _unlisted;
    private readonly Action? _onList;

    /// <summary>Statistics for tests and measurements.</summary>
    internal NativeSampler Statistics { get; private set; }
    /// <summary>The looks in the window, and the samples in it that found no room.</summary>
    internal (ulong Ticks, ulong Lost) InWindow { get; private set; }
    /// <summary>For tests: so many of the next snapshots of the threads fail.</summary>
    internal int FailingLists;
    /// <summary>For tests: starting this one of the three threads fails (1 to 3).</summary>
    internal int FailingThread;
    /// <summary>For tests: as on a Windows without the timer.</summary>
    internal bool WithoutTimer;
    internal long Incomplete { get; private set; }
    internal long Walked { get; private set; }
    internal delegate void IncompleteStack(ReadOnlySpan<ulong> frames, NativeRecord* record);
    internal IncompleteStack? IncompleteHook;
    internal delegate void RecordTaken(NativeRecord* record);
    internal RecordTaken? RecordHook;
    /// <summary>For tests: while the reader changes the list of the threads; at the end before the look at the CPU time of the process; between that look and the one at the clock; and before the looks at the threads.</summary>
    internal Action? ListHook, EndHook, ReadHook, CloseHook;

    /// <param name="periodNanos">The time between two looks at the threads, on average.</param>
    /// <param name="onList">Called about every 100 ms while sampling (the modules, for the symbols).</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public WindowsCpuSource(long periodNanos, Action? onList = null)
    {
        _onList = onList;
        _periodNanos = periodNanos;
        _set = new SampleSet { PeriodNanos = periodNanos };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Start()
    {
        try
        {
            if (dpp_sampler_size() != (uint)(sizeof(NativeSampler) | sizeof(NativeSlot) << 16)) throw new ProfilerUnavailableException($"{SamplerLibrary}.dll is of another version of DotNetPprof.");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new ProfilerUnavailableException($"the OS CPU sampler needs {SamplerLibrary}.dll next to the app, and it could not be loaded: {e.Message}", e);
        }
        // Exported by every Windows, but not documented: without them a process that ends while it is sampled could hang.
        if (!NativeLibrary.TryLoad("ntdll.dll", out var ntdll) || !NativeLibrary.TryGetExport(ntdll, "LdrLockLoaderLock", out var lockLoader) ||
            !NativeLibrary.TryGetExport(ntdll, "LdrUnlockLoaderLock", out var unlockLoader))
            throw new ProfilerUnavailableException("this Windows has no LdrLockLoaderLock, which the OS CPU sampler needs.");
        _timer = WithoutTimer ? 0 : HighResolutionTimer();
        if (_timer == 0) throw new ProfilerUnavailableException("the OS CPU sampler needs a high-resolution timer, which Windows has since Windows 10 1803 and Windows Server 2019.");
        _ = s_nanosPerCycle.Value;
        _process = OpenProcess(ProcessQueryInformation | ProcessVmRead, 0, (uint)Environment.ProcessId);
        _native = (NativeSampler*)NativeMemory.AllocZeroed((nuint)sizeof(NativeSampler));
        _native->Slots = (NativeSlot*)NativeMemory.AllocZeroed(MaxThreads, (nuint)sizeof(NativeSlot));
        _native->Ring = (byte*)VirtualAlloc(null, RingBytes, MemReserve | MemCommit, PageReadWrite);
        if (_native->Ring == null) throw new ProfilerUnavailableException("no memory for the sampler's buffer.");
        _native->RingSize = RingBytes;
        _native->MaxStack = MaxStackBytes;
        _native->Processors = s_processors;
        _native->CyclesPerMillisecond = Math.Max(1, (long)(1e6 / s_nanosPerCycle.Value));
        _native->LockLoader = lockLoader;
        _native->UnlockLoader = unlockLoader;
        _native->Period = _periodNanos / 100;
        _native->Stop = _stop.SafeWaitHandle.DangerousGetHandle();
        _native->WatchStop = _watchStop.SafeWaitHandle.DangerousGetHandle();
        _native->Timer = _timer;
        _native->Data = _data.SafeWaitHandle.DangerousGetHandle();

        using var ready = new CountdownEvent(3);
        try
        {
            _watch = Run("dotnet-pprof watch", ready, () => dpp_sampler_watch(_native, WatchMilliseconds));
            _reader = Run("dotnet-pprof reader", ready, Read);
            _loop = Run("dotnet-pprof sampler", ready, () => _loopResult = dpp_sampler_run(_native));
            ready.Wait();
            // Refused now, the profile can still come from the runtime's sampler.
            var listed = false;
            for (var attempt = 0; attempt < 3 && !listed; attempt++)
                lock (_gate) listed = List();
            if (!listed) throw new ProfilerUnavailableException("the threads of this process could not be listed, which the OS CPU sampler needs.");
        }
        catch
        {
            EndThreads(); // those that did start, while what they use is there
            throw;
        }
    }

    // The loop first: it may hold a thread to its end, and only the watcher gets it out where it is stuck with one.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EndThreads()
    {
        Volatile.Write(ref _native->Stopping, 1);
        _stop.Set();
        _loop?.Join();
        _watchStop.Set();
        _watch?.Join();
        _done = true;
        _data.Set();
        _reader?.Join();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Thread Run(string name, CountdownEvent ready, Action body)
    {
        if (FailingThread > 0 && --FailingThread == 0) throw new OutOfMemoryException("(test)");
        var thread = new Thread(() =>
        {
            var own = ProfilerThreads.AddCurrent();
            Interlocked.Increment(ref _running);
            ready.Signal();
            try { body(); }
            finally { ProfilerThreads.Remove(own); }
        }) { IsBackground = true, Name = name, Priority = ThreadPriority.Highest };
        thread.UnsafeStart();
        return thread;
    }

    public string CpuComment =>
        "dotnet-pprof: on-CPU, sampled by the OS (Windows): at random moments the threads that are on a CPU are stopped for some microseconds; " +
        "CPU time of each thread from its cycle counter, user and kernel mode; stacks by the unwind tables of the libraries, and for code that the JIT made from its instructions; " +
        "a function that runs for less than about 1 ms at a time right after a Sleep or a timer is approximate (every look is right after an interrupt of the clock, which also wakes such threads); " +
        $"the threads were looked at {InWindow.Ticks} times: a function that ran at only a few of those moments can be far off by chance";

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long OpenWindow(long start)
    {
        lock (_gate)
        {
            // Without a list now the threads known so far have their baseline all the same, and List gives the others theirs.
            List();
            // The window begins only now: the wait for the reader and the list can take long (0.1 s and more where many threads
            // come and go), and the counters are read now. What the app did meanwhile would be missing in the recording's time.
            start = Stopwatch.GetTimestamp();
            QueryProcessCycleTime(GetCurrentProcess(), out _processCycles);
            GetSystemTimeAsFileTime(out _opened);
            foreach (var thread in _threads.Values)
            {
                thread.Baseline = Cycles(thread);
                thread.WokenBefore = Woken(thread);
            }
            _atOpen = Counters();
            _from = start;
            return start;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long CloseWindow(long end)
    {
        // All of it now, one after the other, and nothing that waits for the reader, which can be busy with a buffer full of
        // samples: what the app does meanwhile is not the recording's, nor are the samples lost then.
        // The end is now, and not when it was asked for: until here samples were taken, and the counters are read now. (The first
        // time this method has to be compiled in between.)
        end = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _to, end); // before the read of _current, see there
        Volatile.Write(ref _native->Stopping, 1);
        EndHook?.Invoke();
        _atClose = Counters();
        // This thread can lose its core between any two of these, and what the app does then cannot be told apart later. So
        // the total comes first, right at the end; the threads after it say only whose time it is (Settle).
        var threads = _current;
        foreach (var thread in threads) if (thread.Own) thread.AtClose = Cycles(thread);
        // A time on both sides of the read: Settle needs the latest that it can have been, and the longest that it can be ago.
        var before = Stopwatch.GetTimestamp();
        QueryProcessCycleTime(GetCurrentProcess(), out var cycles);
        ReadHook?.Invoke();
        _processCycles = cycles - _processCycles;
        _closed = Stopwatch.GetTimestamp();
        CloseHook?.Invoke();
        foreach (var thread in threads)
        {
            thread.AtClose ??= Cycles(thread);
            thread.WokenEnd = Woken(thread);
        }
        _closing = Stopwatch.GetTimestamp() - before;
        _stop.Set();
        return end;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal (ulong Ticks, ulong Lost) Counters() => (Volatile.Read(ref _native->Ticks), Volatile.Read(ref _native->Lost));

    // While the slot is the thread's.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ulong Woken(ThreadState thread) => thread.Slot < 0 ? 0 : Volatile.Read(ref _native->Slots[thread.Slot].Woken);

    /// <summary>For tests: the threads whose handles are held now (listed, and ended with a slot not yet given back).</summary>
    internal (int Listed, int Retiring) Held { get { lock (_gate) return (_threads.Count, _retiring.Count); } }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static ulong Cycles(ThreadState thread) => QueryThreadCycleTime(thread.Handle, out var cycles) != 0 ? cycles : thread.Last;

    // The counter of a thread was read a moment after the window's end (longer, if the thread that closed it lost its core). A
    // thread uses no more than one core: at the end it had at most its last sample's cycles and the time since then.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ulong AtEnd(ThreadState thread, ulong cycles)
    {
        if (_to == long.MaxValue || _from == long.MaxValue) return cycles;
        var (time, before) = thread.LastTime != 0 ? (thread.LastTime, thread.Last) : (_from, thread.Baseline);
        return Math.Min(cycles, before + (ulong)(Stopwatch.GetElapsedTime(time, Math.Max(time, _to)).TotalNanoseconds / s_nanosPerCycle.Value));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Read()
    {
        // An exception that leaves a thread ends the app. The recording fails instead, and says why.
        try { ReadUntilDone(); }
        catch (Exception e) { _readerError = e; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReadUntilDone()
    {
        // The other two are the profiler's own as well: they are known once they run.
        while (Volatile.Read(ref _running) < 3 && !_done) Thread.Sleep(1);
        long listed = 0, snapshot = 0;
        uint turn = 0;
        while (!_done)
        {
            SetThreadIdealProcessor(GetCurrentThread(), turn++ % s_processors); // as the loop does
            _data.WaitOne(DrainInterval);
            if (_onList is not null && Stopwatch.GetElapsedTime(snapshot) >= SnapshotInterval)
            {
                snapshot = Stopwatch.GetTimestamp();
                _onList();
            }
            lock (_gate)
            {
                Drain();
                if (_to != long.MaxValue || Stopwatch.GetElapsedTime(listed) < ListInterval) continue;
                listed = Stopwatch.GetTimestamp();
                List();
            }
        }
    }

    // Under _gate.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Drain()
    {
        var written = Volatile.Read(ref _native->Written);
        while (_native->Read != written)
        {
            var at = _native->Read & (RingBytes - 1);
            var record = (NativeRecord*)(_native->Ring + at);
            if (record->Size == NativeRecord.Wrap) { Volatile.Write(ref _native->Read, _native->Read + (RingBytes - at)); continue; }
            Take(record);
            Volatile.Write(ref _native->Read, _native->Read + record->Size);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Take(NativeRecord* record)
    {
        if (record->Time < _from || record->Time > Volatile.Read(ref _to) || _own.Threads.Did((int)record->Tid, record->Time)) return;
        // The CPU time since the sample before, or since the window opened. A thread that ended may be listed as such already.
        if (!_threads.TryGetValue((int)record->Tid, out var thread) && (thread = _retiring.Find(t => t.Tid == (int)record->Tid)) is null) return;
        var since = Math.Max(thread.Last, thread.Baseline);
        if (record->Cycles <= since) return; // from before the window
        var cycles = record->Cycles - since;
        thread.Last = record->Cycles;
        thread.LastTime = record->Time;
        thread.Sampled += cycles;
        if ((record->Flags & NativeRecord.NotStopped) != 0)
        {
            Keep(thread, [SampleSet.WithoutSampleFrame], record->Interval, cycles);
            return;
        }
        thread.Looks++;
        RecordHook?.Invoke(record);
        var sp = record->Registers[4];
        var count = _unwinder.Walk(record->Registers, (byte*)(record + 1), (int)record->StackBytes, _frames.AsSpan(0, MaxFrames - 1), out var complete);
        record->Registers[4] = sp;
        Walked++;
        if (!complete)
        {
            if ((record->Flags & NativeRecord.StackCut) == 0 && count < MaxFrames - 1)
            {
                Incomplete++;
                IncompleteHook?.Invoke(_frames.AsSpan(0, count), record);
            }
            _frames[count++] = SampleSet.TruncatedFrame;
        }
        Keep(thread, _frames.AsSpan(0, count), record->Interval, cycles);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Keep(ThreadState thread, ReadOnlySpan<ulong> frames, long interval, ulong cycles)
    {
        _set.Records++;
        thread.Frames.AddRange(frames);
        thread.Samples.Add((frames.Length, interval));
        thread.Cycles += cycles;
        if (thread.Samples.Count == SharingSamples || thread.Frames.Count > SharingFrames) Share(thread);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Share(ThreadState thread)
    {
        double intervals = 0;
        foreach (var (_, interval) in thread.Samples) intervals += interval;
        var frames = CollectionsMarshal.AsSpan(thread.Frames);
        foreach (var (count, interval) in thread.Samples)
        {
            var share = interval / intervals;
            var value = (long)(Nanos(thread.Cycles) * share);
            if (frames[0] != SampleSet.WithoutSampleFrame) _set.Add(thread.Tid, frames[..count], value);
            else
            {
                _set.AddMeasured(thread.Tid, frames[..count], 1, value);
                if (!thread.Own) _missed += (ulong)(thread.Cycles * share);
            }
            frames = frames[count..];
        }
        thread.Frames.Clear();
        thread.Samples.Clear();
        thread.Cycles = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long Nanos(ulong cycles) => (long)(cycles * s_nanosPerCycle.Value);

    // Under _gate: takes the threads that are new, and gives back the slots of those that ended. False where Windows did
    // not say which threads there are: then those known so far stay, and the next list has the others.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool List()
    {
        if (Volatile.Read(ref _to) != long.MaxValue) return true;
        foreach (var thread in _ended) CloseHandle(thread.Handle);
        _ended.Clear();
        // Free: the loop writes no more samples of it, and those that it wrote are taken now, while the thread is known.
        var free = _retiring.FindAll(t => Volatile.Read(ref _native->Slots[t.Slot].State) == NativeSlot.Free);
        Drain();
        foreach (var thread in free)
        {
            Share(thread);
            Count(thread);
            CloseHandle(thread.Handle);
            _freeSlots.Push(thread.Slot);
            _retiring.Remove(thread);
        }
        _listed.Clear();
        if (!ThreadIds(_listed)) return false;
        // The runtime's session reader and the like: the profiler's own work is not the app's. Windows gives an id to
        // another thread only when nobody holds a handle of the first any more, so a listed thread stays the same one.
        var own = _own.Threads;
        var now = Stopwatch.GetTimestamp();
        if (Volatile.Read(ref _to) != long.MaxValue) return true; // closed meanwhile: the threads stay as they were then
        ListHook?.Invoke();
        var changed = false;
        foreach (var tid in _listed)
        {
            if (_threads.ContainsKey(tid)) continue;
            var handle = OpenThread(ThreadSuspendResume | ThreadGetContext | ThreadQueryLimitedInformation, 0, (uint)tid);
            if (handle == 0) continue; // ended meanwhile
            var thread = new ThreadState { Tid = tid, Handle = handle, Name = ThreadName(handle), Own = own.Did(tid, now) };
            _threads[tid] = thread;
            changed = true;
            // It ran before the window opened, but no list then had it: what it used until now is not known to be the window's.
            if (_from != long.MaxValue && (GetThreadTimes(handle, out var created, out _, out _, out _) == 0 || created < _opened)) thread.Baseline = Cycles(thread);
            if (thread.Own) continue;
            if (!_freeSlots.TryPop(out var slot))
            {
                if (_native->SlotCount == MaxThreads) { _unlisted++; continue; } // its CPU time is still counted
                slot = (int)_native->SlotCount;
            }
            thread.Slot = slot;
            ref var s = ref _native->Slots[slot];
            s = new NativeSlot { Thread = handle, Tid = (uint)tid };
            Volatile.Write(ref s.State, NativeSlot.Live);
            if (slot == _native->SlotCount) Volatile.Write(ref _native->SlotCount, _native->SlotCount + 1);
        }
        foreach (var (tid, thread) in _threads)
        {
            if (!thread.Own && own.Did(tid, now))
            {
                // It said only after it was listed that it is the profiler's. No sample of it is taken (see Take) any more.
                thread.Own = true;
                if (thread.Slot >= 0) Volatile.Write(ref _native->Slots[thread.Slot].State, NativeSlot.Retire);
            }
            if (_listed.Contains(tid)) continue;
            _threads.Remove(tid);
            changed = true;
            thread.End = Cycles(thread); // it had ended before the look at _to above: all of it is in the window
            Finish(thread);
            if (thread.Slot < 0) { Count(thread); _ended.Add(thread); continue; }
            Volatile.Write(ref _native->Slots[thread.Slot].State, NativeSlot.Retire);
            _retiring.Add(thread);
        }
        // From here on nobody finds the ended threads any more. (Exchange: the look at _to in the next list comes after it.)
        if (changed) Interlocked.Exchange(ref _current, [.. _threads.Values]);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AddNotes(ulong total, ulong without)
    {
        if (_set.Truncated > 0)
            _set.Note(QualityIssueKind.StacksTruncated,
                $"{_set.Truncated} of {_set.Samples} stacks have the root [truncated]: they are deeper than {MaxStackBytes >> 10} KB, or a caller could not be told from the code " +
                "(it was freed meanwhile, or generated without unwind information). Their outer callers are missing", degrades: false);
        // A sample that found no room leaves its CPU time to the next one of its thread: the total is right, the shares less so.
        var lost = InWindow.Lost; // as the records: only those of the window
        _set.Lost = (long)lost;
        if (_set.LossRatio > 0)
            _set.Note(QualityIssueKind.RecordsLost,
                $"{lost} samples ({_set.LossRatio:P2}) found no room, because the reader could not keep up: their CPU time is with the next sample of the thread", degrades: _set.LossRatio > 0.01);
        if (_atTicks > total / 20)
            _set.Note(QualityIssueKind.StartsAtClockTicks,
                $"{100.0 * _atTicks / total:0} % of the CPU time is of threads that often began to run at a tick of the system clock (after a Sleep, a timer, a wait with a timeout). " +
                "The sampler looks at those same ticks, so it sees such a thread at the same few moments after each wait: a function that runs for less than about 1 ms right after the wait " +
                "can show far too little or too much (0.1 to 1.4 times its CPU time were measured), and the functions that run after it have the difference. " +
                "Functions that run for a millisecond or more at a time are right", degrades: false);
        if (_unlisted > 0)
            _set.Note(QualityIssueKind.ThreadsNotSampled, $"{_unlisted} threads were not sampled (more than {MaxThreads} at once): their CPU time is in the frame [cpu time without a sample]", degrades: true);
        // Work of the app from right after the end cannot be told from work in the window that no sample has (Settle). Only that
        // time is in doubt, so this explains it, and whether it is much is for the next one to say: with every core busy the
        // end is often held up, and the values are right all the same.
        if (_to != long.MaxValue && without > total / 100 && Stopwatch.GetElapsedTime(_to, Math.Max(_to, _closed)) is var held && held >= TimeSpan.FromMilliseconds(5))
            _set.Note(QualityIssueKind.ThreadsNotSampled,
                $"the thread that ended the recording was held up for {held.TotalMilliseconds:0} ms at that moment: CPU time that the app used right after the end can be in the frame [cpu time without a sample]", degrades: false);
        if (without > total / 10 && Nanos(without) > 10_000_000)
            _set.Note(QualityIssueKind.ThreadsNotSampled,
                $"{100.0 * without / total:0} % of the CPU time has no sample (more busy threads than processors, threads that end within some milliseconds, libraries being loaded, or a very short recording): it is in the frame [cpu time without a sample]", degrades: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Finish(ThreadState thread)
    {
        // Listed just as the window closed, so not among those whose counters were read then: what its samples say. The rest
        // of its time is in that of the process.
        thread.End ??= _to == long.MaxValue ? Cycles(thread) : thread.AtClose is { } then ? AtEnd(thread, then) : Math.Max(thread.Last, thread.Baseline);
        thread.Name = ThreadName(thread.Handle) ?? thread.Name;
        thread.Counted = _from != long.MaxValue;
    }

    // The window has ended, and every thread has its End: makes the total right, and the threads' part of it.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Settle()
    {
        // The process's cycles were read a moment after the end, and only what a thread is sure to have used in that moment
        // comes off them: what it has over the most that it can have had at the end, less all that it can have used from the
        // look at the process to the look at the thread (none, for the profiler's own: they were read before the process). More
        // would take away time of the window that no list had, and with it the word that it is missing.
        ulong after = 0, most = Cycles(_closed - _to), late = Cycles(_closing);
        foreach (var thread in _threads.Values)
        {
            var known = thread.End.GetValueOrDefault() + (thread.Own ? 0 : late);
            if (thread.AtClose is { } then && then > known) after += Math.Min(then - known, most);
        }
        _processCycles -= Math.Min(_processCycles, after);

        // The threads were read after the process. If that took long, a thread that waited all the time can have worked only
        // since, and nothing tells that from work in the window. So time that no sample confirms, and that can be from then,
        // is not said to be the thread's. What of it was in the window is in the total, and is given without a thread.
        if (Stopwatch.GetElapsedTime(0, _closing) < HeldUp) return;
        foreach (var thread in _threads.Values)
            if (!thread.Own && thread.Total > thread.Sampled) thread.End -= Math.Min(thread.Total - thread.Sampled, late);
    }

    private static readonly TimeSpan HeldUp = TimeSpan.FromMilliseconds(1);

    // The most cycles that a thread can use in that time.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static ulong Cycles(long ticks) => ticks <= 0 ? 0 : (ulong)(Stopwatch.GetElapsedTime(0, ticks).TotalNanoseconds / s_nanosPerCycle.Value);

    // Once the samples of the thread have their values.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Count(ThreadState thread)
    {
        if (!thread.Counted) return;
        thread.Counted = false;
        _counted += thread.Total;
        if (thread.Own) return;
        _total += thread.Total;
        _without += thread.Total - Math.Min(thread.Total, thread.Sampled);
        // The slot is still the thread's: the loop has let go of it, or has ended.
        if ((thread.WokenEnd ?? Woken(thread)) - thread.WokenBefore is var woken and >= 20 && woken * 20 > woken + (ulong)thread.Looks) _atTicks += thread.Total;
        if (thread.Name is { } name) _set.NameThread(thread.Tid, name);
        if (thread.Total > thread.Sampled && Nanos(thread.Total - thread.Sampled) is var rest and > 0)
            _set.AddMeasured(thread.Tid, [SampleSet.WithoutSampleFrame], 1, rest);
    }

    /// <summary>The threads of this process, from a snapshot of it alone: Process.Threads walks every process of the machine.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool ThreadIds(HashSet<int> ids)
    {
        if (FailingLists > 0) { FailingLists--; return false; }
        if (PssCaptureSnapshot(_process, PssCaptureThreads, 0, out var snapshot) != 0) return false;
        try
        {
            if (PssWalkMarkerCreate(0, out var marker) != 0) return false;
            var entry = stackalloc byte[PssThreadEntrySize];
            // A thread that has ended stays in the list for as long as anyone holds a handle of it, as this sampler does:
            // it must not count as there, or its handle would be held to the end of the recording.
            int result;
            while ((result = PssWalkSnapshot(snapshot, PssWalkThreads, marker, entry, PssThreadEntrySize)) == 0)
                if ((*(uint*)(entry + PssThreadEntryFlags) & PssThreadTerminated) == 0) ids.Add(*(int*)(entry + PssThreadEntryThreadId));
            PssWalkMarkerFree(marker);
            // Anything but the end of the list: the threads that were not reached would be taken for ended ones.
            return result == ErrorNoMoreItems && ids.Count > 0;
        }
        finally { PssFreeSnapshot(GetCurrentProcess(), snapshot); }
    }

    // What a cycle is in nanoseconds: the counter runs at one rate on every core, so one measurement serves the process.
    // The most cycles per nanosecond of several short spins is the spin that nothing interrupted.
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SampleSet Stop()
    {
        if (_done) return _set;
        EndThreads();
        if (_readerError is not null) throw new InvalidOperationException($"the sampler's reader failed: {_readerError.GetType().Name}: {_readerError.Message}", _readerError);
        _onList?.Invoke();
        lock (_gate)
        {
            Drain();
            foreach (var thread in _threads.Values.Concat(_retiring)) Share(thread);
            foreach (var thread in _threads.Values) Finish(thread);
            if (_to != long.MaxValue) Settle();
            Statistics = *_native;
            if (_to == long.MaxValue) _atClose = Counters();
            InWindow = (_atClose.Ticks - _atOpen.Ticks, _atClose.Lost - _atOpen.Lost);
            foreach (var thread in _threads.Values.Concat(_retiring)) Count(thread);
            ulong total = _total, without = _without + _missed, listed = _counted;
            // Threads that started and ended from one list to the next are in the time of the process alone.
            if (_to != long.MaxValue && _processCycles > listed && _processCycles - listed is var unseen && Nanos(unseen) > 1_000_000)
            {
                total += unseen;
                without += unseen;
                _set.AddMeasured(0, [SampleSet.WithoutSampleFrame], 1, Nanos(unseen));
            }
            AddNotes(total, without);
        }
        if (_loopResult != 0) throw new ProfilerUnavailableException($"the sampler ended with Windows error {_loopResult}.");
        return _set;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Also after a start that failed, at whatever point: nothing of it may stay.
        if (_native != null)
        {
            if (!_done) EndThreads();
            if (_native->Ring != null) VirtualFree(_native->Ring, 0, MemRelease);
            NativeMemory.Free(_native->Slots);
            NativeMemory.Free(_native);
            _native = null;
        }
        _own.Dispose();
        foreach (var thread in _threads.Values) CloseHandle(thread.Handle);
        foreach (var thread in _retiring.Concat(_ended)) CloseHandle(thread.Handle);
        _ended.Clear();
        _threads.Clear();
        _retiring.Clear();
        if (_process != 0) CloseHandle(_process);
        if (_timer != 0) CloseHandle(_timer);
        _stop.Dispose();
        _watchStop.Dispose();
        _data.Dispose();
    }
}
