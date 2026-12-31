using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace DotNetPprof;

/// <summary>
/// Source file and line of a code address: the IL offset comes from the JIT's IL-to-native maps in the trace,
/// the line from the sequence points of the module's portable PDB next to it (no symbol server).
/// Without a PDB, or for code without a mapping (prologs, epilogs, stubs), the line is 0.
/// </summary>
internal sealed class SourceLines
{
    // Code blocks of jitted methods, sorted by start address, with their IL-to-native map (native offset ascending).
    private readonly List<(ulong Start, ulong End, int[] Native, int[] IL)> _code = [];
    // The method of each code block, for addresses that come without a TraceEvent method (the OS sampler).
    private readonly List<(ulong Start, ulong End, int Token, string Module)> _methods = [];
    private readonly Dictionary<(ulong, bool), Frame> _addressCache = new();

    private readonly Dictionary<(CodeAddressIndex, bool), Frame> _cache = new();
    private readonly Dictionary<string, MetadataReaderProvider?> _pdbs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the IL-to-native maps of the trace (TraceLog keeps them to itself) and pairs each with its code block:
    /// while recording, the runtime sends a method's map right after its load event; in the rundown at the end,
    /// right before it. A method can have several code blocks (tier 0, OSR, tier 1), each with its own map.
    /// </summary>
    /// <param name="nettrace">The trace file.</param>
    /// <param name="cutOff">The trace has no end (the process ended): what is there before the cut counts.</param>
    /// <param name="names">Keeps the name of every method (<see cref="Methods"/>). Some tens of thousands: only for who needs them.</param>
    public SourceLines(string nettrace, bool cutOff = false, bool names = false)
    {
        var loaded = new Dictionary<long, (ulong Start, ulong Size)>();
        var mapped = new Dictionary<long, (int[] Native, int[] IL)>();
        var modules = new Dictionary<long, string>();
        var methods = new List<(ulong Start, ulong Size, int Token, long Module)>();

        using var source = new EventPipeEventSource(nettrace);
        source.Clr.LoaderModuleLoad += m => modules[m.ModuleID] = m.ModuleILPath;
        source.Clr.MethodLoadVerbose += load =>
        {
            loaded[load.MethodID] = (load.MethodStartAddress, (ulong)load.MethodSize);
            methods.Add((load.MethodStartAddress, (ulong)load.MethodSize, load.MethodToken, load.ModuleID));
            if (names) Methods.Add(load.MethodStartAddress, (ulong)load.MethodSize, load.MethodNamespace, load.MethodName, load.MethodSignature);
        };
        // Code that was freed: the session does not ask for the load events (the runtime sends them at the Verbose level only),
        // and the rundown has only what is there at the end. These come in the order of time, before the rundown.
        if (names) source.Clr.MethodUnloadVerbose += unload =>
            Methods.Add(unload.MethodStartAddress, (ulong)unload.MethodSize, unload.MethodNamespace, unload.MethodName, unload.MethodSignature);
        source.Clr.MethodILToNativeMap += map =>
        {
            if (map.MethodExtent == 0 && loaded.Remove(map.MethodID, out var block)) Add(block, Read(map));
        };
        var rundown = new ClrRundownTraceEventParser(source);
        rundown.MethodILToNativeMapDCStop += map =>
        {
            if (map.MethodExtent == 0) mapped[map.MethodID] = Read(map);
        };
        rundown.MethodDCStopVerbose += load =>
        {
            if (mapped.Remove(load.MethodID, out var map)) Add((load.MethodStartAddress, (ulong)load.MethodSize), map);
            methods.Add((load.MethodStartAddress, (ulong)load.MethodSize, load.MethodToken, load.ModuleID));
            if (names) Methods.Add(load.MethodStartAddress, (ulong)load.MethodSize, load.MethodNamespace, load.MethodName, load.MethodSignature);
        };
        rundown.LoaderModuleDCStop += m => modules[m.ModuleID] = m.ModuleILPath;
        try { source.Process(); }
        catch (Exception) when (cutOff) { }
        _code.Sort((a, b) => a.Start.CompareTo(b.Start));
        foreach (var m in methods)
            if (modules.TryGetValue(m.Module, out var path) && !string.IsNullOrEmpty(path))
                _methods.Add((m.Start, m.Start + m.Size, m.Token, path));
        _methods.Sort((a, b) => a.Start.CompareTo(b.Start));

        static (int[] Native, int[] IL) Read(MethodILToNativeMapTraceData map)
        {
            var native = new int[map.CountOfMapEntries];
            var il = new int[map.CountOfMapEntries];
            for (var i = 0; i < native.Length; i++) { native[i] = map.NativeOffset(i); il[i] = map.ILOffset(i); }
            Array.Sort(native, il);
            return (native, il);
        }

        void Add((ulong Start, ulong Size) block, (int[] Native, int[] IL) map) =>
            _code.Add((block.Start, block.Start + block.Size, map.Native, map.IL));
    }

    public SourceLines() { }

    /// <summary>The name of every method in the trace, by its code (<see cref="Native.Symbols.ISymbolizer.Methods"/>). Empty when it was not asked for.</summary>
    public Native.Symbols.MethodNames Methods { get; } = new();

    /// <summary>Source position of a frame.</summary>
    public readonly record struct Frame(string? File, long Line);

    /// <param name="address">The code address of the frame.</param>
    /// <param name="caller">
    /// The address is a return address (a caller frame): it points after the call, so it is looked up
    /// in the statement before it, the one that made the call.
    /// </param>
    public Frame Get(TraceCodeAddress address, bool caller)
    {
        var key = (address.CodeAddressIndex, caller);
        if (_cache.TryGetValue(key, out var hit)) return hit;

        var result = new Frame(null, 0);
        try
        {
            result = Lookup(address, caller);
        }
        catch (Exception)
        {
            // Source lines are a bonus: never fail the profile for them.
        }
        _cache[key] = result;
        return result;
    }

    private readonly Dictionary<string, ReadyToRunImage?> _readyToRun = new(StringComparer.Ordinal);
    private readonly HashSet<ulong> _readyToRunTried = [];

    /// <summary>
    /// The same for a bare address (the OS sampler under JIT): the method comes from the trace's load events.
    /// <paramref name="mapping"/> is the file mapping the address is in: precompiled (ReadyToRun) code has no IL
    /// map in the trace, so its map is read from the image. Its file offset is null for an image that the loader placed.
    /// </summary>
    public Frame Get(ulong address, bool caller, (string File, ulong Start, ulong? FileOffset)? mapping = null)
    {
        var key = (address, caller);
        if (_addressCache.TryGetValue(key, out var hit)) return hit;
        var result = new Frame(null, 0);
        try
        {
            var lookup = caller && address > 0 ? address - 1 : address;
            int lo = 0, hi = _methods.Count - 1, found = -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) >>> 1;
                if (lookup < _methods[mid].Start) hi = mid - 1;
                else { found = mid; lo = mid + 1; }
            }
            if (found >= 0 && lookup < _methods[found].End)
            {
                var m = _methods[found];
                if (mapping is { } file) AddReadyToRunMap(m.Start, m.End, file);
                result = Lookup(m.Token, m.Module, address, caller);
            }
        }
        catch (Exception) { }
        _addressCache[key] = result;
        return result;
    }

    private void AddReadyToRunMap(ulong start, ulong end, (string File, ulong Start, ulong? FileOffset) mapping)
    {
        if (!_readyToRunTried.Add(start) || HasMap(start)) return;
        // Lines need the portable PDB next to the assembly: without one (the framework) the image is not read.
        if (!_readyToRun.TryGetValue(mapping.File, out var image))
            _readyToRun[mapping.File] = image = File.Exists(Path.ChangeExtension(mapping.File, ".pdb")) ? ReadyToRunImage.TryOpen(mapping.File) : null;
        if (image is null || start < mapping.Start) return;
        var rva = mapping.FileOffset is { } offset ? image.FileOffsetToRva((long)(start - mapping.Start + offset)) : (long)(start - mapping.Start);
        if (rva < 0 || image.Bounds((uint)rva) is not var (native, il)) return;
        var block = (start, end, native, il);
        var at = _code.FindIndex(c => c.Start > start);
        _code.Insert(at < 0 ? _code.Count : at, block);
    }

    private bool HasMap(ulong start)
    {
        int lo = 0, hi = _code.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (start < _code[mid].Start) hi = mid - 1;
            else if (start >= _code[mid].End) lo = mid + 1;
            else return true;
        }
        return false;
    }

    private Frame Lookup(TraceCodeAddress address, bool caller) =>
        Lookup(address.Method?.MethodToken ?? 0, address.ModuleFile?.FilePath, address.Address, caller);

    private Frame Lookup(int token, string? module, ulong address, bool caller)
    {
        if ((token >> 24) != 0x06 || string.IsNullOrEmpty(module)) return new(null, 0);

        var reader = Pdb(module)?.GetMetadataReader();
        if (reader is null) return new(null, 0);

        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xFFFFFF);
        var info = reader.GetMethodDebugInformation(handle);
        var ilOffset = ILOffset(address, caller);
        SequencePoint? first = null, best = null;
        foreach (var sp in info.GetSequencePoints())
        {
            if (sp.IsHidden) continue;
            first ??= sp;
            if (ilOffset >= 0 && sp.Offset <= ilOffset) best = sp;
        }
        // No line for this address (no IL map, e.g. code jitted before the recording without a rundown map):
        // still give the method's file, so that its samples stay in the same function as the others.
        if ((best ?? first) is not { } point) return new(null, 0);
        var file = reader.GetString(reader.GetDocument(point.Document).Name);
        return new(file, best?.StartLine ?? 0);
    }

    /// <summary>
    /// IL offset of a native address. A return address points after the call, maybe already into the code
    /// of the next statement, so a caller frame is looked up one byte before it: inside the call instruction.
    /// </summary>
    private int ILOffset(ulong address, bool caller)
    {
        if (caller) address--;
        int lo = 0, hi = _code.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var c = _code[mid];
            if (address < c.Start) hi = mid - 1;
            else if (address >= c.End) lo = mid + 1;
            else
            {
                var offset = (int)(address - c.Start);
                // No call returns to the byte after a method's first: the native converter put this caller back, which the
                // frame-pointer walk had skipped, and which of its statements made the call is not known.
                if (caller && offset == 0) return -1;
                var i = Array.BinarySearch(c.Native, offset);
                if (i < 0) i = ~i - 1;
                // Special offsets: -1 no mapping, -2 prolog, -3 epilog. Use the IL before them; optimized code
                // can start the method body inside what the map calls the prolog, so that counts as IL 0.
                while (i >= 0 && c.IL[i] < 0 && c.IL[i] != -2) i--;
                return i < 0 ? -1 : Math.Max(c.IL[i], 0);
            }
        }
        return -1;
    }

    private MetadataReaderProvider? Pdb(string module)
    {
        if (_pdbs.TryGetValue(module, out var cached)) return cached;
        MetadataReaderProvider? provider = null;
        var pdb = Path.ChangeExtension(module, ".pdb");
        if (File.Exists(pdb))
        {
            try
            {
                provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdb));
                provider.GetMetadataReader(); // throws for a Windows (non-portable) PDB
            }
            catch (Exception)
            {
                provider?.Dispose();
                provider = null;
            }
        }
        _pdbs[module] = provider;
        return provider;
    }
}
