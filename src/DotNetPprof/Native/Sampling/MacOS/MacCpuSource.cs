using System.Diagnostics;
using System.Globalization;
using System.Text;
using DotNetPprof.Native.Symbols;
using static DotNetPprof.Native.Sampling.MacOS.MacInterop;

namespace DotNetPprof.Native.Sampling.MacOS;

/// <summary>
/// Samples the threads of this process on macOS, without administrator rights: about every millisecond, each thread that
/// is on a CPU at that moment is suspended for some microseconds, its registers are read and its frame pointers followed,
/// and it runs on.
/// </summary>
/// <remarks>
/// The loop is native code (native/dotnet_pprof_sampler.c says why, and what it may do while a thread is suspended). The
/// reader thread here takes its records, and says what CPU time each stack has: <see cref="Take"/>.
/// </remarks>
internal sealed unsafe class MacCpuSource : ISampleSource
{
    private static readonly TimeSpan DrainInterval = TimeSpan.FromMilliseconds(10);
    private const int BufferWords = 1 << 15;

    // The flags of a record (native/dotnet_pprof_sampler.c).
    internal const uint Running = 1, CallersMissing = 2, Link = 4, Name = 8, Ended = 16, Stack = 32;
    private const int HeaderWords = 4;

    /// <summary>So many samples share their CPU time: enough for any work between two waits that has few, and still local in work that goes on.</summary>
    internal const int GroupSamples = 16;
    // Looked at less often than this, a wait of some milliseconds can pass unseen: then the loop cannot tell a thread that
    // its own timer woke (always at the start of its work) from one that it met by chance.
    private const ulong SeldomNanos = 3_000_000;
    // Two samples with less CPU time between them are one: the thread was ready to run, and waited for a core there.
    internal const long SameNanos = 20_000;

    private sealed class ThreadState
    {
        public ulong? Cpu;            // at its last record in the window
        public long First = long.MaxValue; // the time of its first record
        public List<(uint Flags, long Time, ulong Cpu, ulong[] Data)>? Held; // records in the window of a thread that may have begun before it
        public ulong[] Stacks = [];   // of the samples that share Time, one after another
        public readonly int[] Ends = new int[GroupSamples];
        public readonly int[] Epochs = new int[GroupSamples];
        public int Count;             // of them
        public long Time;             // CPU time in the window that no sample has yet
        public bool Any;            // the profile has something of this thread
        public string? Name;
    }

    private readonly long _periodNanos;

    /// <summary>The methods that take memory of earlier ones.</summary>
    public JitCodeHistory? JitCode
    {
        get => _jitCode;
        init
        {
            _jitCode = value;
            if (value is not null && OsrCallers.Supported) _osrCallers = new OsrCallers(value);
        }
    }
    private readonly JitCodeHistory? _jitCode;
    private readonly OsrCallers? _osrCallers;
    private ulong[] _withCallers = [];

    private readonly SampleSet _set;
    private readonly Action? _onDrain;
    private readonly Dictionary<ulong, ThreadState> _threads = [];
    // The CPU time of each thread as the window opened, and the newest thread of then (see Take). Written before _from.
    private Dictionary<ulong, ulong> _atOpen = [];
    private ulong _newestAtOpen;
    private long _listedAt; // that list was complete then: a moment after _from, or later if the thread that opened the window lost its core
    // While the window opens the reader waits: a record of the window would be one from before it as long as _from is not set.
    private bool _opening;
    private readonly ManualResetEventSlim _opened = new(false, spinCount: 0);
    private ulong[] _pairs = new ulong[2 * 256];
    private readonly ProfilerThreadWatch _ownThreads = ProfilerThreads.Watch();
    private readonly HashSet<int> _profiler = []; // the profiler's threads, also the ones that have ended: their last records come later
    private int _profilerSeen;
    private readonly ulong[] _buffer = new ulong[BufferWords];
    // No spinning before the wait: the reader waits here again and again, and nothing is in a hurry.
    private readonly ManualResetEventSlim _done = new(false, spinCount: 0);
    private nint _native;
    private Thread? _reader;
    private long _from = long.MaxValue, _to = long.MaxValue;
    private long _processCpu, _samplerCpu;
    private ulong _lostBefore;
    private ulong? _lostAtEnd; // the loop counts from its start: the records are those of the window
    private long _seen, _without; // CPU time in the window: of the threads that were seen, and the part of it without a sample
    private long _own;    // CPU time in the window of the profiler's managed threads
    private long _unseen; // CPU time in the window of threads that ended before they were seen
    private bool _stopped;

    /// <summary>For the tests of <see cref="Take"/>: a window without a sampler, and what it has so far.</summary>
    internal SampleSet Window(long from, long to, ulong newest = 0, long? listedAt = null, params (ulong Tid, ulong Cpu)[] atOpen)
    {
        _listedAt = listedAt ?? from;
        (_atOpen, _newestAtOpen) = (atOpen.ToDictionary(t => t.Tid, t => t.Cpu), newest);
        (_from, _to) = (from, to);
        return _set;
    }

    /// <summary>For tests: the loop looks at the threads for the first time so long after the start.</summary>
    internal uint FirstLookDelayNanos;
    /// <summary>For tests: every record as it is taken (flags, thread, time, CPU time).</summary>
    internal Action<uint, ulong, long, ulong>? RecordHook;

    /// <summary>For tests: called as the window opens, when the list of the threads is there.</summary>
    internal Action? ListedHook;
    /// <summary>For tests: the window is open.</summary>
    internal bool Opened => _opened.IsSet;

    /// <summary>Statistics for the comment, tests and measurements.</summary>
    internal SamplerStatistics Statistics { get; private set; }

    /// <param name="periodNanos">The time between two looks at the threads, on average.</param>
    /// <param name="onDrain">Called about every 100 ms while sampling (the memory map, for the symbols).</param>
    public MacCpuSource(long periodNanos, Action? onDrain = null)
    {
        _periodNanos = periodNanos;
        _onDrain = onDrain;
        _set = new SampleSet { PeriodNanos = periodNanos };
    }

    public void Start()
    {
        try
        {
            if (dpp_sampler_size() != sizeof(SamplerStatistics)) throw new ProfilerUnavailableException($"lib{SamplerLibrary}.dylib is of another version of DotNetPprof.");
            ListThreads(); // not needed yet: it is compiled and bound now, and not as the window opens
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new ProfilerUnavailableException($"the OS CPU sampler needs lib{SamplerLibrary}.dylib next to the app, and it could not be loaded: {e.Message}", e);
        }
        _native = FirstLookDelayNanos == 0 ? dpp_sampler_start((uint)_periodNanos) : dpp_sampler_start_delayed((uint)_periodNanos, FirstLookDelayNanos);
        if (_native == 0) throw new ProfilerUnavailableException("the OS CPU sampler could not start: no memory or no thread for it.");
        using var ready = new ManualResetEventSlim();
        var reader = new Thread(() =>
        {
            var thread = ProfilerThreads.AddCurrent();
            ready.Set();
            try { Read(); }
            finally
            {
                ProfilerThreads.Remove(thread);
                _ownThreads.Dispose();
            }
        }) { IsBackground = true, Name = "dotnet-pprof reader", Priority = ThreadPriority.Highest };
        reader.UnsafeStart();
        _reader = reader;
        ready.Wait();
    }

    public string CpuComment
    {
        get
        {
            var s = Statistics;
            var every = s.Ticks == 0 ? 0 : s.ElapsedNanos / 1e6 / s.Ticks;
            var held = s.Samples + s.Skipped == 0 ? 0 : s.HeldTotalNanos / 1e3 / (s.Samples + s.Skipped);
            return string.Create(CultureInfo.InvariantCulture,
                $"dotnet-pprof: on-CPU, sampled by the OS (macOS): the threads that are on a CPU were looked at every {every:0.0} ms on average " +
                $"(1 ms, more with many threads) and stopped for {held:0} microseconds on average, {s.HeldMaxNanos / 1e3:0} at most" +
                $"{(s.Rescued == 0 ? "" : $" ({s.Rescued} resumed by the watching thread, as the loop itself stood still)")}; ") +
                "CPU time of each thread from the kernel, user and kernel mode; stacks by frame pointers";
        }
    }

    // A record's time is the clock of Stopwatch: mach_absolute_time in nanoseconds.
    public long OpenWindow(long start)
    {
        // The window begins only now, as the counters are read now. The threads come last: what they use between the two
        // reads is in the total and no thread has it, so nothing is hidden and no thread has too much.
        Volatile.Write(ref _opening, true);
        Interlocked.MemoryBarrier(); // before the time is taken, see Drain
        try
        {
            start = Stopwatch.GetTimestamp();
            _processCpu = ProcessCpuNanos();
            _samplerCpu = (long)dpp_sampler_cpu(_native);
            _lostBefore = dpp_sampler_lost(_native);
            ListThreads();
            ListedHook?.Invoke();
            _listedAt = Stopwatch.GetTimestamp();
            Volatile.Write(ref _from, start);
        }
        finally { _opened.Set(); }
        return start;
    }

    /// <summary>
    /// The CPU time of every thread now. The loop cannot say what a thread used before the window: it may list the threads for
    /// the first time only after the window opened (it has just been started, and a busy machine lets it wait), a list of it
    /// can fail, and a thread that began between its last list and the window is new to it only in the window.
    /// </summary>
    private void ListThreads()
    {
        uint count = 0;
        // Again where there are more than there is room for, or no list (the kernel was short of memory).
        for (var attempt = 0; attempt < 5; attempt++)
        {
            fixed (ulong* pairs = _pairs) count = dpp_sampler_threads(pairs, (uint)_pairs.Length / 2);
            if (count > 0 && count <= _pairs.Length / 2) break;
            if (count > 0) _pairs = new ulong[2 * (count + count / 4)];
            count = 0;
        }
        var threads = new Dictionary<ulong, ulong>((int)count);
        ulong newest = 0;
        for (var i = 0; i < count; i++)
        {
            newest = Math.Max(newest, _pairs[2 * i]);
            if (_pairs[2 * i + 1] != ulong.MaxValue) threads[_pairs[2 * i]] = _pairs[2 * i + 1];
        }
        (_atOpen, _newestAtOpen) = (threads, count == 0 ? ulong.MaxValue : newest);
    }

    public long CloseWindow(long end)
    {
        Volatile.Write(ref _to, end); // first: the reader takes nothing from after it
        _processCpu = ProcessCpuNanos() - _processCpu;
        _samplerCpu = (long)dpp_sampler_cpu(_native) - _samplerCpu;
        _lostAtEnd = dpp_sampler_lost(_native);
        return end;
    }

    private void Read()
    {
        long snapshot = 0;
        while (!_done.Wait(DrainInterval))
        {
            Drain();
            if (_onDrain is null || Stopwatch.GetElapsedTime(snapshot).TotalMilliseconds < 100) continue;
            snapshot = Stopwatch.GetTimestamp();
            _onDrain();
        }
    }

    private void Drain()
    {
        var own = _ownThreads.Threads;
        for (var i = _profilerSeen; i < own.Count; i++) _profiler.Add(own[i].Id); // the list only grows
        _profilerSeen = own.Count;
        while (true)
        {
            uint bytes;
            fixed (ulong* p = _buffer) bytes = dpp_sampler_read(_native, p, (uint)_buffer.Length * sizeof(ulong));
            if (bytes == 0) return;
            // Not opening yet: these records are older than the window.
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _opening)) _opened.Wait();
            // After the records were taken: every reuse of code memory older than a sample is known then.
            JitCode?.Update();
            for (var rest = _buffer.AsSpan(0, (int)(bytes / sizeof(ulong))); rest.Length > 0;)
            {
                var words = (int)((uint)rest[0] / sizeof(ulong));
                var flags = (uint)(rest[0] >> 32);
                Take(flags, rest[1], (long)rest[2], rest[3], WithOsrCallers(flags, rest[HeaderWords..words]));
                rest = rest[words..];
            }
        }
    }

    // In place of the part of the stack that comes with an x64 sample, the callers that the walk stepped over.
    private ReadOnlySpan<ulong> WithOsrCallers(uint flags, ReadOnlySpan<ulong> data)
    {
        if ((flags & Stack) == 0) return data;
        var (from, framePointer, words) = (data[^3], data[^2], (int)data[^1]);
        var n = data.Length - 3 - words;
        if (_osrCallers is null) return data[..n];
        if (_withCallers.Length < n + SampleSet.MaxOsrCallerFrame) _withCallers = new ulong[2 * (n + SampleSet.MaxOsrCallerFrame)];
        data[..n].CopyTo(_withCallers);
        return _withCallers.AsSpan(0, _osrCallers.Append(_withCallers, n, framePointer, from, data.Slice(n, words)));
    }

    /// <summary>
    /// The samples between two waits of a thread share the CPU time it used there equally. They come at random times, so
    /// each part of that work has the same chance of a sample, and each sample stands for the same time. (The time between
    /// two samples by half to each, and the time next to a wait to the sample beside it, gave the middle of work of some
    /// milliseconds up to 1.15 times its CPU time, and its ends 0.9.) Work that goes on is shared in groups of
    /// <see cref="GroupSamples"/>, where the time between two groups belongs to both by half. Work between two waits that
    /// has no sample counts for the thread's next samples.
    /// </summary>
    internal void Take(uint flags, ulong tid, long time, ulong cpu, ReadOnlySpan<ulong> data)
    {
        RecordHook?.Invoke(flags, tid, time, cpu);
        ref var state = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_threads, tid, out _);
        var thread = state ??= new ThreadState();
        if ((flags & Name) != 0)
        {
            thread.Name = NameOf(data);
            return;
        }
        var id = unchecked((int)tid); // the low half, as in the runtime's events
        if ((flags & Ended) != 0)
        {
            // It has the CPU time of the thread's record before, so nothing new. That record can be from before the window.
            Finish(tid, thread);
            return;
        }
        thread.First = Math.Min(thread.First, time);
        var inside = time >= Volatile.Read(ref _from) && time <= Volatile.Read(ref _to);
        if (thread.Cpu is null && (inside || thread.Held is not null) && !_atOpen.ContainsKey(tid))
        {
            // Not in the list of the opening. It can have begun in the window only where nothing was seen of it before. (The
            // kernel counts the ids up and gives none twice. An id that is not above those of the list is of a thread
            // whose time could not be read, or there is no list.)
            var canBeNew = thread.First >= _from && tid > _newestAtOpen;
            if (canBeNew && AliveAt(flags, time, data) < _listedAt)
            {
                // It can also have begun before the window and ended before the list: the thread that opens the window can
                // lose its core between the two. A later record can tell.
                if (inside) (thread.Held ??= []).Add((flags, time, cpu, data.ToArray()));
                return;
            }
            // It was there after the list. If nothing else is against it, it began after the list, and all its time is of the window.
            Release(thread, tid, began: canBeNew);
        }
        if (inside) Count(thread, tid, flags, time, cpu, data);
        else Share(thread, id);
    }

    // The thread of a record was there at this time or later: a sample is of a thread that stood still then.
    private static long AliveAt(uint flags, long time, ReadOnlySpan<ulong> data) =>
        (flags & Running) != 0 || data.Length == 0 ? time : (long)data[0];

    // Now it is known whether the thread began in the window, or nothing will tell any more: its records count as all others do.
    private void Release(ThreadState thread, ulong tid, bool began)
    {
        if (began) thread.Cpu = 0;
        if (thread.Held is not { } held) return;
        thread.Held = null;
        foreach (var (flags, time, cpu, data) in held) Count(thread, tid, flags, time, cpu, data);
    }

    // A record in the window.
    private void Count(ThreadState thread, ulong tid, uint flags, long time, ulong cpu, ReadOnlySpan<ulong> data)
    {
        var id = unchecked((int)tid);
        if (thread.Cpu is null)
        {
            if (_atOpen.TryGetValue(tid, out var atOpen)) thread.Cpu = atOpen;
            // Nobody knows what it had used when the window opened. What it has at its first record that is surely of the window is
            // not counted for it: that is in the total, and has no sample.
            else if (AliveAt(flags, time, data) < _from) return;
            else thread.Cpu = cpu;
        }
        // A sample from before the thread's time was read for the list: that time does not count, so its stack gets none of the later one.
        if ((flags & Running) != 0 && time < _listedAt && _atOpen.TryGetValue(tid, out var listed) && cpu < listed) return;
        // Less than before: the loop looked just before the window's own look.
        var now = Math.Max(thread.Cpu.Value, cpu);
        var delta = (long)(now - thread.Cpu.Value);
        thread.Cpu = now;
        if (_profiler.Contains(id))
        {
            _own += delta;
            return;
        }
        _seen += delta;
        if ((flags & Running) == 0)
        {
            thread.Time += delta;
            Share(thread, id);
        }
        else Add(thread, id, flags, time, delta, data);
    }

    private void Add(ThreadState thread, int id, uint flags, long time, long delta, ReadOnlySpan<ulong> data)
    {
        _set.Records++;
        if (thread.Count > 0 && delta < SameNanos)
        {
            thread.Time += delta;
            return;
        }
        if (thread.Count == GroupSamples)
        {
            thread.Time += delta / 2;
            delta -= delta / 2;
            Share(thread, id);
        }
        thread.Time += delta;
        var from = thread.Count == 0 ? 0 : thread.Ends[thread.Count - 1];
        var length = data.Length;
        if (thread.Stacks.Length < from + length + 1) Array.Resize(ref thread.Stacks, 2 * (from + length + 1));
        var stack = thread.Stacks.AsSpan(from);
        if ((flags & CallersMissing) == 0) data.CopyTo(stack);
        else
        {
            // Before the words that are no frames: the link register, or the callers of OSR methods.
            var frames = (flags & Link) != 0 ? length - 1 : length;
            while (frames > 0 && SampleSet.IsOsrCaller(data[frames - 1], out _, out _)) frames--;
            data[..frames].CopyTo(stack);
            stack[frames] = SampleSet.TruncatedFrame;
            data[frames..].CopyTo(stack[(frames + 1)..]);
            length++;
        }
        if ((flags & Link) != 0) stack[length - 1] |= SampleSet.LinkRegisterTag;
        thread.Epochs[thread.Count] = JitCode?.EpochOf(time, stack[..length]) ?? 0;
        thread.Ends[thread.Count++] = from + length;
    }

    // Without a sample the time stays for the next ones.
    private void Share(ThreadState thread, int id)
    {
        if (thread.Count == 0) return;
        for (int i = 0, from = 0; i < thread.Count; from = thread.Ends[i++])
        {
            var share = thread.Time / (thread.Count - i);
            _set.Add(id, thread.Stacks.AsSpan(from, thread.Ends[i] - from), share, thread.Epochs[i]);
            thread.Time -= share;
        }
        thread.Count = 0;
        thread.Any = true;
    }

    private void Finish(ulong tid, ThreadState thread)
    {
        _threads.Remove(tid);
        var id = unchecked((int)tid);
        Release(thread, tid, began: false); // nothing said so
        Share(thread, id);
        if (thread.Time > 0)
        {
            _set.AddMeasured(id, [SampleSet.WithoutSampleFrame], 1, thread.Time);
            _without += thread.Time;
            thread.Any = true;
        }
        if (thread.Any && thread.Name is { } name) _set.NameThread(id, name);
    }

    private static string? NameOf(ReadOnlySpan<ulong> words)
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words);
        var end = bytes.IndexOf((byte)0);
        return end == 0 ? null : Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    private void AddNotes()
    {
        if (_set.Truncated > 0)
            _set.Note(QualityIssueKind.StacksTruncated,
                $"{_set.Truncated} of {_set.Samples} stacks have the root [truncated]: they are deeper than 1000 frames, or a function on them keeps no frame pointer. " +
                "Their outer callers are missing", degrades: false);
        // A sample that found no room leaves its CPU time to the next one of its thread: the total is right, the shares less so.
        _set.Lost = (long)((_lostAtEnd ?? Statistics.Lost) - _lostBefore);
        if (_set.LossRatio > 0)
            _set.Note(QualityIssueKind.RecordsLost,
                $"{_set.Lost} records ({_set.LossRatio:P2}) found no room, because the reader could not keep up: their CPU time is with the next sample of the thread", degrades: _set.LossRatio > 0.01);
        if (Statistics.Ticks > 0 && Statistics.ElapsedNanos / Statistics.Ticks is var every && every > SeldomNanos)
            _set.Note(QualityIssueKind.Throttled,
                $"the threads were looked at only every {(every / 1e6).ToString("0.0", CultureInfo.InvariantCulture)} ms on average, to keep the sampler at 1/20 of a core (many threads, or a slow virtual machine): " +
                "the share of a function is APPROXIMATE, above all right after a wait and where it has few samples. The total and the time of each thread are right", degrades: true);
        var total = _seen + _unseen;
        if (_without > total / 10 && _without > 10_000_000)
            _set.Note(QualityIssueKind.ThreadsNotSampled,
                $"{100.0 * _without / total:0} % of the CPU time has no sample (threads that end within some milliseconds, that wake up only for some microseconds at a time, or a very short recording): " +
                "it is in the frame [cpu time without a sample]", degrades: true);
    }

    public SampleSet Stop()
    {
        if (_stopped) return _set;
        StopThreads();
        Drain(); // what the loop wrote last
        foreach (var (tid, thread) in _threads.ToArray()) Finish(tid, thread);
        // What the process used, less the threads that were seen and the profiler's own: threads that came and went
        // between two looks at the list, and the last moments of the others that ended.
        _unseen = Math.Max(0, _processCpu - _samplerCpu - _own - _seen);
        if (_unseen > 1_000_000)
        {
            _set.AddMeasured(0, [SampleSet.WithoutSampleFrame], 1, _unseen);
            _without += _unseen;
        }
        AddNotes();
        _onDrain?.Invoke();
        return _set;
    }

    private void StopThreads()
    {
        _stopped = true;
        _done.Set();
        _reader?.Join();
        SamplerStatistics statistics;
        dpp_sampler_stop(_native, &statistics);
        Statistics = statistics;
    }

    public void Dispose()
    {
        if (_native != 0 && !_stopped) StopThreads();
        _ownThreads.Dispose(); // where the start failed, there is no reader that did it
        if (_native == 0) return;
        dpp_sampler_free(_native);
        _native = 0;
        _done.Dispose();
        _opened.Dispose();
    }
}
