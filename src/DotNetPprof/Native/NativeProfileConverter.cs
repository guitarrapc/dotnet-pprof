using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;

namespace DotNetPprof.Native;

/// <summary>
/// Turns raw address samples (the OS sampler, or the SampleProfiler of a NativeAOT app) into a pprof profile.
/// Shared by every OS.
/// Unlike the EventPipe profiles, every location keeps its address and mapping, so
/// <c>go tool pprof -addresses</c> and <c>-disasm</c> work at the instruction level.
/// </summary>
internal static class NativeProfileConverter
{
    public const string OsCpuComment = "dotnet-pprof: on-CPU, sampled by the OS (Linux perf_event task clock, user space, stacks by frame pointers)";

    public static ProfileBuilder Convert(SampleSet samples, ISymbolizer symbols, string valueType = "cpu", string comment = OsCpuComment,
        string countType = "samples")
    {
        var b = new ProfileBuilder()
            .AddSampleType(countType, "count")
            .AddSampleType(valueType, "nanoseconds")
            .SetPeriod(valueType, "nanoseconds", samples.PeriodNanos)
            .AddComment(comment);

        // Resolve first, so the symbolizer knows every mapping before the locations point to them.
        var frames = new Dictionary<(ulong Address, bool Return), ResolvedFrame>();
        foreach (var (_, stack, _) in samples.Stacks)
            for (var i = 0; i < stack.Length; i++)
            {
                var key = (stack[i], i > 0);
                if (!frames.ContainsKey(key)) frames[key] = symbols.Resolve(stack[i], returnAddress: i > 0);
            }

        // pprof takes the first mapping as the main binary: the executable, then by address.
        var exe = LinuxSymbolizer.MainExecutable();
        var mappingIds = new Dictionary<CodeMapping, ulong>();
        foreach (var m in symbols.Mappings.OrderBy(m => m.File == exe ? 0 : 1).ThenBy(m => m.Start))
            mappingIds[m] = b.AddMapping(m.Start, m.Limit, m.FileOffset, m.File, m.BuildId);

        var locations = new Dictionary<(ulong Address, bool Return), ulong>();
        foreach (var (key, frame) in frames)
        {
            var mappingId = frame.Mapping is { } m ? mappingIds[m] : 0;
            locations[key] = b.AddressLocation(mappingId, key.Address, frame.Function, frame.SystemName, frame.Mapping?.File ?? "");
        }

        foreach (var (tid, stack, count) in samples.Stacks)
        {
            var ids = new ulong[stack.Length];
            for (var i = 0; i < stack.Length; i++) ids[i] = locations[(stack[i], i > 0)];
            var labels = new List<(string Key, string? Str, long Num)> { ("thread", null, tid) };
            if (samples.ThreadNames.TryGetValue(tid, out var name)) labels.Add(("thread_name", name, 0));
            b.AddSample(ids, [count, samples.ValueOf(tid, stack)], labels);
        }

        b.AddComment($"dotnet-pprof native: samples={samples.Samples} lost={samples.Lost} throttled={samples.Throttled}");
        foreach (var note in symbols.Notes) b.AddComment("dotnet-pprof native: " + note);
        foreach (var note in samples.Notes.Distinct().Take(10)) b.AddComment("dotnet-pprof native: " + note);
        return b;
    }
}
