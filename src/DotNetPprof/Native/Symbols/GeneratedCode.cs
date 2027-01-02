using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The names of code that is in no file with symbols, for the OSes where the runtime writes a jitdump (Linux, macOS):
/// the jitdump and <c>/tmp/perf-&lt;pid&gt;.map</c>, which an app that generates code can write itself.
/// Read when the first address is looked up. What was read is added to <paramref name="notes"/>.
/// </summary>
internal sealed class GeneratedCode(string? perfMapPath, string? jitDumpPath, ICollection<string> notes, JitCodeHistory? jitCode = null)
{
    private readonly string _perfMapPath = perfMapPath ?? $"/tmp/perf-{Environment.ProcessId}.map";
    private SymbolTable? _methods;
    private ReusedCode? _reused; // the methods that shared memory one after the other

    /// <summary>The frame of an address inside generated code; <paramref name="mapping"/> is where the memory belongs to, if that is known.</summary>
    public bool TryResolve(ulong lookup, int epoch, CodeMapping? mapping, out ResolvedFrame frame)
    {
        Load();
        frame = default;
        var reused = _reused.TryFind(lookup, epoch, out var method);
        var generatedName = method.Name;
        if (!reused && !_methods.TryFind(lookup, out generatedName, out _)) return false;
        frame = ClrNames.TryFormat(generatedName, out var function, out var systemName)
            ? new ResolvedFrame(mapping, function, systemName, generatedName.EndsWith("[OptimizedTier1OSR]", StringComparison.Ordinal), Reused: reused, Generated: true)
            : new ResolvedFrame(mapping, generatedName, generatedName, Reused: reused, Generated: true);
        return true;
    }

    /// <summary><see cref="ISymbolizer.CallTarget"/></summary>
    public ulong? CallTarget(ulong returnAddress, int epoch = JitCodeHistory.LatestEpoch)
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        if (arch is not (System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64))
            return null;
        Load();
        // Only calls made by generated code: native code is not decoded.
        if (returnAddress == 0) return null;
        if (_reused.TryFind(returnAddress - 1, epoch, out var caller))
        {
            // The memory has other code now: its calls say nothing about this stack.
            if (!caller.Live) return null;
        }
        else if (!_methods.TryFind(returnAddress - 1, out _, out _)) return null;
        var target = arch == System.Runtime.InteropServices.Architecture.X64 ? X64.CallTarget(returnAddress) : Arm64.CallTarget(returnAddress);
        if (target is not { } t) return null;

        // Through the runtime's stubs (precode, call counting) to the method.
        for (var hop = 0; hop < 4; hop++)
        {
            if (_reused.TryFind(t, epoch, out var callee)) return callee.Live ? callee.Start : null;
            if (_methods.TryFind(t, out _, out var start)) return start;
            var next = arch == System.Runtime.InteropServices.Architecture.X64 ? X64.StubTarget(t) : Arm64.StubTarget(t);
            if (next is not { } n) return null;
            t = n;
        }
        return null;
    }

    /// <summary><see cref="ISymbolizer.CallsRuntime"/></summary>
    public bool CallsRuntime(ulong returnAddress, int epoch = JitCodeHistory.LatestEpoch)
    {
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 || returnAddress == 0) return false;
        Load();
        // As for CallTarget: only the code that was there then.
        if (_reused.TryFind(returnAddress - 1, epoch, out var caller) ? !caller.Live : !_methods.TryFind(returnAddress - 1, out _, out _)) return false;
        return X64.CallsRuntime(returnAddress, throughStubs: false);
    }

    [MemberNotNull(nameof(_methods), nameof(_reused))]
    private void Load()
    {
        if (_methods is not null && _reused is not null) return;
        // The jitdump's names stay in its bytes; those of the perf map come as strings.
        var dumped = jitDumpPath is not null && File.Exists(jitDumpPath) ? JitDump.Read(jitDumpPath) : null;
        if (dumped is not null) notes.Add($"{dumped.Count} names from the .NET jitdump");
        // Methods that had the same memory one after the other are found by their time, the others by their address alone.
        var reused = new List<ReusedCode.Region>();
        if (dumped is not null && jitCode is not null)
        {
            jitCode.Update();
            for (var i = 0; i < dumped.Count; i++)
                if (jitCode.SpanOf(dumped.NameOffsets[i]) is { } span)
                    reused.Add(new ReusedCode.Region(dumped.Starts[i], dumped.Starts[i] + dumped.Sizes[i], dumped.Name(i), span.From, span.Until));
            if (reused.Count > 0)
            {
                dumped.RemoveAll(offset => jitCode.SpanOf(offset) is not null);
                notes.Add($"{reused.Count} .NET methods and stubs shared their memory with an earlier or later one (collected code): each sample has the name from its time");
            }
        }
        _reused = new ReusedCode(reused);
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
            // A perf map is written by the app (or another code generator) as us. One at this predictable path owned by
            // another user on a shared host was planted with false names: read it only when it is ours.
            if (File.Exists(_perfMapPath) && PerfMapOwnedByUs())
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

        _methods = new SymbolTable(starts, sizes, offsets, dumped?.Data ?? [], names);
    }

    private bool PerfMapOwnedByUs()
    {
        if (OperatingSystem.IsWindows()) return true;
        if (!FileOwner.MayOpen(_perfMapPath!)) return false; // before the open: a FIFO of another user would block it
        try
        {
            using var handle = File.OpenHandle(_perfMapPath);
            return FileOwner.OwnedByCurrentUser(handle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
