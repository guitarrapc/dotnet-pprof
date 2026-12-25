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
    public const string OsCpuComment = "dotnet-pprof: on-CPU, sampled by the OS (Linux perf_event task clock, user space and, where allowed, the kernel; stacks by frame pointers)";

    public static ProfileBuilder Convert(SampleSet samples, ISymbolizer symbols, string valueType = "cpu", string comment = OsCpuComment,
        string countType = "samples", SourceLines? lines = null, string valueUnit = "nanoseconds", ProfileSource source = ProfileSource.Os) =>
        Convert([(samples, null)], symbols, valueType, comment, countType, lines, valueUnit, source);

    /// <summary>
    /// One profile of several sample sets, for example the on-CPU and off-CPU halves of the wall profile.
    /// A set with a state gets the label <c>thread_state</c> on its samples. The period is the first set's.
    /// </summary>
    public static ProfileBuilder Convert(IReadOnlyList<(SampleSet Samples, string? State)> parts, ISymbolizer symbols, string valueType,
        string comment, string countType = "samples", SourceLines? lines = null, string valueUnit = "nanoseconds",
        ProfileSource source = ProfileSource.Os)
    {
        const string Prefix = "dotnet-pprof native: ";
        var samples = parts[0].Samples;
        var b = new ProfileBuilder()
            .WithQuality(source)
            .AddSampleType(countType, "count")
            .AddSampleType(valueType, valueUnit)
            .SetPeriod(valueType, valueUnit, samples.PeriodNanos)
            .AddComment(comment);

        // Resolve first, so the symbolizer knows every mapping before the locations point to them.
        // Per epoch: reused code memory has another name in each (NativeCode).
        var frames = new Dictionary<(ulong Address, bool Return, int Epoch), ResolvedFrame>();
        ResolvedFrame FrameAt(ulong address, bool returnAddress, int epoch)
        {
            var key = (address, returnAddress, epoch);
            if (!frames.TryGetValue(key, out var frame)) frames[key] = frame = symbols.Resolve(address, returnAddress, epoch);
            return frame;
        }
        var stacks = new List<(int Tid, int Epoch, ulong[] Stack, long Count, long Value, string? State)>();
        var repaired = 0;
        var targets = new Dictionary<(ulong, int), ulong?>();
        ulong? CallTargetAt(ulong returnAddress, int epoch)
        {
            if (!targets.TryGetValue((returnAddress, epoch), out var target)) targets[(returnAddress, epoch)] = target = symbols.CallTarget(returnAddress, epoch);
            return target;
        }
        foreach (var (set, state) in parts)
        {
            foreach (var (tid, epoch, raw, count, value) in set.Stacks)
            {
                ResolvedFrame Frame(ulong address, bool returnAddress) => FrameAt(address, returnAddress, epoch);
                var stack = WithLeafCaller(raw, Frame);
                for (var i = 0; i < stack.Length; i++) Frame(stack[i], i > 0);
                stack = RepairHiddenCallers(stack, Frame, address => CallTargetAt(address, epoch), ref repaired);
                for (var i = 0; i < stack.Length; i++) Frame(stack[i], i > 0);
                stacks.Add((tid, epoch, stack, count, value, state));
            }
        }

        // pprof takes the first mapping as the main binary, for "File:" and the name it saves a fetched profile under:
        // the executable, also when no sample is in it (a web app's main thread only waits), then by address.
        var mappingIds = new Dictionary<CodeMapping, ulong>();
        var main = symbols.MainMapping;
        if (main is not null) mappingIds[main] = b.AddMapping(main.Start, main.Limit, main.FileOffset, main.File, main.BuildId);
        foreach (var m in symbols.Mappings.Where(m => m != main).OrderBy(m => m.File == main?.File ? 0 : 1).ThenBy(m => m.Start))
            mappingIds[m] = b.AddMapping(m.Start, m.Limit, m.FileOffset, m.File, m.BuildId);

        // Generated code has no file for -disasm to read: save the code of its sampled functions, one ELF file per
        // mapping, and point a mapping of that range at the file. By function, not by address: reused memory had other
        // functions there before (their CodeStart is 0), and the file does not have their code.
        var saved = new Dictionary<(CodeMapping Mapping, ulong CodeStart), ulong>();
        if (symbols.CodeDirectory is { } codeDirectory)
        {
            var candidates = frames.Values.Where(f => f.Mapping is not null && f.CodeStart != 0 && f.CodeEnd > f.CodeStart &&
                f.CodeEnd - f.CodeStart <= 16 << 20 && f.CodeStart >= f.Mapping.Start && f.CodeEnd <= f.Mapping.Limit).ToList();
            // Unmapped meanwhile (freed code, maybe other data at the address now): not saved.
            var refresh = true;
            candidates = candidates.Where(f =>
            {
                var still = symbols.StillMapped(f.Mapping!, f.CodeStart, f.CodeEnd, refresh);
                refresh = false;
                return still;
            }).ToList();
            try
            {
                foreach (var group in candidates.GroupBy(f => f.Mapping!)) Save(group.Key, group);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Only -disasm goes without: the values and names need no file.
                b.AddIssue(QualityIssueKind.CodeNotSaved, $"the machine code of generated functions could not be saved in {codeDirectory} for -disasm: {e.Message}",
                    degrades: false, Prefix);
            }

            void Save(CodeMapping mapping, IEnumerable<ResolvedFrame> sampled)
            {
                // Named as pprof shows the function, so the -disasm regexp is the one that -list takes.
                var list = sampled.Select(f => new CodeDump.Function(f.CodeStart, f.CodeEnd, f.Function)).DistinctBy(f => f.Start).OrderBy(f => f.Start).ToList();
                // Functions far apart go to separate files: the bytes between them would be saved too.
                var clusters = new List<List<CodeDump.Function>>();
                foreach (var f in list)
                {
                    if (clusters.Count == 0 || f.Start > clusters[^1].Max(c => c.End) + CodeDump.MaxGap) clusters.Add([]);
                    clusters[^1].Add(f);
                }
                foreach (var cluster in clusters)
                {
                    if (CodeDump.Write(codeDirectory, LinuxSymbolizer.MappingLabel(mapping.File).Trim('[', ']'), cluster, (mapping.Start, mapping.Limit),
                            symbols.StillRegistered) is not { } file) continue;
                    var id = b.AddMapping(file.Start, file.Limit, file.Offset, file.Path, null);
                    foreach (var f in file.Functions) saved[(mapping, f.Start)] = id;
                }
            }
            if (saved.Count > 0)
                b.AddComment($"dotnet-pprof native: the code of {saved.Count} generated functions is saved in {Path.GetFullPath(codeDirectory)} for -disasm");
        }

        // Under JIT, JIT code gets its source line (and a method the JIT inlined there) from the JIT's events.
        // The inlined method depends on the frame below, so such locations are per (address, callee).
        var replaced = 0;
        var locations = new Dictionary<(ulong Address, bool Return, string? Callee, string Function, ulong Mapping), ulong>();
        ulong LocationOf(ulong address, bool returnAddress, string? callee, int epoch)
        {
            var frame = frames[(address, returnAddress, epoch)];
            SourceLines.Frame source = default;
            if (lines is not null && frame.Mapping is null) source = lines.Get(address, returnAddress, callee);
            else if (lines is not null && frame.Mapping is { } jm)
                source = lines.Get(address, returnAddress, callee,
                    jm.LoadedImage ? (jm.File, jm.Start, null) : IsFileBacked(jm.File) ? (jm.File, jm.Start, jm.FileOffset) : null); // file backed: ReadyToRun code
            if (source.InlinedName is null) callee = null;
            var mappingId = frame.Mapping is not { } m ? 0
                : frame.CodeStart != 0 && saved.TryGetValue((m, frame.CodeStart), out var file) ? file : mappingIds[m];
            if (locations.TryGetValue((address, returnAddress, callee, frame.Function, mappingId), out var id)) return id;
            if (source.File is null && frame.SourceFile is not null) source = new SourceLines.Frame(frame.SourceFile, frame.SourceLine);
            // pprof -disasm takes the samples of a function by address alone, whatever their name or mapping: the time of
            // replaced code would show on the instructions of the code there now. So it has no address then.
            var shown = address;
            if (frame.Replaced && saved.Count > 0)
            {
                shown = 0;
                replaced++;
            }
            id = b.AddressLocation(mappingId, shown, frame.Function, frame.SystemName, source.File ?? frame.Mapping?.File ?? "", source.Line,
                source.InlinedName is { } inlined ? (inlined, source.InlinedFile ?? "") : null);
            locations[(address, returnAddress, callee, frame.Function, mappingId)] = id;
            return id;
        }

        foreach (var (tid, epoch, stack, count, value, state) in stacks)
        {
            var ids = new ulong[stack.Length];
            for (var i = 0; i < stack.Length; i++)
            {
                ids[i] = LocationOf(stack[i], i > 0, i > 0 ? frames[(stack[i - 1], i > 1, epoch)].Function : null, epoch);
                // Not the marker frames ([truncated], [kernel]): they say what is known, or have an issue of their own.
                if (stack[i] is SampleSet.KernelFrame or SampleSet.TruncatedFrame or SampleSet.UnsampledKernelFrame or SampleSet.WithoutSampleFrame) continue;
                var frame = frames[(stack[i], i > 0, epoch)];
                b.Names.Count(!frame.Unnamed ? null : frame.Mapping is null ? "unknown addresses" : frame.Function, count);
            }
            var labels = new List<(string Key, string? Str, long Num)> { ("thread", null, tid) };
            if (ThreadName(tid) is { } name) labels.Add(("thread_name", name, 0));
            if (state is not null) labels.Add(("thread_state", state, 0));
            b.AddSample(ids, [count, value], labels);
        }
        if (replaced > 0)
            b.AddComment($"dotnet-pprof native: {replaced} locations are in generated code whose memory was reused during the recording: they have no address, " +
                "so that -disasm does not show their time on the code that is there now");
        if (repaired > 0)
            b.AddComment($"dotnet-pprof native: {repaired} stacks fixed where the frame-pointer walk skips or doubles a .NET frame (OSR or frameless methods)");

        var quality = b.Quality!;
        quality.Samples = parts.Sum(p => p.Samples.Samples);
        b.AddComment($"{Prefix}samples={quality.Samples} lost={parts.Sum(p => p.Samples.Lost)} " +
            $"({parts.Max(p => p.Samples.LossRatio):P2} of the records) discarded={parts.Sum(p => p.Samples.Discarded)} throttled={parts.Sum(p => p.Samples.Throttled)}");
        // The texts below are about perf_event and its settings; the source of another OS puts its own into the notes.
        var perf = source == ProfileSource.Os && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS();
        if (source == ProfileSource.Os)
        {
            quality.LossRatio = parts.Max(p => Math.Max(p.Samples.LossRatio, p.Samples.DiscardedRatio));
            if (perf && parts.Sum(p => p.Samples.Lost + p.Samples.Discarded) > 0)
                b.AddIssue(QualityIssueKind.RecordsLost,
                    $"the kernel dropped {parts.Max(p => p.Samples.LossRatio):P2} of the records and {parts.Max(p => p.Samples.DiscardedRatio):P2} of the off-CPU intervals " +
                    "are left out (the reader could not keep up): the values are low by about as much", degrades: true, Prefix);
        }
        // A throttled sampler took no samples for a while, and how many it missed is not known: the values are low.
        // (An event profile is refused for it before it gets here: its counts are the point.)
        if (perf && parts.Sum(p => p.Samples.Throttled) is var throttled and > 0)
            b.AddIssue(QualityIssueKind.Throttled,
                $"the kernel throttled the sampling {throttled} times (kernel.perf_event_max_sample_rate, {Sampling.Linux.PerfEvents.MaxSampleRate()} here, " +
                "or the interrupt time limit kernel.perf_cpu_time_max_percent): samples are missing for those stretches and how many is not known, " +
                "so the values are low. Raise the limit, for example: sudo sysctl kernel.perf_event_max_sample_rate=100000", degrades: true, Prefix);
        // Detail, not values: the flat values stay right, only the outer callers of these stacks are missing.
        if ((perf || source != ProfileSource.Os) && parts.Sum(p => p.Samples.Truncated) is var truncated and > 0)
            b.AddIssue(QualityIssueKind.StacksTruncated, source == ProfileSource.Os
                ? $"{truncated} of {quality.Samples} stacks deeper than kernel.perf_event_max_stack ({Sampling.Linux.PerfEventSource.StackLimit}) " +
                  "have the root [truncated]: their outer callers are missing. Raise it with: sudo sysctl kernel.perf_event_max_stack=1024"
                : $"{truncated} of {quality.Samples} stacks deeper than the {ProfileConverter.EventPipeMaxStack} frames the runtime walks have the root [truncated]: their outer callers are missing",
                degrades: false, Prefix);
        // Linux reads the code of this process for -disasm and for the callers the frame-pointer walk skips.
        if (OperatingSystem.IsLinux() && Sampling.Linux.LinuxInterop.ReadMemoryErrno is var errno and not 0)
            b.AddIssue(QualityIssueKind.CodeNotReadable,
                $"this process may not read its own memory (process_vm_readv: {(errno == 1 ? "EPERM" : "errno " + errno)}; a seccomp profile or a sandbox " +
                "refuses it): no machine code is saved for -disasm, and callers that the frame-pointer walk skips are not put back. " +
                "Allow process_vm_readv for the app (Docker: a seccomp profile that permits it) to have them", degrades: false, Prefix);
        b.Names.AddTo(b, "they show as their library or memory area, because it has no symbols for them (native libraries: install their debug symbols; " +
            "generated code: name it with NativeCode.Register)", degrades: false, Prefix);
        foreach (var note in symbols.Notes) b.AddComment(Prefix + note);
        foreach (var note in Summarize(parts.SelectMany(p => p.Samples.Notes))) b.AddIssue(note, Prefix);
        return b;

        string? ThreadName(int tid)
        {
            foreach (var (set, _) in parts)
                if (set.ThreadNames.TryGetValue(tid, out var name)) return name;
            return null;
        }
    }

    /// <summary>The most notes of one kind a profile has: a note per thread can be thousands.</summary>
    internal const int MaxNotesPerKind = 10;

    /// <summary>
    /// The notes without repeats, at most <see cref="MaxNotesPerKind"/> of a kind and then how many more there are. The
    /// limit is per kind, so many notes of one kind never hide another (sampling that stopped early, behind the threads
    /// that could not be sampled).
    /// </summary>
    internal static IEnumerable<QualityIssue> Summarize(IEnumerable<QualityIssue> notes)
    {
        foreach (var kind in notes.DistinctBy(n => (n.Kind, n.Message)).GroupBy(n => n.Kind))
        {
            foreach (var note in kind.Take(MaxNotesPerKind)) yield return note;
            var rest = kind.Skip(MaxNotesPerKind).ToList();
            if (rest.Count > 0)
                yield return new QualityIssue(kind.Key, $"and {rest.Count} more of the kind {kind.Key}", degrades: rest.Exists(n => n.Degrades));
        }
    }

    /// <summary>
    /// arm64: the sampler appends the link register (x30), tagged. A leaf that saved no frame record (most small
    /// leaves, libc's syscall wrappers) still has its return address there, and the frame-record walk went
    /// from the leaf straight to its caller's caller. It is the caller when it is in neither the leaf (which
    /// then made calls of its own) nor the next frame (a leaf with a frame record, where x30 is that frame).
    /// </summary>
    private static ulong[] WithLeafCaller(ulong[] raw, Func<ulong, bool, ResolvedFrame> frame)
    {
        if (raw.Length == 0 || (raw[^1] & SampleSet.LinkRegisterTag) == 0) return raw;
        // In the kernel the leaf is the kernel frame: the user leaf (where it entered) is the one below.
        if (raw[0] == SampleSet.KernelFrame) return [SampleSet.KernelFrame, .. WithLeafCaller(raw[1..], frame)];
        var lr = raw[^1] & ~SampleSet.LinkRegisterTag;
        var stack = raw[..^1];
        if (stack.Length == 0) return stack;
        if (stack.Length > 1 && lr == stack[1]) return stack;
        var caller = frame(lr, true);
        if (caller is { Mapping: null, Unnamed: true } || caller.SystemName == frame(stack[0], false).SystemName) return stack;
        if (stack.Length > 1 && caller.SystemName == frame(stack[1], true).SystemName) return stack;
        return [stack[0], lr, .. stack[1..]];
    }

    // JIT code is in anonymous or memfd memory; ReadyToRun code in a .dll mapping has no IL maps in the trace.
    private static bool IsFileBacked(string file) =>
        file.StartsWith('/') && !file.StartsWith("/memfd:", StringComparison.Ordinal) && !file.EndsWith(" (deleted)", StringComparison.Ordinal);

    /// <summary>
    /// Brings back callers that a frame-pointer walk skips in .NET JIT code: a method compiled without a frame
    /// (optimized code may omit it) leaves its caller's frame pointer in place, and an OSR method (a long loop
    /// moved to optimized code while it runs) saves the frame pointer of its tier-0 version's caller. Either
    /// way the walk goes from the method to its caller's caller. The call instruction just before each return
    /// address says which method was called there; when that is not the frame below it, that method is the
    /// hidden frame and is put back, at its first byte. The tier-0 frame right above an OSR frame of the same
    /// method (the walk sees both) is dropped: it is one call, as the runtime's own stacks show it.
    /// </summary>
    private static ulong[] RepairHiddenCallers(ulong[] stack, Func<ulong, bool, ResolvedFrame> frame, Func<ulong, ulong?> callTarget,
        ref int repaired)
    {
        List<ulong>? result = null;
        for (var i = 0; i + 2 < stack.Length; i++)
        {
            var f = frame(stack[i], i > 0);
            if (f.Osr && frame(stack[i + 1], true).SystemName == f.SystemName)
            {
                stack = [.. stack[..(i + 1)], .. stack[(i + 2)..]];
                repaired++;
            }
        }
        for (var i = 0; i + 1 < stack.Length; i++)
        {
            result?.Add(stack[i]);
            if (callTarget(stack[i + 1]) is not { } start) continue;
            // A return address points after a call: one byte in is looked up as the method's first byte.
            var hidden = frame(start + 1, true);
            if (hidden.SystemName == frame(stack[i], i > 0).SystemName) continue;
            result ??= [.. stack[..(i + 1)]];
            result.Add(start + 1);
            repaired++;
        }
        if (result is null) return stack;
        result.Add(stack[^1]);
        return [.. result];
    }
}