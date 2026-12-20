using System.Text;

namespace DotNetPprof.Native.Symbols;

/// <summary>Address ranges with names, looked up by binary search. Shared by every OS and symbol source.</summary>
internal sealed class SymbolTable
{
    private readonly ulong[] _starts;
    private readonly ulong[] _sizes;
    private readonly string?[] _names;
    // ELF symbols: the names stay bytes of the string table until a sample needs one. A NativeAOT app has
    // tens of thousands of functions, and a profile names a few hundred.
    private readonly uint[]? _nameOffsets;
    private readonly byte[]? _strings;

    public static SymbolTable Empty { get; } = new([]);

    /// <param name="symbols">Any order. A size of 0 means "up to the next symbol".</param>
    public SymbolTable(IEnumerable<(ulong Start, ulong Size, string Name)> symbols)
    {
        var list = symbols as IReadOnlyList<(ulong Start, ulong Size, string Name)> ?? symbols.ToList();
        var order = SortedOrder(list.Count, i => list[i].Start);
        _starts = new ulong[order.Length];
        _sizes = new ulong[order.Length];
        _names = new string?[order.Length];
        for (var k = 0; k < order.Length; k++)
            (_starts[k], _sizes[k], _names[k]) = list[order[k]];
    }

    /// <summary>
    /// Symbols whose names are null-terminated UTF-8 at <paramref name="nameOffsets"/> in <paramref name="strings"/>,
    /// or, where <paramref name="names"/> has one, that name. Any order; for equal starts the last one wins.
    /// </summary>
    public SymbolTable(IReadOnlyList<ulong> starts, IReadOnlyList<ulong> sizes, IReadOnlyList<uint> nameOffsets, byte[] strings,
        IReadOnlyList<string?>? names = null)
    {
        var order = SortedOrder(starts.Count, i => starts[i]);
        _starts = new ulong[order.Length];
        _sizes = new ulong[order.Length];
        _nameOffsets = new uint[order.Length];
        _names = new string?[order.Length];
        _strings = strings;
        for (var k = 0; k < order.Length; k++)
        {
            var i = order[k];
            (_starts[k], _sizes[k], _nameOffsets[k], _names[k]) = (starts[i], sizes[i], nameOffsets[i], names?[i]);
        }
    }

    /// <summary>The indexes by start, one per start: for equal starts the last one given (a later registration wins).</summary>
    private static int[] SortedOrder(int count, Func<int, ulong> start)
    {
        var starts = new ulong[count];
        var index = new int[count];
        for (var i = 0; i < count; i++) (starts[i], index[i]) = (start(i), i);
        Array.Sort(starts, index);
        // Array.Sort is not stable: in each run of equal starts keep the highest index.
        var kept = 0;
        for (var i = 0; i < count;)
        {
            var j = i;
            var best = index[i];
            while (++j < count && starts[j] == starts[i]) best = Math.Max(best, index[j]);
            index[kept++] = best;
            i = j;
        }
        return index[..kept];
    }

    public int Count => _starts.Length;

    /// <summary>The symbol that contains <paramref name="address"/>, if any.</summary>
    public bool TryFind(ulong address, out string name, out ulong start) => TryFind(address, out name, out start, out _);

    /// <summary>The symbol that contains <paramref name="address"/>, with the end of its range.</summary>
    public bool TryFind(ulong address, out string name, out ulong start, out ulong end)
    {
        var i = Array.BinarySearch(_starts, address);
        if (i < 0) i = ~i - 1;
        // Several symbols can start before the address (aliases, nested ranges): walk back a little.
        for (var j = i; j >= 0 && j > i - 4; j--)
        {
            var size = _sizes[j];
            end = size != 0 ? _starts[j] + size : (j + 1 < _starts.Length ? _starts[j + 1] : ulong.MaxValue);
            if (address >= _starts[j] && address < end)
            {
                name = Name(j);
                start = _starts[j];
                return true;
            }
        }
        name = "";
        start = end = 0;
        return false;
    }

    private string Name(int i)
    {
        if (_names[i] is { } known) return known;
        var bytes = _strings.AsSpan((int)_nameOffsets![i]);
        var end = bytes.IndexOf((byte)0);
        return _names[i] = Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }
}
