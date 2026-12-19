namespace DotNetPprof.Native.Symbols;

/// <summary>Address ranges with names, looked up by binary search. Shared by every OS and symbol source.</summary>
internal sealed class SymbolTable
{
    private readonly ulong[] _starts;
    private readonly ulong[] _sizes;
    private readonly string[] _names;

    public static SymbolTable Empty { get; } = new([]);

    /// <param name="symbols">Any order. A size of 0 means "up to the next symbol".</param>
    public SymbolTable(IEnumerable<(ulong Start, ulong Size, string Name)> symbols)
    {
        // Sort by start; for equal starts keep the last one given (a later registration wins).
        var sorted = symbols
            .Select((s, i) => (s.Start, s.Size, s.Name, Order: i))
            .OrderBy(s => s.Start).ThenByDescending(s => s.Order)
            .ToList();
        var dedup = new List<(ulong Start, ulong Size, string Name)>(sorted.Count);
        foreach (var s in sorted)
            if (dedup.Count == 0 || dedup[^1].Start != s.Start) dedup.Add((s.Start, s.Size, s.Name));
        _starts = dedup.Select(s => s.Start).ToArray();
        _sizes = dedup.Select(s => s.Size).ToArray();
        _names = dedup.Select(s => s.Name).ToArray();
    }

    public int Count => _starts.Length;

    /// <summary>The symbol that contains <paramref name="address"/>, if any.</summary>
    public bool TryFind(ulong address, out string name, out ulong start)
    {
        var i = Array.BinarySearch(_starts, address);
        if (i < 0) i = ~i - 1;
        // Several symbols can start before the address (aliases, nested ranges): walk back a little.
        for (var j = i; j >= 0 && j > i - 4; j--)
        {
            var size = _sizes[j];
            var end = size != 0 ? _starts[j] + size : (j + 1 < _starts.Length ? _starts[j + 1] : ulong.MaxValue);
            if (address >= _starts[j] && address < end)
            {
                name = _names[j];
                start = _starts[j];
                return true;
            }
        }
        name = "";
        start = 0;
        return false;
    }
}
