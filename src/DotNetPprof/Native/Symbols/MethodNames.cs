namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The code of .NET methods and their names, from the runtime's method events: each method compiled during the
/// recording, and at its end every method there is (the rundown), JIT and ReadyToRun code. For the OSes where the
/// runtime writes no jitdump.
/// </summary>
internal sealed class MethodNames
{
    private readonly record struct Method(ulong Start, ulong End, string Type, string Name, string Signature);

    private readonly List<Method> _methods = [];
    private bool _sorted = true;

    public int Count => _methods.Count;

    /// <summary>Adds a method. Of two at the same place the later one wins: the code before it was freed.</summary>
    public void Add(ulong start, ulong size, string type, string name, string signature)
    {
        if (size == 0) return;
        _methods.Add(new Method(start, start + size, type, name, signature));
        _sorted = false;
    }

    /// <summary>
    /// The method whose code has the address: the name as the other profiles write it (<c>Ns.Type.Method</c>, without
    /// parameters), and the full one.
    /// </summary>
    public bool TryFind(ulong address, out string function, out string systemName)
    {
        if (!_sorted)
        {
            var ordered = _methods.Select((m, i) => (m, i)).OrderBy(x => x.m.Start).ThenBy(x => x.i).Select(x => x.m).ToList();
            _methods.Clear();
            _methods.AddRange(ordered);
            _sorted = true;
        }
        function = systemName = "";
        int lo = 0, hi = _methods.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (address < _methods[mid].Start) hi = mid - 1;
            else { found = mid; lo = mid + 1; }
        }
        if (found < 0 || address >= _methods[found].End) return false;
        var method = _methods[found];
        function = method.Type.Length == 0 ? method.Name : $"{method.Type}.{method.Name}";
        // As TraceEvent writes them: "instance int32  (int32,class System.String)" becomes "(int32,class System.String)".
        var parameters = method.Signature.IndexOf('(');
        systemName = parameters >= 0 ? function + method.Signature[parameters..] : function;
        return true;
    }
}
