using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The names of code that is in no file with symbols, for the OSes where the runtime writes a jitdump (Linux, macOS):
/// blocks registered with <see cref="NativeCode.Register"/>, then the jitdump, then <c>/tmp/perf-&lt;pid&gt;.map</c>.
/// Read when the first address is looked up. What was read is added to <paramref name="notes"/>.
/// </summary>
internal sealed class GeneratedCode(string? perfMapPath, string? jitDumpPath, ICollection<string> notes, JitCodeHistory? jitCode = null)
{
    private readonly string _perfMapPath = perfMapPath ?? $"/tmp/perf-{Environment.ProcessId}.map";
    private SymbolTable? _methods;
    private RegisteredCode? _registered;
    private RegisteredCode? _reused; // the methods that shared memory one after the other

    /// <summary>The frame of an address inside generated code; <paramref name="mapping"/> is where the memory belongs to, if that is known.</summary>
    public bool TryResolve(ulong lookup, long epoch, CodeMapping? mapping, out ResolvedFrame frame)
    {
        Load();
        // Registered blocks first: they win over the perf map and the jitdump, and they know reused memory.
        if (_registered.TryFind(lookup, CodeEpoch.Registered(epoch), out NativeCode.Region registered))
        {
            frame = new ResolvedFrame(mapping, registered.Name, registered.Name);
            return true;
        }

        frame = default;
        var reused = _reused.TryFind(lookup, CodeEpoch.Jit(epoch), out var generatedName, out _);
        if (!reused && !_methods.TryFind(lookup, out generatedName, out _)) return false;
        frame = ClrNames.TryFormat(generatedName, out var function, out var systemName)
            ? new ResolvedFrame(mapping, function, systemName, generatedName.EndsWith("[OptimizedTier1OSR]", StringComparison.Ordinal), Reused: reused)
            : new ResolvedFrame(mapping, generatedName, generatedName, Reused: reused);
        return true;
    }

    /// <summary><see cref="ISymbolizer.CallTarget"/></summary>
    public ulong? CallTarget(ulong returnAddress, long epoch = CodeEpoch.Latest)
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        if (arch is not (System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64))
            return null;
        Load();
        // Only calls made by generated code: native code is not decoded.
        if (returnAddress == 0) return null;
        if (_registered.TryFind(returnAddress - 1, CodeEpoch.Registered(epoch), out var caller))
        {
            // The memory has other code now: its calls say nothing about this stack.
            if (!_registered.IsCurrent(returnAddress - 1, caller)) return null;
        }
        else if (_reused.TryFind(returnAddress - 1, CodeEpoch.Jit(epoch), out NativeCode.Region method))
        {
            if (!method.Live) return null;
        }
        else if (!_methods.TryFind(returnAddress - 1, out _, out _)) return null;
        var target = arch == System.Runtime.InteropServices.Architecture.X64 ? X64.CallTarget(returnAddress) : Arm64.CallTarget(returnAddress);
        if (target is not { } t) return null;

        // Through the runtime's stubs (precode, call counting) to the method.
        for (var hop = 0; hop < 4; hop++)
        {
            if (_reused.TryFind(t, CodeEpoch.Jit(epoch), out NativeCode.Region callee)) return callee.Live ? callee.Start : null;
            if (_methods.TryFind(t, out _, out var start)) return start;
            if (_registered.TryFind(t, CodeEpoch.Registered(epoch), out _, out start)) return start;
            var next = arch == System.Runtime.InteropServices.Architecture.X64 ? X64.StubTarget(t) : Arm64.StubTarget(t);
            if (next is not { } n) return null;
            t = n;
        }
        return null;
    }

    [MemberNotNull(nameof(_methods), nameof(_registered), nameof(_reused))]
    private void Load()
    {
        if (_methods is not null && _registered is not null && _reused is not null) return;
        // The jitdump's names stay in its bytes; the perf map and the registered blocks come as strings.
        var dumped = jitDumpPath is not null && File.Exists(jitDumpPath) ? JitDump.Read(jitDumpPath) : null;
        if (dumped is not null) notes.Add($"{dumped.Count} names from the .NET jitdump");
        // Methods that had the same memory one after the other are found by their time, the others by their address alone.
        var reused = new List<NativeCode.Region>();
        if (dumped is not null && jitCode is not null)
        {
            jitCode.Update();
            for (var i = 0; i < dumped.Count; i++)
                if (jitCode.SpanOf(dumped.NameOffsets[i]) is { } span)
                    reused.Add(new NativeCode.Region(dumped.Starts[i], dumped.Starts[i] + dumped.Sizes[i], dumped.Name(i), span.From, span.Until));
            if (reused.Count > 0)
            {
                // TEMPORARY: what shares memory on macOS?
                var pairs = reused.OrderBy(r => r.Start).ThenBy(r => r.From).ToList();
                var kinds = new Dictionary<string, int>();
                foreach (var r in reused.Where(r => r.Name.Contains("Hash") && r.Name.Contains("Work")))
                    foreach (var o in reused.Where(o => o.Start < r.End && r.Start < o.End)) notes.Add($"DIAG hash {r.Name} {r.Start:x}+{r.End - r.Start} [{r.From},{r.Until}) with {o.Name} {o.Start:x}+{o.End - o.Start} [{o.From},{o.Until})");
                for (var i = 0; i + 1 < pairs.Count; i++)
                    if (pairs[i + 1].Start < pairs[i].End)
                    {
                        var k = $"sameStart={pairs[i].Start == pairs[i + 1].Start} sameSize={pairs[i].End - pairs[i].Start == pairs[i + 1].End - pairs[i + 1].Start} sameName={pairs[i].Name == pairs[i + 1].Name}";
                        kinds[k] = kinds.GetValueOrDefault(k) + 1;
                        if (kinds[k] <= 6) notes.Add($"DIAG {k}: {pairs[i]} | {pairs[i + 1]}");
                    }
                foreach (var (k, n) in kinds) notes.Add($"DIAG {n} x {k}");
                dumped.RemoveAll(offset => jitCode.SpanOf(offset) is not null);
                notes.Add($"{reused.Count} .NET methods and stubs shared their memory with an earlier or later one (collected code): each sample has the name from its time");
            }
        }
        _reused = new RegisteredCode(reused);
        var starts = dumped?.Starts ?? [];
        var sizes = dumped?.Sizes ?? [];
        var offsets = dumped?.NameOffsets ?? [];
        var names = new List<string?>(starts.Count);
        names.AddRange(Enumerable.Repeat<string?>(null, starts.Count));
        void Add(ulong start, ulong size, string name)
        {
            starts.Add(start);
            sizes.Add(size);
            offsets.Add(0);
            names.Add(name);
        }
        try
        {
            if (File.Exists(_perfMapPath))
            {
                var count = 0;
                foreach (var line in File.ReadLines(_perfMapPath))
                {
                    // START SIZE name   (hex, hex, the rest is the name)
                    var parts = line.Split(' ', 3);
                    if (parts.Length == 3 &&
                        ulong.TryParse(parts[0].Replace("0x", ""), NumberStyles.HexNumber, null, out var start) &&
                        ulong.TryParse(parts[1].Replace("0x", ""), NumberStyles.HexNumber, null, out var size))
                    {
                        Add(start, size, parts[2]);
                        count++;
                    }
                }
                notes.Add($"{count} names from {_perfMapPath}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        _registered = new RegisteredCode(NativeCode.Snapshot());
        if (_registered.Count > 0) notes.Add($"{_registered.Count} names from NativeCode.Register");
        _methods = new SymbolTable(starts, sizes, offsets, dumped?.Data ?? [], names);
    }
}
