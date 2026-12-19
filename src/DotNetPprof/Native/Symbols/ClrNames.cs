namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Turns the method names the .NET runtime writes to its perf map and jitdump,
/// <c>instance int64 [App] Ns.Type+Nested::Method(int32)[QuickJitted]</c>, into the names of the other
/// profiles (<c>Ns.Type+Nested.Method</c>), so a method keeps one name whatever its tier or sampler.
/// </summary>
internal static class ClrNames
{
    public static bool TryFormat(string raw, out string function, out string systemName)
    {
        function = systemName = raw;
        var colons = raw.IndexOf("::", StringComparison.Ordinal);
        if (colons <= 0) return false;
        // The method's own assembly is the last "[Asm] " before "::" (the return type can have one too).
        var close = raw.LastIndexOf("] ", colons, StringComparison.Ordinal);
        if (close < 0) return false;
        var open = raw.LastIndexOf('[', close);
        if (open < 0) return false;

        var rest = raw[(colons + 2)..];
        var paren = rest.IndexOf('(');
        var method = paren >= 0 ? rest[..paren] : rest;
        var tier = method.IndexOf('[');
        if (tier >= 0) method = method[..tier];
        if (method.Length == 0) return false;

        var type = raw[(close + 2)..colons];
        function = $"{type}.{method}";
        // Without the tier: the same method in two tiers is one function in pprof.
        var suffix = raw.LastIndexOf('[');
        systemName = raw.EndsWith(']') && suffix > colons && suffix > raw.LastIndexOf(')') ? raw[..suffix] : raw;
        return true;
    }
}
