using System.Diagnostics;

namespace DotNetPprof;

/// <summary>
/// Names for machine code that the app generates at run time (a JIT of its own, code in memfd or in
/// anonymous memory). The OS sampler sees that code, but no file describes it: register each block once,
/// when it is emitted and before it runs, and native CPU profiles show the name instead of <c>[memfd:...]</c>.
/// <code>
/// var entry = EmitBlock(guestPc);                       // your code generator
/// NativeCode.Register(entry, length, $"bb_{guestPc:x}"); // cheap: a lock, a list append and a page lookup
/// </code>
/// Registrations are kept until <see cref="Clear"/>, also when no profile runs, so blocks emitted before
/// the profile starts get their names too.
/// <para>
/// Code memory can be reused: a registration that overlaps an earlier one replaces it from that moment on.
/// Samples taken before keep the earlier name, samples taken after get the new one (the samples carry their
/// time). <see cref="Clear"/> after a flush of the code cache does the same for every block at once.
/// </para>
/// Code described in <c>/tmp/perf-&lt;pid&gt;.map</c> (the perf map format) is read as well, without registering;
/// that file has no times, so for reused memory its last name wins.
/// </summary>
public static class NativeCode
{
    private const int PageShift = 12;

    /// <summary>The epoch of a sample whose time is not known: the registrations that are live at the end.</summary>
    internal const int LatestEpoch = int.MaxValue - 1;

    private static readonly Lock Gate = new();
    private static List<Region> _regions = [];
    // The live regions that touch each page, by index in _regions: finds the registrations a new one overlaps.
    private static Dictionary<ulong, List<int>> _pages = new();
    // When each epoch after the first began (Stopwatch timestamps, CLOCK_MONOTONIC on Linux): epoch k started at _epochStarts[k - 1].
    private static List<long> _epochStarts = [];
    private static int _dead;
    private static int _recordings;

    /// <summary>A registration, valid for the samples of epochs [From, Until).</summary>
    internal readonly record struct Region(ulong Start, ulong End, string Name, int From, int Until)
    {
        public bool Live => Until == int.MaxValue;
    }

    /// <summary>Names the code at [<paramref name="start"/>, <paramref name="start"/> + <paramref name="size"/>).</summary>
    public static void Register(nint start, nint size, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Must be positive.");
        var from = (ulong)start;
        var end = from + (ulong)size;
        lock (Gate)
        {
            var epoch = _epochStarts.Count;
            var replaced = false;
            for (var page = from >> PageShift; page <= (end - 1) >> PageShift; page++)
            {
                if (!_pages.TryGetValue(page, out var list)) continue;
                for (var k = list.Count - 1; k >= 0; k--)
                {
                    var r = _regions[list[k]];
                    if (r.Start < end && from < r.End)
                    {
                        if (!replaced)
                        {
                            // Memory that held other code: a new epoch begins now.
                            replaced = true;
                            _epochStarts.Add(Stopwatch.GetTimestamp());
                            epoch = _epochStarts.Count;
                        }
                        Retire(list[k], epoch);
                    }
                }
            }
            var index = _regions.Count;
            _regions.Add(new Region(from, end, name, epoch, int.MaxValue));
            for (var page = from >> PageShift; page <= (end - 1) >> PageShift; page++)
            {
                if (!_pages.TryGetValue(page, out var list)) _pages[page] = list = [];
                list.Add(index);
            }
            if (replaced && _recordings == 0 && _dead > 1024 && _dead > _regions.Count / 2) Compact();
        }
    }

    /// <summary>
    /// Forgets every registration, for example after the code cache was flushed. While a profile records, the
    /// samples taken before keep their names.
    /// </summary>
    public static void Clear()
    {
        lock (Gate)
        {
            if (_recordings == 0)
            {
                _regions = [];
                _pages = new();
                _epochStarts = [];
                _dead = 0;
                return;
            }
            _epochStarts.Add(Stopwatch.GetTimestamp());
            var epoch = _epochStarts.Count;
            for (var i = 0; i < _regions.Count; i++)
                if (_regions[i].Live) { _regions[i] = _regions[i] with { Until = epoch }; _dead++; }
            _pages = new();
        }
    }

    // Takes a region out of the page index; it stays for the samples of earlier epochs.
    private static void Retire(int index, int epoch)
    {
        var r = _regions[index];
        _regions[index] = r with { Until = epoch };
        _dead++;
        for (var page = r.Start >> PageShift; page <= (r.End - 1) >> PageShift; page++)
            if (_pages.TryGetValue(page, out var list))
            {
                list.Remove(index);
                if (list.Count == 0) _pages.Remove(page);
            }
    }

    // No profile records: the replaced registrations name nothing any more, and the epochs start over.
    private static void Compact()
    {
        var live = new List<Region>(_regions.Count - _dead);
        foreach (var r in _regions)
            if (r.Live) live.Add(r with { From = 0 });
        _regions = live;
        _pages = new();
        for (var i = 0; i < live.Count; i++)
            for (var page = live[i].Start >> PageShift; page <= (live[i].End - 1) >> PageShift; page++)
            {
                if (!_pages.TryGetValue(page, out var list)) _pages[page] = list = [];
                list.Add(i);
            }
        _epochStarts = [];
        _dead = 0;
    }

    /// <summary>A recording starts: replaced registrations are kept until it ends, for its samples.</summary>
    internal static void Retain()
    {
        lock (Gate) _recordings++;
    }

    internal static void Release()
    {
        lock (Gate)
        {
            if (--_recordings == 0 && _dead > 0) Compact();
        }
    }

    /// <summary>True when nothing has replaced or cleared <paramref name="region"/> (as <see cref="Snapshot"/> gave it) until now.</summary>
    internal static bool IsLive(Region region)
    {
        lock (Gate) return region.Live && _pages.TryGetValue(region.Start >> PageShift, out var list) && list.Exists(i => _regions[i] == region);
    }

    internal static List<Region> Snapshot()
    {
        lock (Gate) return [.. _regions];
    }

    /// <summary>Copies the epoch starts from <paramref name="known"/>.Count on into <paramref name="known"/>.</summary>
    internal static void EpochStarts(List<long> known)
    {
        lock (Gate)
        {
            if (known.Count > _epochStarts.Count) known.Clear(); // started over (no recording ran meanwhile)
            for (var i = known.Count; i < _epochStarts.Count; i++) known.Add(_epochStarts[i]);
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
}
