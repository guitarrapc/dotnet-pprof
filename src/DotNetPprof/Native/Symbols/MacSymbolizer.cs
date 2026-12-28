using System.Buffers.Binary;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.MacOS;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Resolves addresses of this process on macOS: generated code by its names (<see cref="GeneratedCode"/>: registered
/// blocks, the runtime's jitdump), anything else by the image it is in, such as <c>[libcoreclr.dylib]</c>.
/// </summary>
internal sealed class MacSymbolizer : ISymbolizer
{
    private readonly GeneratedCode _generated;
    private readonly HashSet<string> _notes = [];
    private readonly Dictionary<ulong, CodeMapping> _images = [];

    public MacSymbolizer(string? jitDumpPath, string? perfMapPath = null) => _generated = new GeneratedCode(perfMapPath, jitDumpPath, _notes);

    public string? CodeDirectory { get; set; }
    public IReadOnlyCollection<CodeMapping> Mappings => _images.Values;
    public CodeMapping? MainMapping => ImageAt((ulong)MacInterop._dyld_get_image_header(0));
    public IEnumerable<string> Notes => CodeDirectory is null ? _notes : [.. _notes, "the code of generated functions (CodeDirectory) is saved on Linux only"];

    // The loader is asked when an address is looked up. Libraries are not unloaded on macOS as a rule; the frames of
    // one that was have no name.
    public void Snapshot() { }

    public ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch = NativeCode.LatestEpoch)
    {
        if (SampleSet.MarkerName(address) is { } marker) return new ResolvedFrame(null, marker, marker);
        var lookup = returnAddress && address > 0 ? address - 1 : address;
        // Without the bounds of its code: they are for CodeDirectory.
        if (_generated.TryResolve(lookup, epoch, null, out var generated)) return generated with { CodeStart = 0, CodeEnd = 0 };
        if (ImageAt(lookup) is not { } image) return new ResolvedFrame(null, "[generated code]", "[generated code]", Unnamed: true);
        var label = $"[{Path.GetFileName(image.File)}]";
        return new ResolvedFrame(image, label, label, Unnamed: true);
    }

    private CodeMapping? ImageAt(ulong address)
    {
        if (!MacInterop.TryFindImage(address, out var file, out var start)) return null;
        if (!_images.TryGetValue(start, out var image))
            _images[start] = image = new CodeMapping { Start = start, Limit = start + TextSize(start), FileOffset = 0, File = file, LoadedImage = true };
        return image;
    }

    /// <summary>The size of the image's segment __TEXT, from its header in memory (at least 1).</summary>
    internal static ulong TextSize(ulong header)
    {
        const uint Magic64 = 0xFEEDFACF, Segment64 = 0x19;
        Span<byte> head = stackalloc byte[32], command = stackalloc byte[72];
        if (!ProcessMemory.TryRead(header, head) || BinaryPrimitives.ReadUInt32LittleEndian(head) != Magic64) return 1;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(head[16..]);
        var at = header + 32;
        for (var i = 0; i < count && ProcessMemory.TryRead(at, command[..8]); i++)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(command[4..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(command) == Segment64 && ProcessMemory.TryRead(at, command) && command[8..].StartsWith("__TEXT\0"u8))
                return Math.Max(1, BinaryPrimitives.ReadUInt64LittleEndian(command[32..]));
            if (size < 8) break;
            at += size;
        }
        return 1;
    }

    public ulong? CallTarget(ulong returnAddress, int epoch = NativeCode.LatestEpoch) => _generated.CallTarget(returnAddress, epoch);

    public bool StillMapped(CodeMapping mapping, ulong start, ulong end, bool refresh = false) => false;

    public bool StillRegistered(ulong start) => _generated.StillRegistered(start);
}
