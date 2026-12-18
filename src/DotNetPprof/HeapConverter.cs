using DotNetPprof.Proto;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace DotNetPprof;

/// <summary>
/// Builds a Go-style heap profile from a recording: AllocationTick gives a sampled object (address, type, stack)
/// about every 100 KB, and the GC survival and movement events follow that object through each GC.
/// The recording ends with a full blocking GC, so a sample still tracked after it is an object that is alive.
/// </summary>
internal static class HeapConverter
{
    private sealed record Sample(ulong[] Stack, long Bytes);

    private const int BlockingGCType = 0; // GCType: 0 NonConcurrentGC, 1 BackgroundGC, 2 ForegroundGC

    public static ProfileBuilder Convert(TraceLog log)
    {
        var b = new ProfileBuilder()
            .AddSampleType("alloc_objects", "count")
            .AddSampleType("alloc_space", "bytes")
            .AddSampleType("inuse_objects", "count")
            .AddSampleType("inuse_space", "bytes") // last = the default view, like Go's heap profile
            .AddComment("dotnet-pprof: heap = allocations sampled during the recording (GC AllocationTick, ~100 KB) " +
                        "that are still alive after the full GC at its end; objects allocated before the recording are not included");

        var all = new List<Sample>();
        var live = new Dictionary<ulong, (Sample Sample, int Gen)>();

        // Ranges reported by the GC that is running.
        var moved = new List<(ulong Old, ulong New, ulong Length)>();
        var survived = new List<(ulong Start, ulong Length)>();
        var inGC = false;
        var gcDepth = 0;
        var gcType = BlockingGCType;
        var fullGCs = 0;

        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != ProfileConverter.RuntimeProvider) continue;
            switch (ev)
            {
                case GCAllocationTickTraceData tick:
                {
                    var typeName = tick.TypeName;
                    var leaf = string.IsNullOrEmpty(typeName) ? null : $"[alloc] {typeName}";
                    var stack = ProfileConverter.Stack(b, ev.CallStack(), leaf);
                    if (stack.Length == 0) continue;
                    var sample = new Sample(stack, ProfileConverter.AllocationBytes(ev));
                    all.Add(sample);
                    // A new object at this address means the object tracked there before is gone.
                    // Small objects start in gen0; large and pinned ones live in heaps only a gen2 GC collects.
                    if (tick.Address != 0) live[tick.Address] = (sample, tick.AllocationKind == GCAllocationKind.Small ? 0 : 2);
                    break;
                }
                case GCStartTraceData start:
                    if (inGC) EndGC();
                    inGC = true;
                    gcDepth = start.Depth;
                    gcType = (int)start.Type;
                    break;
                case GCBulkMovedObjectRangesTraceData m:
                    for (var i = 0; i < m.Count; i++)
                    {
                        var v = m.Values(i);
                        moved.Add((v.OldRangeBase, v.NewRangeBase, v.RangeLength));
                    }
                    break;
                case GCBulkSurvivingObjectRangesTraceData sv:
                    for (var i = 0; i < sv.Count; i++)
                    {
                        var v = sv.Values(i);
                        survived.Add((v.RangeBase, v.RangeLength));
                    }
                    break;
                case GCEndTraceData:
                    if (inGC) EndGC();
                    break;
            }
        }
        if (inGC) EndGC();

        // Keyed by sample: one object can only be counted once.
        var alive = live.Values.Select(v => v.Sample).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var s in all)
        {
            var isLive = alive.Contains(s);
            b.AddSample(s.Stack, [1, s.Bytes, isLive ? 1 : 0, isLive ? s.Bytes : 0]);
        }
        b.AddComment($"dotnet-pprof heap: sampled={all.Count} alive={alive.Count} full_gcs={fullGCs}");
        if (fullGCs == 0)
            b.AddComment("dotnet-pprof: WARNING no full blocking GC was recorded, inuse counts every sample as alive");
        return b;

        void EndGC()
        {
            inGC = false;
            // A full blocking GC reports every survivor, so what it does not report is dead.
            var full = gcDepth >= 2 && gcType != 1;
            if (full) fullGCs++;

            moved.Sort((x, y) => x.Old.CompareTo(y.Old));
            survived.Sort((x, y) => x.Start.CompareTo(y.Start));
            var destinations = moved.Select(r => (Start: r.New, r.Length)).OrderBy(r => r.Start).ToList();

            // Objects of the generations this GC collected (gen <= depth) are dead unless the GC reported them.
            // Older ones were not collected; they stay where they are unless reported as moved.
            var next = new Dictionary<ulong, (Sample Sample, int Gen)>(live.Count);
            var stayed = new List<(ulong Address, Sample Sample, int Gen)>();
            foreach (var (address, (sample, gen)) in live)
            {
                var condemned = gen <= gcDepth && (gen < 2 || gcType != 1);
                var promoted = condemned ? Math.Min(gen + 1, 2) : gen;
                var mi = Find(moved, address, r => r.Old, r => r.Length);
                if (mi >= 0)
                    next[moved[mi].New + (address - moved[mi].Old)] = (sample, promoted);
                else if (Find(survived, address, r => r.Start, r => r.Length) >= 0)
                    stayed.Add((address, sample, promoted));
                else if (!condemned)
                    stayed.Add((address, sample, gen));
            }
            foreach (var (address, sample, gen) in stayed)
            {
                // A survivor was moved onto this address, so the object that was here is gone.
                if (Find(destinations, address, r => r.Start, r => r.Length) >= 0) continue;
                next.TryAdd(address, (sample, gen));
            }
            live = next;
            moved.Clear();
            survived.Clear();
        }
    }

    /// <summary>Index of the range that contains <paramref name="address"/> in ranges sorted by start, or -1.</summary>
    private static int Find<T>(List<T> ranges, ulong address, Func<T, ulong> start, Func<T, ulong> length)
    {
        int lo = 0, hi = ranges.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var s = start(ranges[mid]);
            if (address < s) hi = mid - 1;
            else if (address >= s + length(ranges[mid])) lo = mid + 1;
            else return mid;
        }
        return -1;
    }
}
