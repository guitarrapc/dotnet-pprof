using DotNetPprof.Proto;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace DotNetPprof;

/// <summary>
/// Builds a Go-style heap profile from a recording: AllocationSampled gives a randomly sampled object (address, type, stack)
/// about every 100 KB, and the GC survival and movement events follow that object through each GC.
/// The recording ends with a full blocking GC, so a sample still tracked after it is an object that is alive.
/// </summary>
internal static class HeapConverter
{
    private sealed record Sample(ulong[] Stack, double Objects, double Bytes, int Index);

    private const int BlockingGCType = 0; // GCType: 0 NonConcurrentGC, 1 BackgroundGC, 2 ForegroundGC

    public static ProfileBuilder Convert(TraceLog log, SourceLines lines, RecordingWindow window, IReadOnlyList<ProfilerThread> ownThreads)
    {
        var b = new ProfileBuilder()
            .WithQuality(ProfileSource.Runtime)
            .AddSampleType("alloc_objects", "count")
            .AddSampleType("alloc_space", "bytes")
            .AddSampleType("inuse_objects", "count")
            .AddSampleType("inuse_space", "bytes") // last = the default view, like Go's heap profile
            .AddComment("dotnet-pprof: heap = randomly sampled allocations (AllocationSampled, ~100 KB on average) of the recording still alive " +
                "after the full GC at its end; the values are unbiased estimates of objects and bytes");

        // The samples whose object is gone are only in the sums: what is kept is the live ones, not every sample.
        var sums = new EstimateSums(4);
        var stacks = new StackSet();
        var all = 0;
        var live = new Dictionary<ulong, (Sample Sample, int Gen)>();

        // Ranges reported by the GC that is running.
        var moved = new List<(ulong Old, ulong New, ulong Length)>();
        var survived = new List<(ulong Start, ulong Length)>();
        var inGC = false;
        var gcDepth = 0;
        var gcType = BlockingGCType;
        var fullGCs = 0;
        // Samples allocated after the start of the last full GC: that GC could not see them, so nothing tells if they are alive.
        var beforeLastFullGC = 0;
        var gcStartSamples = 0;

        foreach (var ev in log.Events)
        {
            if (ev.ProviderName != ProfileConverter.RuntimeProvider) continue;
            switch (ev)
            {
                case AllocationSampledTraceData allocation:
                {
                    var address = (ulong)System.Convert.ToInt64(ev.PayloadByName("Address") ?? 0L);
                    if (!window.Contains(ProfileConverter.Ticks(ev)) || ownThreads.Did(ev.ThreadID, ProfileConverter.Ticks(ev)))
                    {
                        // Not part of the profile, but it says that the object tracked at this address is gone.
                        live.Remove(address);
                        continue;
                    }
                    var typeName = allocation.TypeName;
                    var leaf = string.IsNullOrEmpty(typeName) ? null : $"[alloc] {typeName}";
                    var stack = stacks.Intern(ProfileConverter.Stack(b, lines, ev.CallStack(), leaf));
                    if (stack.Length == 0) continue;
                    var (objects, bytes) = ProfileConverter.AllocationEstimate(ProfileConverter.ObjectSize(ev));
                    var sample = new Sample(stack, objects, bytes, all++);
                    sums.Add(stack, objects, bytes, 0, 0);
                    // A new object at this address means the object tracked there before is gone.
                    // Small objects start in gen0; large and pinned ones live in heaps only a gen2 GC collects.
                    if (address != 0) live[address] = (sample, allocation.AllocationKind == GCAllocationKind.Small ? 0 : 2);
                    break;
                }
                case GCStartTraceData start:
                    if (inGC) EndGC();
                    inGC = true;
                    gcDepth = start.Depth;
                    gcType = (int)start.Type;
                    gcStartSamples = all;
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
        var alive = live.Values.Select(v => v.Sample).Where(s => s.Index < beforeLastFullGC).DistinctBy(s => s.Index).ToList();
        foreach (var s in alive) sums.Add(s.Stack, 0, 0, s.Objects, s.Bytes);
        sums.AddTo(b);
        b.Quality!.Samples = all;
        var unjudged = all - beforeLastFullGC;
        b.AddComment($"dotnet-pprof heap: sampled={all} alive={alive.Count} after_last_full_gc={unjudged} full_gcs={fullGCs}");
        if (fullGCs == 0)
            b.AddIssue(QualityIssueKind.NoFullGc, "no full blocking GC was recorded, so inuse is empty", degrades: true, "dotnet-pprof: WARNING ");
        // The recording ends before the full GC of its end starts, so every sample is older than that GC. (Where the trace's
        // clock is not ours, the window is everything and samples can follow it.)
        else if (unjudged > 0 && window != RecordingWindow.All)
            b.AddIssue(QualityIssueKind.NoFullGc, $"the full GC at the end of the recording is not in the trace: whether {unjudged} of {all} sampled objects are still alive " +
                "is not known, and inuse leaves them out", degrades: true, "dotnet-pprof: WARNING ");
        return b;

        void EndGC()
        {
            inGC = false;
            // A full blocking GC reports every survivor, so what it does not report is dead.
            var full = gcDepth >= 2 && gcType != 1;
            if (full)
            {
                fullGCs++;
                beforeLastFullGC = gcStartSamples;
            }

            moved.Sort((x, y) => x.Old.CompareTo(y.Old));
            survived.Sort((x, y) => x.Start.CompareTo(y.Start));
            var destinations = moved.Select(r => (Start: r.New, r.Length)).OrderBy(r => r.Start).ToList();

            // Objects of the generations this GC collected (gen <= depth) are dead unless the GC reported them.
            // Older ones were not collected; they stay where they are unless reported as moved.
            var next = new Dictionary<ulong, (Sample Sample, int Gen)>(live.Count);
            var stayed = new List<(ulong Address, Sample Sample, int Gen)>();
            foreach (var (address, (sample, gen)) in live)
            {
                // A background GC (gen2, concurrent) reports no survivors; its gen0/gen1 work is a separate GC.
                var condemned = gcType != 1 && gen <= gcDepth;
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
