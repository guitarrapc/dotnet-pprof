namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The methods that had the same memory one after the other (<see cref="JitCodeHistory"/>), looked up by address and
/// epoch: a sample takes the one that was there when it was taken.
/// </summary>
internal sealed class ReusedCode
{
    /// <summary>A method that was at its address in the epochs [From, Until).</summary>
    public readonly record struct Region(ulong Start, ulong End, string Name, int From, int Until)
    {
        public bool Live => Until == int.MaxValue;
    }

    private readonly Region[] _regions; // by start
    private readonly ulong[] _starts;
    private readonly ulong[] _maxEnd; // the largest end of the regions up to each index

    public ReusedCode(List<Region> regions)
    {
        _regions = [.. regions];
        _starts = new ulong[_regions.Length];
        for (var i = 0; i < _regions.Length; i++) _starts[i] = _regions[i].Start;
        Array.Sort(_starts, _regions);
        _maxEnd = new ulong[_regions.Length];
        var max = 0UL;
        for (var i = 0; i < _regions.Length; i++) _maxEnd[i] = max = Math.Max(max, _regions[i].End);
    }

    public bool TryFind(ulong address, int epoch, out Region region)
    {
        var i = Array.BinarySearch(_starts, address);
        if (i < 0) i = ~i - 1;
        else while (i + 1 < _starts.Length && _starts[i + 1] == address) i++;
        // Walk back over the regions that start before the address and may still contain it.
        for (var j = i; j >= 0 && _maxEnd[j] > address; j--)
        {
            var r = _regions[j];
            if (address < r.End && r.From <= epoch && epoch < r.Until)
            {
                region = r;
                return true;
            }
        }
        region = default;
        return false;
    }
}
