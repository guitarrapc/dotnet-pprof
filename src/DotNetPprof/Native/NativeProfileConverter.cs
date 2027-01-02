using System.Reflection;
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
        string countType = "samples", SourceLines? lines = null, ProfileSource source = ProfileSource.Os) =>
        Convert([(samples, null)], symbols, valueType, comment, countType, lines, source);

    /// <summary>
    /// One profile of several sample sets, for example the on-CPU and off-CPU halves of the wall profile.
    /// A set with a state gets the label <c>thread_state</c> on its samples. The period is the first set's.
    /// </summary>
    public static ProfileBuilder Convert(IReadOnlyList<(SampleSet Samples, string? State)> parts, ISymbolizer symbols, string valueType,
        string comment, string countType = "samples", SourceLines? lines = null,
        ProfileSource source = ProfileSource.Os)
    {
        const string Prefix = "dotnet-pprof native: ";
        var samples = parts[0].Samples;
        var b = new ProfileBuilder()
            .WithQuality(source)
            .AddSampleType(countType, "count")
            .AddSampleType(valueType, "nanoseconds")
            .SetPeriod(valueType, "nanoseconds", samples.PeriodNanos)
            .AddComment(comment);

        // Resolve first, so the symbolizer knows every mapping before the locations point to them.
        // Per epoch: reused code memory has another name in each (JitCodeHistory).
        var frames = new Dictionary<(ulong Address, bool Return, int Epoch), ResolvedFrame>();
        ResolvedFrame FrameAt(ulong address, bool returnAddress, int epoch)
        {
            var key = (address, returnAddress, epoch);
            if (!frames.TryGetValue(key, out var frame)) frames[key] = frame = symbols.Resolve(address, returnAddress, epoch);
            return frame;
        }
        var stacks = new List<(int Tid, int Epoch, ulong[] Stack, long Count, long Value, string? State)>();
        var repaired = 0;
        long callerless = 0;
        var main = symbols.MainMapping;
        var targets = new Dictionary<(ulong, long), ulong?>();
        ulong? CallTargetAt(ulong returnAddress, int epoch)
        {
            if (!targets.TryGetValue((returnAddress, epoch), out var target)) targets[(returnAddress, epoch)] = target = symbols.CallTarget(returnAddress, epoch);
            return target;
        }
        var runtimeCalls = new Dictionary<(ulong, long), bool>();
        bool CallsRuntimeAt(ulong returnAddress, int epoch)
        {
            if (!runtimeCalls.TryGetValue((returnAddress, epoch), out var calls)) runtimeCalls[(returnAddress, epoch)] = calls = symbols.CallsRuntime(returnAddress, epoch);
            return calls;
        }
        foreach (var (set, state) in parts)
        {
            foreach (var (tid, epoch, raw, count, value) in set.Stacks)
            {
                ResolvedFrame Frame(ulong address, bool returnAddress) => FrameAt(address, returnAddress, epoch);
                var stack = WithLeafCaller(WithOsrCallers(raw, Frame, ref repaired, out var complete), Frame);
                for (var i = 0; i < stack.Length; i++) Frame(stack[i], i > 0);
                stack = RepairHiddenCallers(stack, Frame, address => CallTargetAt(address, epoch), address => CallsRuntimeAt(address, epoch), complete, set.OsrStepsOverItsCaller, ref repaired, out var callerMissing);
                if (callerMissing) callerless += value;
                stack = RuntimeFrames.Remove(stack, Frame, main);
                for (var i = 0; i < stack.Length; i++) Frame(stack[i], i > 0);
                stacks.Add((tid, epoch, stack, count, value, state));
            }
        }

        // pprof takes the first mapping as the main binary, for "File:" and the name it saves a fetched profile under:
        // the executable, also when no sample is in it (a web app's main thread only waits), then by address.
        var mappingIds = new Dictionary<CodeMapping, ulong>();
        if (main is not null) mappingIds[main] = b.AddMapping(main.Start, main.Limit, main.FileOffset, main.File, main.BuildId);
        foreach (var m in symbols.Mappings.Where(m => m != main).OrderBy(m => m.File == main?.File ? 0 : 1).ThenBy(m => m.Start))
            mappingIds[m] = b.AddMapping(m.Start, m.Limit, m.FileOffset, m.File, m.BuildId);

        // Under JIT, JIT code gets its source line from the JIT's events.
        var locations = new Dictionary<(ulong Address, bool Return, string Function, ulong Mapping), ulong>();
        ulong LocationOf(ulong address, bool returnAddress, int epoch)
        {
            var frame = frames[(address, returnAddress, epoch)];
            SourceLines.Frame source = default;
            if (frame.Reused) { } // the trace's methods have no times: the line could be another method's
            else if (lines is not null && frame.Mapping is null) source = lines.Get(address, returnAddress);
            else if (lines is not null && frame.Mapping is { } jm)
                source = lines.Get(address, returnAddress,
                    jm.LoadedImage ? (jm.File, jm.Start, null) : IsFileBacked(jm.File) ? (jm.File, jm.Start, jm.FileOffset) : null); // file backed: ReadyToRun code
            var mappingId = frame.Mapping is { } m ? mappingIds[m] : 0;
            if (locations.TryGetValue((address, returnAddress, frame.Function, mappingId), out var id)) return id;
            if (source.File is null && frame.SourceFile is not null) source = new SourceLines.Frame(frame.SourceFile, frame.SourceLine);
            id = b.AddressLocation(mappingId, address, frame.Function, frame.SystemName, source.File ?? frame.Mapping?.File ?? "", source.Line);
            locations[(address, returnAddress, frame.Function, mappingId)] = id;
            return id;
        }

        long uncertain = 0, all = 0;
        foreach (var (tid, epoch, stack, count, value, state) in stacks)
        {
            var ids = new ulong[stack.Length];
            var reused = false;
            for (var i = 0; i < stack.Length; i++)
            {
                ids[i] = LocationOf(stack[i], i > 0, epoch);
                // Not the marker frames ([truncated], [kernel]): they say what is known, or have an issue of their own.
                if (stack[i] is SampleSet.KernelFrame or SampleSet.TruncatedFrame or SampleSet.UnsampledKernelFrame or SampleSet.WithoutSampleFrame) continue;
                var frame = frames[(stack[i], i > 0, epoch)];
                reused |= frame.Reused;
                b.Names.Count(!frame.Unnamed ? null : frame.Mapping is null ? "unknown addresses" : frame.Function, count);
            }
            if (reused) uncertain += value;
            all += value;
            var labels = new List<(string Key, string? Str, long Num)> { ("thread", null, tid) };
            if (ThreadName(tid) is { } name) labels.Add(("thread_name", name, 0));
            if (state is not null) labels.Add(("thread_state", state, 0));
            b.AddSample(ids, [count, value], labels);
        }
        if (repaired > 0)
            b.AddComment($"dotnet-pprof native: {repaired} stacks fixed where the frame-pointer walk skips or doubles a .NET frame (OSR or frameless methods)");

        var quality = b.Quality!;
        quality.Samples = parts.Sum(p => p.Samples.Samples);
        b.AddComment($"{Prefix}samples={quality.Samples} lost={parts.Sum(p => p.Samples.Lost)} " +
            $"({parts.Max(p => p.Samples.LossRatio):P2} of the records) discarded={parts.Sum(p => p.Samples.Discarded)} throttled={parts.Sum(p => p.Samples.Throttled)}" +
            (parts.Max(p => p.Samples.StackBytes) is var stackBytes and > 0 ? $" stack-bytes={stackBytes}" : ""));
        // The texts below are about perf_event and its settings; the source of another OS puts its own into the notes.
        var perf = source == ProfileSource.Os && !OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows();
        if (source == ProfileSource.Os)
        {
            quality.LossRatio = parts.Max(p => Math.Max(p.Samples.LossRatio, p.Samples.DiscardedRatio));
            if (perf && parts.Sum(p => p.Samples.Lost + p.Samples.Discarded) > 0)
                b.AddIssue(QualityIssueKind.RecordsLost,
                    $"the kernel dropped {parts.Max(p => p.Samples.LossRatio):P2} of the records and {parts.Max(p => p.Samples.DiscardedRatio):P2} of the off-CPU intervals " +
                    "are left out (the reader could not keep up): the values are low by about as much", degrades: true, Prefix);
        }
        // A throttled sampler took no samples for a while, and how many it missed is not known: the values are low.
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
        if (callerless > all / 100.0)
            b.AddIssue(QualityIssueKind.StacksTruncated, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{100.0 * callerless / all:0} % of the time is in methods with a long loop whose direct caller is not in the stack ") +
                "(the runtime moved the loop to optimized code while it ran): the method and its time are right, but it shows under its caller's caller, or with no caller at all" +
                (parts.Select(p => p.Samples.NoStackBytes).FirstOrDefault(reason => reason is not null) is { } reason ? $". The sampler could not take the part of each stack that tells the caller: {reason} " +
                    "It takes 1 MB of locked memory per CPU beside the buffers of the recording (ulimit -l, systemd LimitMEMLOCK, docker --ulimit memlock=-1)" : ""),
                degrades: false, Prefix);
        // Where the names come with the times of their code (the jitdump, JitCodeHistory) every sample has the right one.
        if (OperatingSystem.IsWindows() && uncertain > all / 100)
            b.AddIssue(QualityIssueKind.CodeMemoryReused, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{100.0 * uncertain / all:0} % of the time is of stacks with code at an address that held more than one generated method during the recording ") +
                "(dynamic methods or assemblies that were collected): such a frame has the name of the last of them, which can be the wrong one", degrades: true, Prefix);
        // Linux reads the code of this process for the callers the frame-pointer walk skips.
        if (OperatingSystem.IsLinux() && Sampling.Linux.LinuxInterop.ReadMemoryErrno is var errno and not 0)
            b.AddIssue(QualityIssueKind.CodeNotReadable,
                $"this process may not read its own memory (process_vm_readv: {(errno == 1 ? "EPERM" : "errno " + errno)}; a seccomp profile or a sandbox " +
                "refuses it): callers that the frame-pointer walk skips are not put back. " +
                "Allow process_vm_readv for the app (Docker: a seccomp profile that permits it) to have them", degrades: false, Prefix);
        b.Names.AddTo(b, UnnamedReason(OperatingSystem.IsWindows()), degrades: false, Prefix);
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

    internal static string UnnamedReason(bool windows) => windows
        ? "they show as their library, because dotnet-pprof does not read the symbols of native libraries on Windows (debug symbols change nothing), " +
          "or as [generated code], where the runtime named no method (its own helpers, code that a library generates)"
        : "they show as their library or memory area, because it has no symbols for them (native libraries: install their debug symbols; " +
          "generated code: write its names to /tmp/perf-<pid>.map)";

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

    /// <summary>
    /// The sampler appends the callers that it read from the stack (<see cref="SampleSet.OsrCaller"/>): each is the caller of
    /// the tier-0 code in the frame it names, which the walk stepped over. It goes above that frame. Where the frame below is
    /// the optimized code of the same method (OSR), the two are one call, and the caller takes the place of the tier-0 frame.
    /// <paramref name="complete"/> has the bit of each frame that has its caller above it now.
    /// </summary>
    /// <remarks>
    /// The optimized code is not always there: what the loop calls can have no frame of its own, and then the walk goes from
    /// there straight to the tier-0 frame. The sampler has checked the frames on the stack; it could not see names.
    /// </remarks>
    internal static ulong[] WithOsrCallers(ulong[] raw, Func<ulong, bool, ResolvedFrame> frame, ref int repaired, out ulong complete)
    {
        complete = 0;
        var end = raw.Length;
        while (end > 0 && SampleSet.IsOsrCaller(raw[end - 1], out _, out _)) end--;
        if (end == raw.Length) return raw;
        var stack = new List<ulong>(raw.Length);
        for (var i = 0; i < end; i++)
        {
            ulong caller = 0;
            foreach (var word in raw.AsSpan(end))
                if (SampleSet.IsOsrCaller(word, out var at, out var found) && at == i) caller = found;
            var tier0 = i > 0 && caller != 0 ? frame(raw[i], true) : default;
            if (i == 0 || caller == 0 || tier0.Unnamed || frame(caller, true).Unnamed)
            {
                stack.Add(raw[i]);
                continue;
            }
            // What is below it now: the frame before it can have made way for its own caller (a loop in a loop).
            var below = frame(stack[^1], stack.Count > 1);
            if (!(below.Osr && below.SystemName == tier0.SystemName)) stack.Add(raw[i]);
            if (stack.Count <= 64) complete |= 1UL << (stack.Count - 1);
            stack.Add(caller);
            repaired++;
        }
        return [.. stack];
    }

    // JIT code is in anonymous or memfd memory; ReadyToRun code in a .dll mapping has no IL maps in the trace.
    private static bool IsFileBacked(string file) =>
        file.StartsWith('/') && !file.StartsWith("/memfd:", StringComparison.Ordinal) && !file.EndsWith(" (deleted)", StringComparison.Ordinal);

    private static readonly string? EntryPoint =
        Assembly.GetEntryAssembly()?.EntryPoint is { DeclaringType: { } type } main ? $"{type.FullName}.{main.Name}" : null;

    /// <summary>
    /// Brings back callers that a frame-pointer walk skips in .NET JIT code: a method compiled without a frame
    /// (optimized code may omit it) leaves its caller's frame pointer in place, and an OSR method (a long loop
    /// moved to optimized code while it runs) saves the frame pointer of its tier-0 version's caller. Either
    /// way the walk goes from the method to its caller's caller. The call instruction just before each return
    /// address says which method was called there; when that is not the frame below it, that method is the
    /// hidden frame and is put back, at its first byte.
    /// </summary>
    /// <remarks>
    /// With <paramref name="osrStepsOverItsCaller"/> (<see cref="SampleSet.OsrStepsOverItsCaller"/>) the walk shows a method
    /// whose loop runs in optimized code (OSR) in one of two ways. Its optimized code and right above it its tier-0 code:
    /// one call, so the tier-0 frame is dropped, as the runtime's own stacks show it. Or the tier-0 code alone, where what
    /// the loop calls has no frame of its own: it is told by its call into the runtime (the patchpoint) with generated code
    /// right below, where a call into the runtime has the runtime below. Either way exactly one frame is skipped above it,
    /// the caller, so what was called from the next frame is that caller also when it is the same method: a recursion. Where
    /// nothing tells it, <paramref name="callerMissing"/> does. Not where the caller is there already (<paramref name="complete"/>).
    /// </remarks>
    private static ulong[] RepairHiddenCallers(ulong[] stack, Func<ulong, bool, ResolvedFrame> frame, Func<ulong, ulong?> callTarget, Func<ulong, bool> callsRuntime,
        ulong complete, bool osrStepsOverItsCaller, ref int repaired, out bool callerMissing)
    {
        List<ulong>? result = null; // only for a stack that changes
        callerMissing = false;
        for (var i = 0; i < stack.Length; i++)
        {
            result?.Add(stack[i]);
            var f = frame(stack[i], i > 0);
            var open = osrStepsOverItsCaller && (i >= 64 || (complete >> i & 1) == 0);
            var twice = open && f.Osr && i + 1 < stack.Length && frame(stack[i + 1], true).SystemName == f.SystemName;
            var alone = open && !twice && i > 0 && f.Generated && frame(stack[i - 1], i > 1).Generated && callsRuntime(stack[i]);
            if (twice)
            {
                result ??= [.. stack[..(i + 1)]];
                i++;
                repaired++;
            }
            // A return address points after a call: one byte in is looked up as the method's first byte.
            var found = false;
            if (i + 1 < stack.Length && callTarget(stack[i + 1]) is { } start)
            {
                var hidden = frame(start + 1, true);
                found = !hidden.Unnamed && !RuntimeFrames.IsStub(hidden);
                if (twice || alone || hidden.SystemName != f.SystemName)
                {
                    result ??= [.. stack[..(i + 1)]];
                    result.Add(start + 1);
                    repaired++;
                }
            }
            if (!(twice || alone) || found || f.Function == EntryPoint) continue; // Main is called by the runtime: no caller of the app's is missing there
            // A loop in a loop: the caller that was stepped over is the optimized code of the outer loop's method, whose
            // tier-0 code is the next frame. That is the same call, so no method is missing.
            callerMissing |= !(i + 1 < stack.Length && frame(stack[i + 1], true).Generated && callsRuntime(stack[i + 1]));
        }
        return result is null ? stack : [.. result];
    }
}
