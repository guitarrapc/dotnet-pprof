using System.Text;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Turns NativeAOT (ILC) symbols into C#-like names, close to what the EventPipe profiles show:
/// <c>S_P_CoreLib_System_Collections_Generic_List_1&lt;Int32&gt;__Add</c> becomes
/// <c>System.Collections.Generic.List&lt;Int32&gt;.Add</c>, and
/// <c>System_Security_Cryptography_System_Security_Cryptography_SHA256__HashData_0</c> becomes
/// <c>System.Security.Cryptography.SHA256.HashData</c>.
/// </summary>
/// <remarks>
/// ILC writes <c>{module}_{namespace}_{type}__{method}</c> and replaces every character a symbol cannot
/// hold with <c>_</c>, so this is a guess: an underscore inside a type name becomes a dot too. The raw
/// symbol stays in the profile as the function's system name.
/// </remarks>
internal static class NameFormatter
{
    private const string CoreLibPrefix = "S_P_CoreLib_"; // System.Private.CoreLib

    public static string Format(string raw)
    {
        var prefix = "";
        var s = raw;
        if (s.StartsWith('<'))
        {
            // <Boxed>, <unbox> and other markers ILC puts in front.
            var close = s.IndexOf('>');
            if (close < 0) return raw;
            prefix = s[..(close + 1)];
            s = s[(close + 1)..];
        }
        if (s.Length == 0 || s[0] == '_') return raw;

        var split = TopLevelSeparator(s, 0);
        if (split <= 0 || split + 2 >= s.Length) return raw;

        var type = TypeName(s[..split]);
        var method = s[(split + 2)..];
        method = StripOverloadSuffix(method);
        var name = prefix + type + "." + method;
        // The entry points of a top-level program: <Main>$ and <Module>.StartupCodeMain.
        return name.Replace("._Main__", ".<Main>$").Replace(".Module___StartupCodeMain", ".<Module>.StartupCodeMain");
    }

    /// <summary>Index of the first <c>__</c> outside of generic arguments, or -1.</summary>
    private static int TopLevelSeparator(string s, int from)
    {
        var depth = 0;
        for (var i = from; i + 1 < s.Length; i++)
        {
            switch (s[i])
            {
                case '<': depth++; break;
                case '>': depth--; break;
                case '_' when depth == 0 && s[i + 1] == '_': return i;
            }
        }
        return -1;
    }

    private static string TypeName(string mangled)
    {
        var lt = mangled.IndexOf('<');
        var name = lt < 0 ? mangled : mangled[..lt];
        var generic = "";
        if (lt >= 0)
        {
            var gt = mangled.LastIndexOf('>');
            if (gt > lt)
            {
                var args = SplitTopLevel(mangled[(lt + 1)..gt]).Select(TypeName);
                generic = "<" + string.Join(",", args) + ">";
                name += mangled[(gt + 1)..]; // a nested type after the arguments
            }
        }
        return DottedName(name) + generic;
    }

    private static IEnumerable<string> SplitTopLevel(string args)
    {
        // System.__Canon (shared generic code) is "System___Canon": its own "__" is not a separator.
        args = args.Replace("System___Canon", "\u0001");
        var start = 0;
        while (true)
        {
            var i = TopLevelSeparator(args, start);
            if (i < 0) { yield return Restore(args[start..]); yield break; }
            yield return Restore(args[start..i]);
            start = i + 2;
        }

        static string Restore(string s) => s.Replace("\u0001", "__Canon");
    }

    private static string DottedName(string name)
    {
        if (name.StartsWith("__Canon", StringComparison.Ordinal)) return name;
        if (name.StartsWith(CoreLibPrefix, StringComparison.Ordinal)) name = name[CoreLibPrefix.Length..];
        var tokens = name.Split('_', StringSplitOptions.RemoveEmptyEntries).ToList();

        // The module name comes first and is often the namespace again: drop the repeat.
        for (var k = tokens.Count / 2; k >= 1; k--)
        {
            if (tokens.Take(k).SequenceEqual(tokens.Skip(k).Take(k)))
            {
                tokens.RemoveRange(0, k);
                break;
            }
        }
        // Arity tokens (List_1, Dictionary_2) carry nothing the generic arguments do not show.
        tokens.RemoveAll(t => t.All(char.IsAsciiDigit));

        var sb = new StringBuilder();
        foreach (var t in tokens)
        {
            if (sb.Length > 0) sb.Append('.');
            sb.Append(t);
        }
        return sb.Length == 0 ? name : sb.ToString();
    }

    private static string StripOverloadSuffix(string method)
    {
        // HashData_0, HashData_1: ILC numbers overloads. Like the EventPipe profiles, keep only the name.
        var u = method.LastIndexOf('_');
        if (u > 0 && u < method.Length - 1 && method.AsSpan(u + 1).IndexOfAnyExceptInRange('0', '9') < 0)
            return method[..u];
        return method;
    }
}
