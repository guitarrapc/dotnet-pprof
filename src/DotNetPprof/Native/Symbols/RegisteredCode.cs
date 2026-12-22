namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The blocks registered with <see cref="NativeCode.Register"/>, looked up by address and epoch: reused code
/// memory has one registration per epoch, and a sample takes the one that was valid when it was taken.
/// </summary>
internal sealed class RegisteredCode
{
    private readonly NativeCode.Region[] _regions; // by start
    private readonly ulong[] _starts;
    private readonly ulong[] _maxEnd; // the largest end of the regions up to each index

    public RegisteredCode(List<NativeCode.Region> regions)
    {
        _regions = [.. regions];
        _starts = new ulong[_regions.Length];
        for (var i = 0; i < _regions.Length; i++) _starts[i] = _regions[i].Start;
        Array.Sort(_starts, _regions);
        _maxEnd = new ulong[_regions.Length];
        var max = 0UL;
        for (var i = 0; i < _regions.Length; i++) _maxEnd[i] = max = Math.Max(max, _regions[i].End);
    }

    public int Count => _regions.Length;

    public bool TryFind(ulong address, int epoch, out string name, out ulong start) => TryFind(address, epoch, out name, out start, out _);

    public bool TryFind(ulong address, int epoch, out string name, out ulong start, out ulong end)
    {
        var found = TryFind(address, epoch, out var region);
        (name, start, end) = found ? (region.Name, region.Start, region.End) : ("", 0, 0);
        return found;
    }

    /// <summary>
    /// True when the memory at <paramref name="address"/> still holds the code of <paramref name="region"/>: no later
    /// registration took it, also not one of the same name (a block that was generated again).
    /// </summary>
    public bool IsCurrent(ulong address, NativeCode.Region region) =>
        TryFind(address, NativeCode.LatestEpoch, out var latest) && latest == region;

    public bool TryFind(ulong address, int epoch, out NativeCode.Region region)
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
