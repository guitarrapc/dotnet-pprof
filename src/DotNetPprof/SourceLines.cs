using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace DotNetPprof;

/// <summary>
/// Source file and line of a code address, from the JIT's IL-to-native maps in the trace and the module's
/// portable PDB next to it. Only local PDBs are read (no symbol server). Without a PDB the line is 0.
/// </summary>
internal sealed class SourceLines(TraceLog log)
{
    private readonly Dictionary<CodeAddressIndex, (string? File, long Line)> _cache = new();
    private SymbolReader? _reader;
    private bool _failed;

    public (string? File, long Line) Get(TraceCodeAddress address)
    {
        if (_failed) return (null, 0);
        if (_cache.TryGetValue(address.CodeAddressIndex, out var hit)) return hit;

        (string? File, long Line) result = (null, 0);
        try
        {
            // Our own modules only: framework PDBs are not on disk, and looking for them is slow.
            var path = address.ModuleFile?.FilePath;
            if (!string.IsNullOrEmpty(path) && File.Exists(Path.ChangeExtension(path, ".pdb")))
            {
                _reader ??= CreateReader();
                var location = address.GetSourceLine(_reader);
                if (location is { LineNumber: > 0 })
                    result = (location.SourceFile?.BuildTimeFilePath, location.LineNumber);
            }
        }
        catch (Exception)
        {
            // Source lines are a bonus: never fail the profile for them.
            _failed = true;
        }
        _cache[address.CodeAddressIndex] = result;
        return result;
    }

    private static SymbolReader CreateReader()
    {
        // An empty symbol path: only the PDB next to the module, never a symbol server.
        var reader = new SymbolReader(TextWriter.Null, "");
        reader.SecurityCheck = _ => true; // the PDBs belong to the app being profiled
        return reader;
    }
}
