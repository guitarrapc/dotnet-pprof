using System.IO.Compression;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;

namespace DotNetPprof.Native;

/// <summary>
/// Writes a pprof CPU profile from raw samples and a symbolizer. Shared by every OS.
/// Unlike the EventPipe profiles, every location keeps its address and mapping, so
/// <c>go tool pprof -granularity=addresses</c> and <c>-disasm</c> work at the instruction level.
/// </summary>
internal static class NativeProfileWriter
{
    public static void Write(Stream output, SampleSet samples, ISymbolizer symbols, DateTimeOffset start, TimeSpan duration, IEnumerable<string> comments)
    {
        var strings = new List<string> { "" };
        var stringIndex = new Dictionary<string, long> { [""] = 0 };
        long S(string s)
        {
            if (stringIndex.TryGetValue(s, out var i)) return i;
            i = strings.Count;
            strings.Add(s);
            stringIndex[s] = i;
            return i;
        }

        // One location per (address, leaf or not): the same address resolves differently as a return address.
        var locations = new Dictionary<(ulong Address, bool Return), ulong>();
        var locationList = new List<(ulong Id, ResolvedFrame Frame, ulong Address)>();
        var functions = new Dictionary<(string Name, string System, string File), ulong>();
        var sampleRows = new List<(ulong[] Stack, long Count, int Tid)>();

        foreach (var (tid, stack, count) in samples.Stacks)
        {
            var ids = new ulong[stack.Length];
            for (var i = 0; i < stack.Length; i++)
            {
                var key = (stack[i], i > 0);
                if (!locations.TryGetValue(key, out var id))
                {
                    id = (ulong)locationList.Count + 1;
                    locations[key] = id;
                    locationList.Add((id, symbols.Resolve(stack[i], returnAddress: i > 0), stack[i]));
                }
                ids[i] = id;
            }
            sampleRows.Add((ids, count, tid));
        }

        ulong mappingId = 0;
        // pprof takes the first mapping as the main binary: the executable, then by address.
        var exe = LinuxSymbolizer.MainExecutable();
        var mappings = symbols.Mappings.OrderBy(m => m.File == exe ? 0 : 1).ThenBy(m => m.Start).ToList();
        foreach (var m in mappings) m.Id = ++mappingId;

        using var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        var w = new ProtoWriter(gz);

        var samplesType = S("samples");
        var countUnit = S("count");
        var cpuType = S("cpu");
        var nanos = S("nanoseconds");
        w.Message(1, m => { m.Int64(1, samplesType); m.Int64(2, countUnit); });
        w.Message(1, m => { m.Int64(1, cpuType); m.Int64(2, nanos); });

        var threadKey = S("thread");
        var threadNameKey = S("thread_name");
        foreach (var (stack, count, tid) in sampleRows)
        {
            var threadName = samples.ThreadNames.TryGetValue(tid, out var n) ? S(n) : 0;
            w.Message(2, m =>
            {
                m.PackedUInt64(1, stack);
                m.PackedInt64(2, [count, count * samples.PeriodNanos]);
                m.Message(3, l => { l.Int64(1, threadKey); l.Int64(3, tid); });
                if (threadName != 0) m.Message(3, l => { l.Int64(1, threadNameKey); l.Int64(2, threadName); });
            });
        }

        foreach (var map in mappings)
        {
            var file = S(map.File);
            var buildId = map.BuildId is null ? 0 : S(map.BuildId);
            w.Message(3, m =>
            {
                m.UInt64(1, map.Id);
                m.UInt64(2, map.Start);
                m.UInt64(3, map.Limit);
                m.UInt64(4, map.FileOffset);
                m.Int64(5, file);
                m.Int64(6, buildId);
                m.Bool(7, true); // has_functions: pprof must not symbolize again
            });
        }

        foreach (var (id, frame, address) in locationList)
        {
            var file = frame.Mapping?.File ?? "";
            var fkey = (frame.Function, frame.SystemName, file);
            if (!functions.TryGetValue(fkey, out var fid))
            {
                fid = (ulong)functions.Count + 1;
                functions[fkey] = fid;
            }
            w.Message(4, m =>
            {
                m.UInt64(1, id);
                m.UInt64(2, frame.Mapping?.Id ?? 0);
                m.UInt64(3, address);
                m.Message(4, l => l.UInt64(1, fid));
            });
        }

        foreach (var ((name, system, file), fid) in functions)
        {
            var nameIndex = S(name);
            var systemIndex = S(system);
            var fileIndex = S(file);
            w.Message(5, m =>
            {
                m.UInt64(1, fid);
                m.Int64(2, nameIndex);
                m.Int64(3, systemIndex);
                m.Int64(4, fileIndex);
            });
        }

        var commentIds = comments.Select(S).ToList();
        var timeNanos = (start - DateTimeOffset.UnixEpoch).Ticks * 100;
        var durationNanos = duration.Ticks * 100;

        // string_table last: every S() call above has run.
        foreach (var s in strings) w.String(6, s);
        w.Int64(9, timeNanos);
        w.Int64(10, durationNanos);
        w.Message(11, m => { m.Int64(1, cpuType); m.Int64(2, nanos); });
        w.Int64(12, samples.PeriodNanos);
        foreach (var c in commentIds) w.Int64(13, c);
    }
}
