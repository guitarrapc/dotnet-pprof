using System.Globalization;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Resolves addresses of this process on Linux, in this order:
/// <list type="number">
/// <item>blocks registered with <see cref="NativeCode.Register"/> (a JIT of the app, memfd code);</item>
/// <item><c>/tmp/perf-&lt;pid&gt;.map</c> (written by other code generators, or by .NET with DOTNET_PerfMapEnabled=1);</item>
/// <item>the ELF symbols of the mapped file, or of its separate debug file (NativeAOT's <c>.dbg</c>).</item>
/// </list>
/// What is left keeps its address and gets the name of its mapping, such as <c>[memfd:bbjit]</c>.
/// </summary>
internal sealed class LinuxSymbolizer : ISymbolizer
{
    private readonly Dictionary<(ulong Start, ulong Limit, ulong Offset, string File), CodeMapping> _seen = new();
    private readonly List<CodeMapping> _ordered = []; // newest last: a later mapping at the same place wins
    private readonly Dictionary<string, ElfFile?> _elf = new();
    private readonly Dictionary<string, ElfFile?> _debug = new();
    private readonly HashSet<CodeMapping> _used = [];
    private readonly HashSet<string> _notes = [];
    private readonly string _perfMapPath;
    private readonly string? _exe = MainExecutable();
    private SymbolTable? _generated;

    // NativeAOT code is in the executable: only its symbols get C#-like names.
    internal static string? MainExecutable()
    {
        try { return Environment.ProcessPath is { } p ? Path.GetFullPath(p) : null; }
        catch (Exception) { return null; }
    }

    public LinuxSymbolizer(string? perfMapPath = null)
    {
        _perfMapPath = perfMapPath ?? $"/tmp/perf-{Environment.ProcessId}.map";
    }

    public IReadOnlyCollection<CodeMapping> Mappings => _used;
    public IEnumerable<string> Notes => _notes;

    public void Snapshot()
    {
        string[] lines;
        try { lines = File.ReadAllLines("/proc/self/maps"); }
        catch (IOException) { return; }
        foreach (var line in lines)
        {
            if (ParseMapsLine(line) is not { } m) continue;
            var key = (m.Start, m.Limit, m.FileOffset, m.File);
            if (_seen.ContainsKey(key)) continue;
            _seen[key] = m;
            _ordered.Add(m);
        }
    }

    /// <summary>Parses one line of /proc/pid/maps; returns only executable mappings.</summary>
    internal static CodeMapping? ParseMapsLine(string line)
    {
        // 7f0c1a000000-7f0c1a021000 r-xp 00000000 00:01 1234   /memfd:bbjit (deleted)
        var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[1].Length < 3 || parts[1][2] != 'x') return null;
        var range = parts[0].Split('-');
        if (range.Length != 2) return null;
        if (!ulong.TryParse(range[0], NumberStyles.HexNumber, null, out var start) ||
            !ulong.TryParse(range[1], NumberStyles.HexNumber, null, out var limit) ||
            !ulong.TryParse(parts[2], NumberStyles.HexNumber, null, out var offset)) return null;
        var path = parts.Length == 6 ? parts[5].Trim() : "";
        return new CodeMapping
        {
            Start = start,
            Limit = limit,
            FileOffset = offset,
            File = path.Length == 0 ? "[anon]" : path,
        };
    }

    public ResolvedFrame Resolve(ulong address, bool returnAddress)
    {
        var lookup = returnAddress && address > 0 ? address - 1 : address;
        _generated ??= LoadGenerated();

        var mapping = FindMapping(lookup);
        if (mapping is not null) _used.Add(mapping);

        if (_generated.TryFind(lookup, out var generatedName, out _))
            return new ResolvedFrame(mapping, generatedName, generatedName);

        if (mapping is null)
            return new ResolvedFrame(null, $"0x{address:x}", $"0x{address:x}");

        if (IsFile(mapping.File) && Elf(mapping.File) is { } elf)
        {
            mapping.BuildId ??= elf.BuildId;
            if (elf.TryToSymbolAddress(lookup, mapping.Start, mapping.FileOffset, out var symbolAddress))
            {
                var symbols = SymbolsFor(elf);
                if (symbols.TryFind(symbolAddress, out var raw, out _))
                    return new ResolvedFrame(mapping, mapping.File == _exe ? NameFormatter.Format(raw) : raw, raw);
            }
        }
        var label = MappingLabel(mapping.File);
        return new ResolvedFrame(mapping, label, label);
    }

    private CodeMapping? FindMapping(ulong address)
    {
        for (var i = _ordered.Count - 1; i >= 0; i--)
        {
            var m = _ordered[i];
            if (address >= m.Start && address < m.Limit) return m;
        }
        return null;
    }

    private SymbolTable LoadGenerated()
    {
        var entries = new List<(ulong, ulong, string)>();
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
                        entries.Add((start, size, parts[2]));
                        count++;
                    }
                }
                _notes.Add($"{count} names from {_perfMapPath}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var registered = NativeCode.Snapshot();
        if (registered.Count > 0) _notes.Add($"{registered.Count} names from NativeCode.Register");
        entries.AddRange(registered); // registered last: they win over the perf map at the same start
        return new SymbolTable(entries);
    }

    private ElfFile? Elf(string path)
    {
        if (!_elf.TryGetValue(path, out var elf))
            _elf[path] = elf = ElfFile.TryRead(path);
        return elf;
    }

    /// <summary>The symbols of the file, or of its separate debug file when the file itself is stripped.</summary>
    private SymbolTable SymbolsFor(ElfFile elf)
    {
        if (elf.HasFullSymbols) return elf.Symbols;
        if (!_debug.TryGetValue(elf.Path, out var debug))
        {
            debug = DebugCandidates(elf).Select(ElfFile.TryRead)
                .FirstOrDefault(d => d is { HasFullSymbols: true } && (d.BuildId is null || elf.BuildId is null || d.BuildId == elf.BuildId));
            _debug[elf.Path] = debug;
            if (debug is null && LooksLikeApp(elf.Path))
                _notes.Add($"no symbols for {Path.GetFileName(elf.Path)}: keep the .dbg file next to it (NativeAOT StripSymbols) or publish with -p:StripSymbols=false");
        }
        return debug?.Symbols ?? elf.Symbols;
    }

    private static IEnumerable<string> DebugCandidates(ElfFile elf)
    {
        var dir = Path.GetDirectoryName(elf.Path) ?? "/";
        if (elf.DebugLink is { Length: > 0 } link)
        {
            yield return Path.Combine(dir, link);
            yield return Path.Combine(dir, ".debug", link);
            yield return Path.Combine("/usr/lib/debug", dir.TrimStart('/'), link);
        }
        yield return elf.Path + ".dbg";
        if (elf.BuildId is { Length: > 2 } id)
            yield return $"/usr/lib/debug/.build-id/{id[..2]}/{id[2..]}.debug";
    }

    // System libraries are usually stripped; only the app's own binary is worth a note.
    private static bool LooksLikeApp(string path) =>
        !path.StartsWith("/usr/", StringComparison.Ordinal) && !path.StartsWith("/lib", StringComparison.Ordinal);

    private static bool IsFile(string path) =>
        path.StartsWith('/') && !path.StartsWith("/memfd:", StringComparison.Ordinal) && !path.EndsWith(" (deleted)", StringComparison.Ordinal);

    /// <summary>A function name for an address without a symbol: <c>[memfd:bbjit]</c>, <c>[anon]</c>, <c>[libfoo.so]</c>.</summary>
    internal static string MappingLabel(string file)
    {
        var name = file.EndsWith(" (deleted)", StringComparison.Ordinal) ? file[..^" (deleted)".Length] : file;
        if (name.StartsWith('[')) return name;
        if (name.StartsWith("/memfd:", StringComparison.Ordinal)) return $"[{name[1..]}]";
        return $"[{Path.GetFileName(name)}]";
    }
}
