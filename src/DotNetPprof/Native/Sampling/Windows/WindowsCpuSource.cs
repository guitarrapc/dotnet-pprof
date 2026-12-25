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
internal sealed unsafe class WindowsCpuSource : ISampleSource
{
    private const int MaxThreads = 8192;
    private const int RingBytes = 16 << 20;
    // Only for SamplerStress, while it is looked into what of the sampler changes how the runtime behaves; 0 otherwise.
    // 1: no thread is stopped (TestLockLoader never gives the lock), 2: no thread is opened, 4: the threads are listed
    // once only, 8: the sampler's threads have the usual priority, 16: the stacks of the samples are not walked,
    // 32: the tables of functions of the modules are copied once for the process, not for every recording,
    // 64: no memory of generated code is read (a walk ends at its first frame in generated code),
    // 128: the stacks are walked and what the walk found is thrown away.
    internal static int TestWithout;
    internal static nint TestLockLoader;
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
        public ulong Baseline;      // when the window opened, or 0 for a thread that started in it
        public ulong Last;          // at its last sample in the window
        public ulong? End;          // when the window closed, or the thread ended
        public ulong Sampled;       // those that samples in the window have
        public ulong Total => End.GetValueOrDefault() is var end && end > Baseline ? end - Baseline : 0;
        public string? Name;
        public long Looks;          // samples taken of it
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
    private readonly ManualResetEvent _stop = new(false);
    private readonly AutoResetEvent _data = new(false);
    private readonly Lock _gate = new();
    private readonly HashSet<int> _own = [];
    private NativeSampler* _native;
    private nint _process;
    private Thread? _loop, _watch, _reader;
    private volatile bool _done;
    private uint _loopResult;
    private long _from = long.MaxValue, _to = long.MaxValue; // under _gate
    private ulong _processCycles; // of the process: when the window opened, then those in the window
    private int _unlisted;
    private readonly Action? _onList;

    /// <summary>Statistics for tests and measurements.</summary>
    internal NativeSampler Statistics { get; private set; }
    internal long Incomplete { get; private set; }
    internal long Walked { get; private set; }
    internal delegate void IncompleteStack(ReadOnlySpan<ulong> frames, NativeRecord* record);
    internal IncompleteStack? IncompleteHook;
    internal delegate void RecordTaken(NativeRecord* record);
    internal RecordTaken? RecordHook;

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
        _ = s_nanosPerCycle.Value;
        _process = OpenProcess(ProcessQueryInformation | ProcessVmRead, 0, (uint)Environment.ProcessId);
        _native = (NativeSampler*)NativeMemory.AllocZeroed((nuint)sizeof(NativeSampler));
        _native->Slots = (NativeSlot*)NativeMemory.AllocZeroed(MaxThreads, (nuint)sizeof(NativeSlot));
        _native->Ring = (byte*)VirtualAlloc(null, RingBytes, MemReserve | MemCommit, PageReadWrite);
        if (_native->Ring == null) { Dispose(); throw new ProfilerUnavailableException("no memory for the sampler's buffer."); }
        _native->RingSize = RingBytes;
        _native->MaxStack = MaxStackBytes;
        _native->Processors = s_processors;
        _native->CyclesPerMillisecond = Math.Max(1, (long)(1e6 / s_nanosPerCycle.Value));
        _native->LockLoader = (TestWithout & 1) != 0 ? TestLockLoader : lockLoader;
        _native->UnlockLoader = unlockLoader;
        _native->Period = _periodNanos / 100;
        _native->Stop = _stop.SafeWaitHandle.DangerousGetHandle();
        _native->Data = _data.SafeWaitHandle.DangerousGetHandle();

        using var ready = new CountdownEvent(3);
        _watch = Run("dotnet-pprof watch", ready, () => dpp_sampler_watch(_native, WatchMilliseconds));
        _reader = Run("dotnet-pprof reader", ready, Read);
        _loop = Run("dotnet-pprof sampler", ready, () => _loopResult = dpp_sampler_run(_native));
        ready.Wait();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Thread Run(string name, CountdownEvent ready, Action body)
    {
        var thread = new Thread(() =>
        {
            var id = ProfilerThreads.AddCurrent();
            lock (_gate) _own.Add((int)GetCurrentThreadId());
            ready.Signal();
            try { body(); }
            finally { ProfilerThreads.Remove(id); }
        }) { IsBackground = true, Name = name, Priority = (TestWithout & 8) != 0 ? ThreadPriority.Normal : ThreadPriority.Highest };
        thread.UnsafeStart();
        return thread;
    }

    public string CpuComment =>
        "dotnet-pprof: on-CPU, sampled by the OS (Windows): at random moments the threads that are on a CPU are stopped for some microseconds; " +
        "CPU time of each thread from its cycle counter, user and kernel mode; stacks by unwind tables; " +
        "a function that runs for less than about 1 ms at a time right after a Sleep or a timer is approximate (every look is right after an interrupt of the clock, which also wakes such threads); " +
        $"the threads were looked at {Statistics.Ticks} times: a function that ran at only a few of those moments can be far off by chance";

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void OpenWindow(long start)
    {
        lock (_gate)
        {
            QueryProcessCycleTime(GetCurrentProcess(), out _processCycles);
            List(baseline: true);
            _from = start;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void CloseWindow(long end)
    {
        lock (_gate)
        {
            _to = end;
            foreach (var thread in _threads.Values) thread.End = Cycles(thread);
            QueryProcessCycleTime(GetCurrentProcess(), out var cycles);
            _processCycles = cycles - _processCycles;
        }
    }

    /// <summary>For tests: the threads whose handles are held now (listed, and ended with a slot not yet given back).</summary>
    internal (int Listed, int Retiring) Held { get { lock (_gate) return (_threads.Count, _retiring.Count); } }

    private static ulong Cycles(ThreadState thread) => QueryThreadCycleTime(thread.Handle, out var cycles) != 0 ? cycles : thread.Last;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Read()
    {
        // The other two are the profiler's own as well: they are known once they run.
        while (true) { lock (_gate) if (_own.Count >= 3) break; Thread.Sleep(1); }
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
                List(baseline: false);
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
        if (record->Time < _from || record->Time > _to || _own.Contains((int)record->Tid)) return;
        // The CPU time since the sample before, or since the window opened. A thread that ended may be listed as such already.
        if (!_threads.TryGetValue((int)record->Tid, out var thread) && (thread = _retiring.Find(t => t.Tid == (int)record->Tid)) is null) return;
        var since = Math.Max(thread.Last, thread.Baseline);
        if (record->Cycles <= since) return; // from before the window
        var cycles = record->Cycles - since;
        thread.Last = record->Cycles;
        thread.Sampled += cycles;
        thread.Looks++;
        RecordHook?.Invoke(record);
        var sp = record->Registers[4];
        var complete = true;
        var count = (TestWithout & 16) != 0 ? 0 : _unwinder.Walk(record->Registers, (byte*)(record + 1), (int)record->StackBytes, _frames.AsSpan(0, MaxFrames - 1), out complete);
        if ((TestWithout & 128) != 0) { count = 0; complete = true; }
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
        _set.Records++;
        thread.Frames.AddRange(_frames.AsSpan(0, count));
        thread.Samples.Add((count, record->Interval));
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
            _set.Add(thread.Tid, frames[..count], (long)(Nanos(thread.Cycles) * (interval / intervals)));
            frames = frames[count..];
        }
        thread.Frames.Clear();
        thread.Samples.Clear();
        thread.Cycles = 0;
    }

    private static long Nanos(ulong cycles) => (long)(cycles * s_nanosPerCycle.Value);

    // Under _gate: takes the threads that are new, and gives back the slots of those that ended.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void List(bool baseline)
    {
        if ((TestWithout & 4) != 0 && !baseline) return;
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
        if (!ThreadIds(_listed) || (TestWithout & 2) != 0) return;
        // The runtime's session reader and the like: the profiler's own work is not the app's. (An id is used again once
        // its thread has ended.)
        var own = ProfilerThreads.Ids;
        _own.RemoveWhere(id => !_listed.Contains(id) && !own.Contains(id));
        _own.UnionWith(own);
        foreach (var tid in _listed)
        {
            if (_threads.ContainsKey(tid)) continue;
            var handle = OpenThread(ThreadSuspendResume | ThreadGetContext | ThreadQueryLimitedInformation, 0, (uint)tid);
            if (handle == 0) continue; // ended meanwhile
            var thread = new ThreadState { Tid = tid, Handle = handle, Name = NameOf(handle), Own = _own.Contains(tid) };
            _threads[tid] = thread;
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
            if (baseline) thread.Baseline = Cycles(thread);
            if (!thread.Own && _own.Contains(tid))
            {
                // It said only after it was listed that it is the profiler's. No sample of it is taken (see Take) any more.
                thread.Own = true;
                if (thread.Slot >= 0) Volatile.Write(ref _native->Slots[thread.Slot].State, NativeSlot.Retire);
            }
            if (_listed.Contains(tid)) continue;
            _threads.Remove(tid);
            Finish(thread);
            if (thread.Slot < 0) { Count(thread); CloseHandle(thread.Handle); continue; }
            Volatile.Write(ref _native->Slots[thread.Slot].State, NativeSlot.Retire);
            _retiring.Add(thread);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AddNotes(ulong total, ulong without)
    {
        if (_set.Truncated > 0)
            _set.Note(QualityIssueKind.StacksTruncated,
                $"{_set.Truncated} of {_set.Samples} stacks have the root [truncated]: they are deeper than {MaxStackBytes >> 10} KB, or a caller could not be told from the code " +
                "(it was freed meanwhile, or generated without unwind information). Their outer callers are missing", degrades: false);
        // A sample that found no room leaves its CPU time to the next one of its thread: the total is right, the shares less so.
        var lost = Statistics.Lost;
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
        if (without > total / 10 && Nanos(without) > 10_000_000)
            _set.Note(QualityIssueKind.ThreadsNotSampled,
                $"{100.0 * without / total:0} % of the CPU time has no sample (threads that end within some milliseconds, or a very short recording): it is in the frame [cpu time without a sample]", degrades: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Finish(ThreadState thread)
    {
        thread.End ??= Cycles(thread);
        thread.Name = NameOf(thread.Handle) ?? thread.Name;
        thread.Counted = _from != long.MaxValue;
    }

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
        if (thread.Slot >= 0 && _native->Slots[thread.Slot].Woken is var woken and >= 20 && woken * 20 > woken + (ulong)thread.Looks) _atTicks += thread.Total;
        if (thread.Name is { } name) _set.NameThread(thread.Tid, name);
        if (thread.Total > thread.Sampled && Nanos(thread.Total - thread.Sampled) is var rest and > 0)
            _set.AddMeasured(thread.Tid, [SampleSet.WithoutSampleFrame], 1, rest);
    }

    /// <summary>The threads of this process, from a snapshot of it alone: Process.Threads walks every process of the machine.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool ThreadIds(HashSet<int> ids)
    {
        if (PssCaptureSnapshot(_process, PssCaptureThreads, 0, out var snapshot) != 0) return false;
        try
        {
            if (PssWalkMarkerCreate(0, out var marker) != 0) return false;
            var entry = stackalloc byte[PssThreadEntrySize];
            // A thread that has ended stays in the list for as long as anyone holds a handle of it, as this sampler does:
            // it must not count as there, or its handle would be held to the end of the recording.
            while (PssWalkSnapshot(snapshot, PssWalkThreads, marker, entry, PssThreadEntrySize) == 0)
                if ((*(uint*)(entry + PssThreadEntryFlags) & PssThreadTerminated) == 0) ids.Add(*(int*)(entry + PssThreadEntryThreadId));
            PssWalkMarkerFree(marker);
            return ids.Count > 0;
        }
        finally { PssFreeSnapshot(GetCurrentProcess(), snapshot); }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string? NameOf(nint handle)
    {
        if (GetThreadDescription(handle, out var text) < 0 || text is null) return null;
        try { return new string(text) is { Length: > 0 } name ? name : null; }
        finally { LocalFree((nint)text); }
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
        _stop.Set();
        _loop!.Join();
        _watch!.Join();
        _done = true;
        _data.Set();
        _reader!.Join();
        _onList?.Invoke();
        lock (_gate)
        {
            Drain();
            foreach (var thread in _threads.Values.Concat(_retiring)) Share(thread);
            foreach (var thread in _threads.Values) Finish(thread);
            Statistics = *_native;
            foreach (var thread in _threads.Values.Concat(_retiring)) Count(thread);
            ulong total = _total, without = _without, listed = _counted;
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
        if (_native == null) return;
        if (_loop is not null && !_done)
        {
            _stop.Set();
            _loop.Join();
            _watch?.Join();
            _done = true;
            _data.Set();
            _reader?.Join();
        }
        foreach (var thread in _threads.Values) CloseHandle(thread.Handle);
        foreach (var thread in _retiring) CloseHandle(thread.Handle);
        _threads.Clear();
        _retiring.Clear();
        if (_native->Ring != null) VirtualFree(_native->Ring, 0, MemRelease);
        NativeMemory.Free(_native->Slots);
        NativeMemory.Free(_native);
        _native = null;
        if (_process != 0) CloseHandle(_process);
        _stop.Dispose();
        _data.Dispose();
    }
}
