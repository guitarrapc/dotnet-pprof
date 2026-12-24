namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Resolves addresses of this process on Linux, in this order:
/// <list type="number">
/// <item>blocks registered with <see cref="NativeCode.Register"/> (a JIT of the app, memfd code);</item>
/// <item>the .NET runtime's jitdump under JIT (JIT and ReadyToRun methods, see <see cref="ClrCodeMap"/>);</item>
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
    private readonly Dictionary<string, DwarfLines> _lines = new();
    private readonly HashSet<CodeMapping> _used = [];
    private readonly HashSet<string> _notes = [];
    private readonly string? _exe = MainExecutable();
    private readonly GeneratedCode _generated;

    // NativeAOT code is in the executable: only its symbols get C#-like names.
    internal static string? MainExecutable()
    {
        try { return Environment.ProcessPath is { } p ? Path.GetFullPath(p) : null; }
        catch (Exception) { return null; }
    }

    public LinuxSymbolizer(string? perfMapPath = null, string? jitDumpPath = null)
    {
        _generated = new GeneratedCode(perfMapPath, jitDumpPath, _notes);
    }

    public IReadOnlyCollection<CodeMapping> Mappings => _used;

    public CodeMapping? MainMapping
    {
        get
        {
            // One that frames point to first: the executable can have several code mappings.
            var main = _used.Where(m => m.File == _exe).MinBy(m => m.Start) ?? _ordered.Where(m => m.File == _exe).MinBy(m => m.Start);
            if (main is not null) main.BuildId ??= Elf(main.File)?.BuildId;
            return main;
        }
    }
    public string? CodeDirectory { get; set; }
    public IEnumerable<string> Notes => _notes;

    // The last /proc/self/maps read, to skip the parse when nothing was mapped or unmapped since (the usual case).
    private byte[] _maps = new byte[64 * 1024];
    private int _mapsLength = -1;
    private byte[] _mapsRead = new byte[64 * 1024];

    /// <summary>
    /// Records the executable mappings of the process. Called every 100 ms while sampling, so it allocates
    /// nothing unless a mapping is new: the file is read into a reused buffer and skipped when unchanged.
    /// </summary>
    public void Snapshot()
    {
        var length = ReadMaps(ref _mapsRead);
        if (length < 0) return;
        if (length == _mapsLength && _mapsRead.AsSpan(0, length).SequenceEqual(_maps.AsSpan(0, length))) return;
        (_maps, _mapsRead) = (_mapsRead, _maps);
        _mapsLength = length;

        var rest = _maps.AsSpan(0, length);
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOf((byte)'\n');
            var line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            if (!TryParseMapsLine(line, out var start, out var limit, out var offset, out var path)) continue;
            if (_seenByRange.TryGetValue((start, limit, offset), out var known) && SamePath(known, path)) continue;
            var m = new CodeMapping
            {
                Start = start,
                Limit = limit,
                FileOffset = offset,
                File = path.IsEmpty ? "[anon]" : System.Text.Encoding.UTF8.GetString(path),
            };
            var key = (m.Start, m.Limit, m.FileOffset, m.File);
            if (_seen.ContainsKey(key)) continue;
            _seen[key] = m;
            _seenByRange[(start, limit, offset)] = m;
            _ordered.Add(m);
        }
    }

    private readonly Dictionary<(ulong Start, ulong Limit, ulong Offset), CodeMapping> _seenByRange = new();

    /// <summary>
    /// True when [<paramref name="start"/>, <paramref name="end"/>) of <paramref name="mapping"/> is still mapped
    /// from the same file at the same offset (the mapping may have been split or merged since: W^X permission
    /// changes do that). Then its memory still holds what was sampled, unless the app rewrote it in place.
    /// The memory map is read again when <paramref name="refresh"/> is set.
    /// </summary>
    public bool StillMapped(CodeMapping mapping, ulong start, ulong end, bool refresh = false)
    {
        if (refresh || _current is null)
        {
            var buffer = new byte[64 * 1024];
            var length = ReadMaps(ref buffer);
            var current = new List<(ulong Start, ulong Limit, ulong Offset, string File)>();
            var rest = buffer.AsSpan(0, Math.Max(length, 0));
            while (!rest.IsEmpty)
            {
                var n = rest.IndexOf((byte)'\n');
                var line = n < 0 ? rest : rest[..n];
                rest = n < 0 ? default : rest[(n + 1)..];
                if (TryParseMapsLine(line, out var s, out var l, out var o, out var path))
                    current.Add((s, l, o, path.IsEmpty ? "[anon]" : System.Text.Encoding.UTF8.GetString(path)));
            }
            _current = current;
        }
        // The range can span several adjacent entries now: walk them in address order.
        var at = start;
        foreach (var (s, l, o, file) in _current.Where(c => c.Limit > start && c.Start < end).OrderBy(c => c.Start))
        {
            if (s > at || file != mapping.File) return false;
            if (file != "[anon]" && o - s != mapping.FileOffset - mapping.Start) return false;
            at = l;
            if (at >= end) return true;
        }
        return false;
    }

    private List<(ulong Start, ulong Limit, ulong Offset, string File)>? _current;

    public bool StillRegistered(ulong start) => _generated.StillRegistered(start);

    private static bool SamePath(CodeMapping m, ReadOnlySpan<byte> path)
    {
        if (path.IsEmpty) return m.File == "[anon]";
        // Paths are ASCII nearly always: compare without decoding.
        if (m.File.Length != path.Length) return System.Text.Encoding.UTF8.GetString(path) == m.File;
        for (var i = 0; i < path.Length; i++)
            if (m.File[i] != path[i]) return System.Text.Encoding.UTF8.GetString(path) == m.File;
        return true;
    }

    /// <summary>Reads /proc/self/maps into <paramref name="buffer"/> (grown as needed). -1 when it cannot be read.</summary>
    private static int ReadMaps(ref byte[] buffer)
    {
        try
        {
            using var handle = File.OpenHandle("/proc/self/maps");
            var length = 0;
            while (true)
            {
                if (length == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                // procfs files have no size and no offsets: read on until the end.
                var n = RandomAccess.Read(handle, buffer.AsSpan(length), length);
                if (n <= 0) return length;
                length += n;
            }
        }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }

    /// <summary>One line of /proc/pid/maps, executable mappings only, without allocating.</summary>
    internal static bool TryParseMapsLine(ReadOnlySpan<byte> line, out ulong start, out ulong limit, out ulong offset, out ReadOnlySpan<byte> path)
    {
        // 7f0c1a000000-7f0c1a021000 r-xp 00000000 00:01 1234   /memfd:bbjit (deleted)
        start = limit = offset = 0;
        path = default;
        var dash = line.IndexOf((byte)'-');
        if (dash < 0 || !Hex(line[..dash], out start)) return false;
        line = line[(dash + 1)..];
        if (!Field(ref line, out var limitText) || !Hex(limitText, out limit)) return false;
        if (!Field(ref line, out var perms) || perms.Length < 3 || perms[2] != (byte)'x') return false;
        if (!Field(ref line, out var offsetText) || !Hex(offsetText, out offset)) return false;
        if (!Field(ref line, out _) || !Field(ref line, out _)) return false; // device, inode
        path = line.Trim((byte)' ').TrimEnd((byte)'\r');
        return true;

        static bool Field(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> field)
        {
            rest = rest.TrimStart((byte)' ');
            var space = rest.IndexOf((byte)' ');
            field = space < 0 ? rest : rest[..space];
            rest = space < 0 ? default : rest[space..];
            return !field.IsEmpty;
        }

        static bool Hex(ReadOnlySpan<byte> text, out ulong value) =>
            System.Buffers.Text.Utf8Parser.TryParse(text, out value, out var consumed, 'x') && consumed == text.Length;
    }

    public ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch = NativeCode.LatestEpoch)
    {
        if (Sampling.SampleSet.MarkerName(address) is { } marker) return new ResolvedFrame(null, marker, marker);
        var lookup = returnAddress && address > 0 ? address - 1 : address;
        var mapping = FindMapping(lookup);
        if (mapping is not null) _used.Add(mapping);

        if (_generated.TryResolve(lookup, epoch, mapping, out var generated)) return generated;

        if (mapping is null)
            return new ResolvedFrame(null, $"0x{address:x}", $"0x{address:x}", Unnamed: true);

        if (IsFile(mapping.File) && Elf(mapping.File) is { } elf)
        {
            mapping.BuildId ??= elf.BuildId;
            if (elf.TryToSymbolAddress(lookup, mapping.Start, mapping.FileOffset, out var symbolAddress))
            {
                var symbols = SymbolsFor(elf);
                if (symbols.TryFind(symbolAddress, out var raw, out var start, out var end))
                {
                    LinesFor(elf).TryFind(symbolAddress, out var file, out var line, start, end);
                    return new ResolvedFrame(mapping, mapping.File == _exe ? NameFormatter.Format(raw) : raw, raw,
                        SourceFile: line > 0 ? file : null, SourceLine: line);
                }
            }
        }
        var label = MappingLabel(mapping.File);
        return new ResolvedFrame(mapping, label, label, Unnamed: true);
    }

    public ulong? CallTarget(ulong returnAddress, int epoch = NativeCode.LatestEpoch) => _generated.CallTarget(returnAddress, epoch);

    private CodeMapping? FindMapping(ulong address)
    {
        for (var i = _ordered.Count - 1; i >= 0; i--)
        {
            var m = _ordered[i];
            if (address >= m.Start && address < m.Limit) return m;
        }
        return null;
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
            // Under JIT the executable is the app host: its symbols do not matter.
            if (debug is null && LooksLikeApp(elf.Path) && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                _notes.Add($"no symbols for {Path.GetFileName(elf.Path)}: keep the .dbg file next to it (NativeAOT StripSymbols) or publish with -p:StripSymbols=false");
        }
        return debug?.Symbols ?? elf.Symbols;
    }

    /// <summary>
    /// The DWARF line table of the file, or of its separate debug file (NativeAOT's <c>.dbg</c>). Decoded once,
    /// when the first frame of the file resolves.
    /// </summary>
    private DwarfLines LinesFor(ElfFile elf)
    {
        if (_lines.TryGetValue(elf.Path, out var lines)) return lines;
        lines = DwarfLines.Empty;
        var source = elf.HasSection(".debug_line") ? elf : DebugFile(elf);
        if (source is not null)
        {
            lines = DwarfLines.Parse(source.ReadSection(".debug_line"), source.ReadSection(".debug_line_str"), source.ReadSection(".debug_str"));
            if (lines.Count > 0 && LooksLikeApp(elf.Path)) _notes.Add($"source lines from the DWARF of {Path.GetFileName(source.Path)}");
        }
        _lines[elf.Path] = lines;
        return lines;
    }

    /// <summary>The separate debug file of the file, when there is one with a line table and the same build id.</summary>
    private ElfFile? DebugFile(ElfFile elf)
    {
        if (_debug.TryGetValue(elf.Path, out var debug) && debug is not null && debug.HasSection(".debug_line")) return debug;
        return DebugCandidates(elf).Where(p => p != elf.Path && File.Exists(p)).Select(ElfFile.TryRead)
            .FirstOrDefault(d => d is not null && d.HasSection(".debug_line") && (d.BuildId is null || elf.BuildId is null || d.BuildId == elf.BuildId));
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
