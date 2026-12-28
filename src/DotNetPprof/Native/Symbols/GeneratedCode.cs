using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The names of code that is in no file with symbols, for the OSes where the runtime writes a jitdump (Linux, macOS):
/// blocks registered with <see cref="NativeCode.Register"/>, then the jitdump, then <c>/tmp/perf-&lt;pid&gt;.map</c>.
/// Read when the first address is looked up. What was read is added to <paramref name="notes"/>.
/// </summary>
internal sealed class GeneratedCode(string? perfMapPath, string? jitDumpPath, ICollection<string> notes)
{
    private readonly string _perfMapPath = perfMapPath ?? $"/tmp/perf-{Environment.ProcessId}.map";
    private SymbolTable? _methods;
    private RegisteredCode? _registered;

    /// <summary>The frame of an address inside generated code; <paramref name="mapping"/> is where the memory belongs to, if that is known.</summary>
    public bool TryResolve(ulong lookup, int epoch, CodeMapping? mapping, out ResolvedFrame frame)
    {
        Load();
        // Registered blocks first: they win over the perf map and the jitdump, and they know reused memory.
        if (_registered.TryFind(lookup, epoch, out var registered))
        {
            // Its code can be saved only while the memory still holds it.
            var current = _registered.IsCurrent(lookup, registered);
            frame = new ResolvedFrame(mapping, registered.Name, registered.Name,
                CodeStart: current ? registered.Start : 0, CodeEnd: current ? registered.End : 0, Replaced: !current);
            return true;
        }

        frame = default;
        if (!_methods.TryFind(lookup, out var generatedName, out var generatedStart, out var generatedEnd)) return false;
        frame = ClrNames.TryFormat(generatedName, out var function, out var systemName)
            ? new ResolvedFrame(mapping, function, systemName, generatedName.EndsWith("[OptimizedTier1OSR]", StringComparison.Ordinal),
                CodeStart: generatedStart, CodeEnd: generatedEnd)
            : new ResolvedFrame(mapping, generatedName, generatedName, CodeStart: generatedStart, CodeEnd: generatedEnd);
        return true;
    }

    // Code without a registration (the jitdump, the perf map) is not known to change.
    public bool StillRegistered(ulong start) =>
        _registered is null || !_registered.TryFind(start, NativeCode.LatestEpoch, out NativeCode.Region region) || NativeCode.IsLive(region);

    /// <summary><see cref="ISymbolizer.CallTarget"/></summary>
    public ulong? CallTarget(ulong returnAddress, int epoch = NativeCode.LatestEpoch)
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        if (arch is not (System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64))
            return null;
        Load();
        // Only calls made by generated code: native code is not decoded.
        if (returnAddress == 0) return null;
        if (_registered.TryFind(returnAddress - 1, epoch, out var caller))
        {
            // The memory has other code now: its calls say nothing about this stack.
            if (!_registered.IsCurrent(returnAddress - 1, caller)) return null;
        }
        else if (!_methods.TryFind(returnAddress - 1, out _, out _)) return null;
        var target = arch == System.Runtime.InteropServices.Architecture.X64 ? X64.CallTarget(returnAddress) : Arm64.CallTarget(returnAddress);
        if (target is not { } t) return null;

        // Through the runtime's stubs (precode, call counting) to the method.
        for (var hop = 0; hop < 4; hop++)
        {
            if (_methods.TryFind(t, out _, out var start)) return start;
            if (_registered.TryFind(t, epoch, out _, out start)) return start;
            var next = arch == System.Runtime.InteropServices.Architecture.X64 ? X64.StubTarget(t) : Arm64.StubTarget(t);
            if (next is not { } n) return null;
            t = n;
        }
        return null;
    }

    [MemberNotNull(nameof(_methods), nameof(_registered))]
    private void Load()
    {
        if (_methods is not null && _registered is not null) return;
        // The jitdump's names stay in its bytes; the perf map and the registered blocks come as strings.
        var dumped = jitDumpPath is not null && File.Exists(jitDumpPath) ? JitDump.Read(jitDumpPath) : null;
        if (dumped is not null) notes.Add($"{dumped.Count} names from the .NET jitdump");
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
