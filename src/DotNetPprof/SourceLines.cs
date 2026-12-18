using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace DotNetPprof;

/// <summary>
/// Source file and line of a code address: the IL offset comes from the JIT's IL-to-native maps in the trace,
/// the line from the sequence points of the module's portable PDB next to it (no symbol server).
/// Without a PDB, or for code without a mapping (prologs, epilogs, stubs), the line is 0.
/// </summary>
internal sealed class SourceLines
{
    private readonly Dictionary<(CodeAddressIndex, bool), (string? File, long Line)> _cache = new();
    private readonly Dictionary<string, MetadataReaderProvider?> _pdbs = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="caller">
    /// The address is a return address (a caller frame): it points after the call, so it is looked up
    /// in the statement before it, the one that made the call.
    /// </param>
    public (string? File, long Line) Get(TraceCodeAddress address, bool caller)
    {
        var key = (address.CodeAddressIndex, caller);
        if (_cache.TryGetValue(key, out var hit)) return hit;

        (string? File, long Line) result = (null, 0);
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

    private (string? File, long Line) Lookup(TraceCodeAddress address, bool caller)
    {
        var ilOffset = address.ILOffset;
        var token = address.Method?.MethodToken ?? 0;
        var module = address.ModuleFile?.FilePath;
        if (ilOffset < 0 || (token >> 24) != 0x06 || string.IsNullOrEmpty(module)) return (null, 0);

        var reader = Pdb(module)?.GetMetadataReader();
        if (reader is null) return (null, 0);

        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xFFFFFF);
        var info = reader.GetMethodDebugInformation(handle);
        SequencePoint? best = null;
        foreach (var sp in info.GetSequencePoints())
        {
            if (sp.IsHidden) continue;
            if (caller ? sp.Offset < ilOffset : sp.Offset <= ilOffset) best = sp;
            else if (sp.Offset > ilOffset) break;
        }
        if (best is not { } point) return (null, 0);
        var file = reader.GetString(reader.GetDocument(point.Document).Name);
        return (file, point.StartLine);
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
