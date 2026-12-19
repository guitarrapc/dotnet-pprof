namespace DotNetPprof.Native.Symbols;

/// <summary>A range of executable memory, as pprof's Mapping: it lets pprof show addresses per binary.</summary>
internal sealed class CodeMapping
{
    public required ulong Start { get; init; }
    public required ulong Limit { get; init; }
    public required ulong FileOffset { get; init; }
    /// <summary>The file path, or a pseudo name such as <c>[anon]</c> or <c>/memfd:name (deleted)</c>.</summary>
    public required string File { get; init; }
    public string? BuildId { get; set; }
    public ulong Id { get; set; }
}

/// <summary>One resolved address.</summary>
/// <param name="Mapping">The mapping the address is in, or null when no mapping is known for it.</param>
/// <param name="Function">The name pprof shows (C#-like for NativeAOT methods).</param>
/// <param name="SystemName">The raw symbol.</param>
internal readonly record struct ResolvedFrame(CodeMapping? Mapping, string Function, string SystemName);

/// <summary>
/// The shared half of a native profile, next to <see cref="Sampling.ISampleSource"/>: it turns raw addresses
/// into mappings and function names. The Linux one reads /proc/self/maps and ELF files; a Windows one
/// would read the module list and PE/PDB, a macOS one the dyld images and Mach-O.
/// </summary>
internal interface ISymbolizer
{
    /// <summary>Looks at the memory map now. Called while sampling, so code that is unmapped before the end is still known.</summary>
    void Snapshot();

    /// <summary>Resolves an address. A return address (not the leaf) is looked up one byte earlier, inside the call.</summary>
    ResolvedFrame Resolve(ulong address, bool returnAddress);

    /// <summary>The mappings that resolved frames point to.</summary>
    IReadOnlyCollection<CodeMapping> Mappings { get; }

    /// <summary>What the profile header should say about the symbols (missing .dbg files and so on).</summary>
    IEnumerable<string> Notes { get; }
}
