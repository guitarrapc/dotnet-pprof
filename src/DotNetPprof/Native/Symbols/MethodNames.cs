namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The code of .NET methods and their names, from the runtime's method events: each method freed during the
/// recording, and at its end every method there is (the rundown), JIT and ReadyToRun code. For Windows, where the
/// names do not come from the jitdump.
/// </summary>
internal sealed class MethodNames
{
    private readonly record struct Method(ulong Start, ulong End, string Type, string Name, string Signature, int Order);

    private readonly List<Method> _methods = [];
    private ulong[]? _highest; // the highest end of the methods up to each one, once sorted

    public int Count => _methods.Count;

    /// <summary>Tests: the name of every method.</summary>
    internal IEnumerable<string> All => _methods.Select(m => $"{m.Type}.{m.Name}");

    /// <summary>Adds a method. Where two have an address the one added later wins, wherever each begins: the code before it was freed.</summary>
    public void Add(ulong start, ulong size, string type, string name, string signature)
    {
        if (size == 0) return;
        _methods.Add(new Method(start, start + size, type, name, signature, _methods.Count));
        _highest = null;
    }

    /// <summary>
    /// The method whose code has the address: the name as the other profiles write it (<c>Ns.Type.Method</c>, without
    /// parameters), and the full one. <paramref name="reused"/>: another method had code at that address too, before it
    /// (a collected dynamic method, an unloaded assembly), and the address alone does not tell which one was sampled.
    /// </summary>
    public bool TryFind(ulong address, out string function, out string systemName, out bool reused)
    {
        var highest = _highest ?? Sort();
        function = systemName = "";
        reused = false;
        int lo = 0, hi = _methods.Count - 1, at = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (address < _methods[mid].Start) hi = mid - 1;
            else { at = mid; lo = mid + 1; }
        }
        Method? found = null;
        for (; at >= 0 && highest[at] > address; at--)
        {
            if (address >= _methods[at].End) continue;
            var other = _methods[at];
            if (found is { } one && (one.Type, one.Name, one.Signature) != (other.Type, other.Name, other.Signature)) reused = true;
            if (found is null || other.Order > found.Value.Order) found = other;
        }
        if (found is not { } method) return false;
        function = method.Type.Length == 0 ? method.Name : $"{method.Type}.{method.Name}";
        // As TraceEvent writes them: "instance int32  (int32,class System.String)" becomes "(int32,class System.String)".
        var parameters = method.Signature.IndexOf('(');
        systemName = parameters >= 0 ? function + method.Signature[parameters..] : function;
        return true;
    }

    private ulong[] Sort()
    {
        var ordered = _methods.OrderBy(m => m.Start).ToList();
        _methods.Clear();
        _methods.AddRange(ordered);
        var highest = new ulong[_methods.Count];
        ulong most = 0;
        for (var i = 0; i < highest.Length; i++) highest[i] = most = Math.Max(most, _methods[i].End);
        return _highest = highest;
    }
}
