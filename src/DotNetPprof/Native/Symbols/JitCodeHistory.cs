using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Follows the runtime's jitdump while a profile records, to tell the methods apart that had the same memory one after
/// the other: the runtime frees the code of a collected <c>DynamicMethod</c> or an unloaded assembly, and puts other
/// methods there. The dump has the time of each method (the clock of <see cref="Stopwatch"/>), and it is written before
/// the method runs. Each method that takes memory of an earlier one starts an epoch: a sample takes the names of the epoch it was taken in.
/// Used by the readers of the samplers and by the conversion.
/// </summary>
internal sealed class JitCodeHistory : IDisposable
{
    /// <summary>The epoch of a sample whose time is not known: the methods that are there at the end.</summary>
    public const int LatestEpoch = int.MaxValue - 1;

    private const int PageShift = 12;
    private const int RecordHeader = 56; // up to the name, see JitDump

    /// <summary>The epochs [From, Until) in which a method was at its address.</summary>
    public readonly record struct Span(int From, int Until);

    private readonly record struct Method(ulong Start, ulong End, int Name, long Key, int From);

    private readonly Lock _gate = new();
    private readonly SafeFileHandle? _file;
    private readonly byte[] _buffer = new byte[256 * 1024];
    private long _position;
    private readonly bool _otherClock;
    private bool _recording; // false while the methods are read that were there before the recording

    private readonly List<long> _epochStarts = [];
    private readonly Dictionary<ulong, List<Method>> _live = [];     // by page
    private readonly Dictionary<ulong, List<(ulong Start, ulong End, int Until)>> _replaced = []; // by page: the memory of the replaced methods
    private readonly Dictionary<ulong, List<int>> _reused = [];      // by page: the epochs that began with a change on it
    private readonly Dictionary<long, Span> _spans = [];             // of the methods in memory that was used again

    public JitCodeHistory(string path)
    {
        try
        {
            // The runtime writes this file as us; one owned by another user on a shared host was planted. Do not follow
            // it, and do not even open it: a FIFO at this name would block the open for ever.
            if (!Native.FileOwner.MayOpen(path)) throw new FileNotFoundException();
            _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[40];
            if (!OperatingSystem.IsWindows() && !Native.FileOwner.OwnedByCurrentUser(_file)) Close();
            else if (RandomAccess.Read(_file, header, 0) == header.Length && JitDump.HeaderSize(header) is { } size)
            {
                _position = size;
                _otherClock = (header[32] & 1) != 0; // JITDUMP_USE_ARCH_TIMESTAMP=1: processor ticks
            }
            else Close();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Close(); }
        Update();
        _recording = true;

        void Close()
        {
            _file?.Dispose();
            _position = -1;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _position = -1;
            _file?.Dispose();
        }
    }

    /// <summary>
    /// Reads what the runtime has written since the last call. A reader calls it after it has taken the samples and
    /// before it looks at them: every method that they can be in is known then.
    /// </summary>
    public void Update()
    {
        lock (_gate)
        {
            if (_position < 0) return;
            try
            {
                var length = RandomAccess.GetLength(_file!);
                while (_position + RecordHeader <= length)
                {
                    var read = RandomAccess.Read(_file!, _buffer, _position);
                    var at = 0;
                    while (at + RecordHeader <= read)
                    {
                        var record = _buffer.AsSpan(at, read - at);
                        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[4..]);
                        if (size < 16 || _position + at + size > length) // still being written
                        {
                            _position += at;
                            return;
                        }
                        if (JitDump.TryReadMethod(record[..Math.Min(size, record.Length)], out var start, out var bytes))
                            Add(start, start + bytes, NameHash(record[RecordHeader..]), _position + at + RecordHeader, (long)BinaryPrimitives.ReadUInt64LittleEndian(record[8..]));
                        // Its name goes on after the buffer: read again from the record on.
                        else if (size > record.Length && at > 0) break;
                        at += size; // over the code, also past the buffer
                    }
                    if (at == 0) return;
                    _position += at;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { _position = -1; }
        }
    }

    // No JIT method or stub is this large: a bigger code_size is a torn or planted record. Without this guard the
    // per-page bookkeeping below would walk one entry per 4 KB of a bogus range and exhaust memory.
    private const ulong MaxCodeBytes = 256UL * 1024 * 1024;

    private void Add(ulong start, ulong end, int name, long key, long time)
    {
        if (end <= start || end - start > MaxCodeBytes) return;
        var (first, last) = (start >> PageShift, (end - 1) >> PageShift);
        // The runtime writes some methods twice (what is there at the start, and as each is prepared): it is the same code.
        if (_live.TryGetValue(first, out var there))
            foreach (var m in there)
                if (m.Start == start && m.End == end && m.Name == name) return;
        var replaced = false;
        for (var page = first; page <= last; page++)
        {
            if (!_live.TryGetValue(page, out var methods)) continue;
            for (var i = methods.Count - 1; i >= 0; i--)
            {
                var old = methods[i];
                if (old.Start >= end || start >= old.End) continue;
                if (!replaced && _recording)
                {
                    var now = _otherClock ? Stopwatch.GetTimestamp() : time;
                    _epochStarts.Add(_epochStarts.Count > 0 ? Math.Max(now, _epochStarts[^1]) : now); // the threads write their records in any order
                }
                replaced = true;
                _reuses++;
                Remove(old, _epochStarts.Count);
            }
        }
        // Also a method that takes only what is left of the memory of one replaced before: it was not there in the epochs of that one.
        // A method in memory that no other had is there in all epochs, also next to reused memory.
        var from = 0;
        for (var page = first; page <= last; page++)
        {
            if (!_replaced.TryGetValue(page, out var before)) continue;
            foreach (var old in before)
                if (old.Start < end && start < old.End) from = Math.Max(from, old.Until);
            before.RemoveAll(old => start <= old.Start && old.End <= end); // this method stands for them from now on
        }
        if (from > 0) _spans[key] = new Span(from, int.MaxValue);
        var method = new Method(start, end, name, key, from);
        for (var page = first; page <= last; page++)
        {
            if (!_live.TryGetValue(page, out var methods)) _live[page] = methods = [];
            methods.Add(method);
            Mark(page, from);
        }
    }

    private void Remove(Method method, int epoch)
    {
        _spans[method.Key] = new Span(method.From, epoch);
        for (var page = method.Start >> PageShift; page <= (method.End - 1) >> PageShift; page++)
        {
            _live[page].Remove(method);
            if (!_replaced.TryGetValue(page, out var replaced)) _replaced[page] = replaced = [];
            replaced.Add((method.Start, method.End, epoch));
            Mark(page, epoch);
        }
    }

    private static int NameHash(ReadOnlySpan<byte> name)
    {
        var hash = new HashCode();
        hash.AddBytes(name[..name.IndexOf((byte)0)]);
        return hash.ToHashCode();
    }

    private void Mark(ulong page, int epoch)
    {
        if (epoch == 0) return;
        if (!_reused.TryGetValue(page, out var epochs)) _reused[page] = epochs = [];
        if (epochs.Count == 0 || epochs[^1] < epoch) epochs.Add(epoch);
    }

    /// <summary>
    /// The epoch for the names of a stack taken at <paramref name="time"/>: the last one that began on a page the stack
    /// is on, 0 for a stack in no reused memory. So the stacks of other code stay one stack, however often memory is reused elsewhere.
    /// </summary>
    public int EpochOf(long time, ReadOnlySpan<ulong> stack)
    {
        lock (_gate)
        {
            if (_reused.Count == 0) return 0;
            var now = EpochAt(_epochStarts, time);
            var last = 0;
            foreach (var frame in stack)
            {
                var address = Sampling.SampleSet.AddressOf(frame);
                last = Math.Max(last, LastOn(address >> PageShift));
                // A return address may be the first byte after its page.
                if ((address & ((1 << PageShift) - 1)) == 0) last = Math.Max(last, LastOn((address >> PageShift) - 1));
            }
            return last;

            int LastOn(ulong page)
            {
                if (!_reused.TryGetValue(page, out var epochs)) return 0;
                var i = epochs.BinarySearch(now);
                if (i < 0) i = ~i - 1;
                return i >= 0 ? epochs[i] : 0;
            }
        }
    }

    private volatile int _reuses;

    /// <summary>How many methods have lost their memory to others until now.</summary>
    public int Reuses => _reuses;

    /// <summary>Where the method starts that is at an address now, if one is.</summary>
    public ulong? StartOf(ulong address)
    {
        lock (_gate)
        {
            if (_live.TryGetValue(address >> PageShift, out var methods))
                foreach (var m in methods)
                    if (address >= m.Start && address < m.End) return m.Start;
            return null;
        }
    }

    /// <summary>The epoch at a time (Stopwatch timestamp): how many epoch starts are at or before it.</summary>
    internal static int EpochAt(List<long> starts, long time)
    {
        if (starts.Count == 0 || time < starts[0]) return 0;
        if (time >= starts[^1]) return starts.Count;
        var i = starts.BinarySearch(time);
        return i >= 0 ? i + 1 : ~i;
    }

    /// <summary>
    /// When the method whose name is at <paramref name="nameOffset"/> of the dump was there; null when its
    /// memory had no other.
    /// </summary>
    public Span? SpanOf(uint nameOffset)
    {
        lock (_gate) return _spans.TryGetValue(nameOffset, out var span) ? span : null;
    }
}
