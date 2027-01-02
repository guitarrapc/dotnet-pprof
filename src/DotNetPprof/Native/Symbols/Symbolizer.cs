namespace DotNetPprof.Native.Symbols;

/// <summary>A range of executable memory, as pprof's Mapping: it lets pprof show addresses per binary.</summary>
internal sealed class CodeMapping
{
    public required ulong Start { get; init; }
    public required ulong Limit { get; init; }
    public required ulong FileOffset { get; init; }
    /// <summary>The file path, or a pseudo name such as <c>[anon]</c> or <c>/memfd:name (deleted)</c>.</summary>
    public required string File { get; init; }
    /// <summary>An image that the loader placed (a macOS library, a Windows module): an address in it is <see cref="Start"/> plus an RVA, no offset into the file.</summary>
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
/// <param name="Reused">Its memory had another method before or after it (<see cref="JitCodeHistory"/>): the address alone does not tell its line.</param>
/// <param name="Generated">Code that the runtime or the app generated (JIT code, ReadyToRun code, stubs), named by the jitdump or the perf map.</param>
/// <param name="Unnamed">No symbol was found: <paramref name="Function"/> is the mapping's label or the address.</param>
internal readonly record struct ResolvedFrame(CodeMapping? Mapping, string Function, string SystemName, bool Osr = false,
    string? SourceFile = null, int SourceLine = 0, bool Unnamed = false, bool Reused = false, bool Generated = false);

/// <summary>
/// The shared half of a native profile, next to <see cref="Sampling.ISampleSource"/>: it turns raw addresses
/// into mappings and function names. The Linux one reads /proc/self/maps and ELF files, the macOS one asks the loader for the image, the Windows one lists the modules.
/// </summary>
internal interface ISymbolizer
{
    /// <summary>Looks at the memory map now. Called while sampling, so code that is unmapped before the end is still known.</summary>
    void Snapshot();

    /// <summary>
    /// Resolves an address. A return address (not the leaf) is looked up one byte earlier, inside the call.
    /// <paramref name="epoch"/>: when the sample was taken, for code memory that was reused (<see cref="JitCodeHistory"/>).
    /// </summary>
    ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch = JitCodeHistory.LatestEpoch);

    /// <summary>
    /// The start of the method that the call just before <paramref name="returnAddress"/> calls, if the call
    /// can be read and its target is a known generated method (the jitdump, the perf map). Used to bring back
    /// the frames a frame-pointer walk skips in .NET JIT code. Null also when the code there was replaced since
    /// <paramref name="epoch"/> (<see cref="JitCodeHistory"/>).
    /// </summary>
    ulong? CallTarget(ulong returnAddress, int epoch = JitCodeHistory.LatestEpoch);

    /// <summary>
    /// Whether the call just before <paramref name="returnAddress"/>, in generated code, goes into the native code of the .NET
    /// runtime (a helper of the JIT), where that can be read (x64 on Linux and macOS).
    /// </summary>
    bool CallsRuntime(ulong returnAddress, int epoch = JitCodeHistory.LatestEpoch) => false;

    /// <summary>The executable of the process, also when no frame is in it; null when it is not known.</summary>
    CodeMapping? MainMapping { get; }

    /// <summary>The mappings that resolved frames point to.</summary>
    IReadOnlyCollection<CodeMapping> Mappings { get; }

    /// <summary>
    /// The methods of .NET code that the runtime's events named, for an OS where the names do not come from the jitdump.
    /// Set before the first <see cref="Resolve"/>; an implementation that has the jitdump ignores it.
    /// </summary>
    MethodNames? Methods { get => null; set { } }

    /// <summary>What the profile header should say about the symbols (missing .dbg files and so on).</summary>
    IEnumerable<string> Notes { get; }
}
