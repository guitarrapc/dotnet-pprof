using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace DotNetPprof;

/// <summary>
/// Guesses a method that the JIT inlined at a call site, from the IL of the statement.
/// <para>
/// An inlined method has no frame: its code runs inside the caller, and the JIT maps that code to the IL offset of
/// the call. So a stack shows the caller's statement, then whatever the inlined method called. If that statement
/// does not call the next frame itself, something in between was inlined; when the statement calls nothing but
/// one method of the same module (the app's own code), that is the one. The runtime does not report inlining for code
/// jitted before the recording, so this is the only way to bring such a method back.
/// </para>
/// </summary>
internal sealed class CallSites
{
    private readonly Dictionary<string, (PEReader Pe, MetadataReader Md)?> _modules = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The method inlined in the IL range [start, end) of method <paramref name="token"/>, or null.</summary>
    /// <param name="module">Path of the module that holds the method.</param>
    /// <param name="token">Metadata token of the method.</param>
    /// <param name="start">First IL offset of the statement.</param>
    /// <param name="end">IL offset after the statement.</param>
    /// <param name="callee">Name of the frame called from this statement (closer to the leaf), null at the leaf.</param>
    public (string Name, int Token)? Inlined(string module, int token, int start, int end, string? callee)
    {
        if (Module(module) is not var (pe, md)) return null;
        var method = md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xFFFFFF));
        if (method.RelativeVirtualAddress == 0) return null;
        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
        if (il is null) return null;

        var all = Calls(il, start, Math.Min(end, il.Length));
        if (all.Count == 0) return null;
        var calls = all.Select(c => c.Token).ToList();
        if (callee is not null)
        {
            // The statement calls the next frame itself: nothing in between.
            var simple = SimpleName(callee);
            if (calls.Any(t => MethodName(md, t) is { } n && (simple == n || simple.EndsWith("." + n, StringComparison.Ordinal)))) return null;
        }
        else if (all.Count != 1 || all[0].Op == 0x73)
        {
            // At the leaf, only a statement that is one call is clear enough. Not a newobj: the object itself
            // is allocated in the statement, so an allocation there is not the constructor's.
            return null;
        }

        // Only a statement that calls nothing but one method of its own module: when it also calls framework
        // code (p.Name.ToLower()), the inlined method may as well be that framework method.
        var own = calls.Distinct().ToList();
        if (own.Count != 1 || (own[0] >> 24) != 0x06) return null;
        var name = FullName(md, MetadataTokens.MethodDefinitionHandle(own[0] & 0xFFFFFF));
        return name is null ? null : (name, own[0]);
    }

    private (PEReader, MetadataReader)? Module(string path)
    {
        if (_modules.TryGetValue(path, out var cached)) return cached;
        (PEReader, MetadataReader)? result = null;
        try
        {
            var pe = new PEReader(File.OpenRead(path));
            if (pe.HasMetadata) result = (pe, pe.GetMetadataReader());
            else pe.Dispose();
        }
        catch (Exception)
        {
            // not a readable assembly: no guesses for it
        }
        _modules[path] = result;
        return result;
    }

    /// <summary>Tokens of the call, callvirt and newobj instructions in [start, end), MethodSpecs resolved.</summary>
    private static List<(int Op, int Token)> Calls(byte[] il, int start, int end)
    {
        var tokens = new List<(int, int)>();
        var i = 0;
        while (i < end)
        {
            int op = il[i++], size;
            if (op == 0xFE)
            {
                op = 0xFE00 | il[i++];
                size = op switch
                {
                    0xFE06 or 0xFE07 or 0xFE15 or 0xFE16 or 0xFE1C => 4,
                    >= 0xFE09 and <= 0xFE0E => 2,
                    0xFE12 or 0xFE19 => 1,
                    _ => 0,
                };
            }
            else
            {
                size = op switch
                {
                    >= 0x0E and <= 0x13 or 0x1F or (>= 0x2B and <= 0x37) or 0xDE => 1,
                    0x21 or 0x23 => 8,
                    0x20 or 0x22 or 0x27 or 0x28 or 0x29 or (>= 0x38 and <= 0x44) or 0x6F or 0x70 or 0x71 or 0x72
                        or 0x73 or 0x74 or 0x75 or 0x79 or (>= 0x7B and <= 0x81) or 0x8C or 0x8D or 0x8F or 0xA3
                        or 0xA4 or 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xDD => 4,
                    0x45 => 4 + 4 * BitConverter.ToInt32(il, i),
                    _ => 0,
                };
                if (i - 1 >= start && op is 0x28 or 0x6F or 0x73) tokens.Add((op, BitConverter.ToInt32(il, i)));
            }
            i += size;
        }
        return tokens;
    }

    private static string? MethodName(MetadataReader md, int token)
    {
        var handle = MetadataTokens.EntityHandle(token);
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                return md.GetString(md.GetMethodDefinition((MethodDefinitionHandle)handle).Name);
            case HandleKind.MemberReference:
                return md.GetString(md.GetMemberReference((MemberReferenceHandle)handle).Name);
            case HandleKind.MethodSpecification:
                return MethodName(md, MetadataTokens.GetToken(md.GetMethodSpecification((MethodSpecificationHandle)handle).Method));
            default:
                return null;
        }
    }

    /// <summary>The name as TraceEvent writes it, without parameters: Namespace.Type+Nested.Method.</summary>
    private static string? FullName(MetadataReader md, MethodDefinitionHandle handle)
    {
        var method = md.GetMethodDefinition(handle);
        var type = method.GetDeclaringType();
        var typeName = "";
        while (!type.IsNil)
        {
            var t = md.GetTypeDefinition(type);
            var name = md.GetString(t.Name);
            var ns = md.GetString(t.Namespace);
            typeName = typeName.Length == 0 ? name : $"{name}+{typeName}";
            if (ns.Length != 0) typeName = $"{ns}.{typeName}";
            type = t.GetDeclaringType();
        }
        return typeName.Length == 0 ? null : $"{typeName}.{md.GetString(method.Name)}";
    }

    /// <summary>A frame name without generic arguments: Enumerable.OrderBy[System.__Canon] → Enumerable.OrderBy.</summary>
    private static string SimpleName(string name)
    {
        if (!name.EndsWith(']')) return name;
        var depth = 0;
        for (var i = name.Length - 1; i > 0; i--)
        {
            if (name[i] == ']') depth++;
            else if (name[i] == '[' && --depth == 0) return name[..i];
        }
        return name;
    }
}
