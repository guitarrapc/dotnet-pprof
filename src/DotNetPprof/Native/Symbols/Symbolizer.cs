namespace DotNetPprof.Native.Symbols;

/// <summary>A range of executable memory, as pprof's Mapping: it lets pprof show addresses per binary.</summary>
internal sealed class CodeMapping
{
    public required ulong Start { get; init; }
    public required ulong Limit { get; init; }
    public required ulong FileOffset { get; init; }
    /// <summary>The file path, or a pseudo name such as <c>[anon]</c> or <c>/memfd:name (deleted)</c>.</summary>
    public required string File { get; init; }
    /// <summary>The loader placed the file's sections (a Windows module): an address is <see cref="Start"/> plus an RVA, not a file offset.</summary>
    public bool LoadedImage { get; init; }
    public string? BuildId { get; set; }
    public ulong Id { get; set; }
}

/// <summary>One resolved address.</summary>
/// <param name="Mapping">The mapping the address is in, or null when no mapping is known for it.</param>
/// <param name="Function">The name pprof shows (C#-like for NativeAOT methods).</param>
/// <param name="SystemName">The raw symbol.</param>
/// <param name="Osr">A .NET OSR method (JIT): it runs on the frame of its tier-0 version, which the walk shows above it.</param>
/// <param name="SourceFile">The source file from the file's DWARF line table (NativeAOT code, native libraries with debug info).</param>
/// <param name="SourceLine">The line in <paramref name="SourceFile"/>.</param>
/// <param name="CodeStart">
/// The start of the function, for generated code (JIT, ReadyToRun, <see cref="NativeCode.Register"/>) that is still
/// in memory as it was: its code can be saved for <c>-disasm</c>. 0 otherwise.
/// </param>
/// <param name="CodeEnd">The end of that function (exclusive).</param>
/// <param name="Unnamed">No symbol was found: <paramref name="Function"/> is the mapping's label or the address.</param>
/// <param name="Replaced">Code registered with <see cref="NativeCode.Register"/> whose memory has held other code since.</param>
internal readonly record struct ResolvedFrame(CodeMapping? Mapping, string Function, string SystemName, bool Osr = false,
    string? SourceFile = null, int SourceLine = 0, ulong CodeStart = 0, ulong CodeEnd = 0, bool Unnamed = false, bool Replaced = false);

/// <summary>
/// The shared half of a native profile, next to <see cref="Sampling.ISampleSource"/>: it turns raw addresses
/// into mappings and function names. The Linux one reads /proc/self/maps and ELF files, the Windows one the module list.
/// </summary>
internal interface ISymbolizer
{
    /// <summary>Looks at the memory map now. Called while sampling, so code that is unmapped before the end is still known.</summary>
    void Snapshot();

    /// <summary>
    /// Resolves an address. A return address (not the leaf) is looked up one byte earlier, inside the call.
    /// <paramref name="epoch"/>: when the sample was taken, for code memory that was reused (<see cref="NativeCode"/>).
    /// </summary>
    ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch = NativeCode.LatestEpoch);

    /// <summary>
    /// The start of the method that the call just before <paramref name="returnAddress"/> calls, if the call
    /// can be read and its target is a known generated method (the jitdump, the perf map). Used to bring back
    /// the frames a frame-pointer walk skips in .NET JIT code. Null also when the code there was replaced since
    /// <paramref name="epoch"/> (<see cref="NativeCode"/>).
    /// </summary>
    ulong? CallTarget(ulong returnAddress, int epoch = NativeCode.LatestEpoch);

    /// <summary>Where to save the code of generated functions (<see cref="ResolvedFrame.CodeStart"/>) for <c>-disasm</c>; null: not saved.</summary>
    string? CodeDirectory { get; set; }

    /// <summary>True when the range of the mapping is still mapped as it was: its code can be read now.</summary>
    bool StillMapped(CodeMapping mapping, ulong start, ulong end, bool refresh = false);

    /// <summary>
    /// False when the generated function at <paramref name="start"/> was replaced since its name was read
    /// (<see cref="NativeCode"/>): the app runs on during the conversion. Asked after its code was read.
    /// </summary>
    bool StillRegistered(ulong start);

    /// <summary>The executable of the process, also when no frame is in it; null when it is not known.</summary>
    CodeMapping? MainMapping { get; }

    /// <summary>The mappings that resolved frames point to.</summary>
    IReadOnlyCollection<CodeMapping> Mappings { get; }

    /// <summary>
    /// The methods of .NET code that the runtime's events named, for an OS where the runtime writes no jitdump. Set
    /// before the first <see cref="Resolve"/>; an implementation that has the jitdump ignores it.
    /// </summary>
    MethodNames? Methods { get => null; set { } }

    /// <summary>What the profile header should say about the symbols (missing .dbg files and so on).</summary>
    IEnumerable<string> Notes { get; }
}
