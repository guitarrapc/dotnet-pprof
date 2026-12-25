using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Resolves addresses of this process on Windows: blocks registered with <see cref="NativeCode.Register"/>, then .NET
/// methods from the runtime's events (<see cref="Methods"/>), then the module the address is in, such as
/// <c>[coreclr.dll]</c>.
/// </summary>
internal sealed unsafe partial class WindowsSymbolizer : ISymbolizer
{
    private readonly Dictionary<nint, CodeMapping> _loaded = [];
    private readonly List<CodeMapping> _modules = []; // newest last: a later module at the same place wins
    private readonly HashSet<CodeMapping> _used = [];
    private readonly string? _exe = Environment.ProcessPath;
    private nint[] _handles = new nint[512];
    private RegisteredCode? _registered;

    public MethodNames? Methods { get; set; }
    public string? CodeDirectory { get; set; }
    public IReadOnlyCollection<CodeMapping> Mappings => _used;
    public CodeMapping? MainMapping => _modules.Find(m => string.Equals(m.File, _exe, StringComparison.OrdinalIgnoreCase));
    public IEnumerable<string> Notes => CodeDirectory is null ? [] : ["the code of generated functions (CodeDirectory) is saved on Linux only"];

    public void Snapshot()
    {
        uint needed;
        while (true)
        {
            fixed (nint* handles = _handles)
                if (K32EnumProcessModules(-1, handles, (uint)(_handles.Length * sizeof(nint)), &needed) == 0) return;
            if (needed <= _handles.Length * sizeof(nint)) break;
            _handles = new nint[needed / sizeof(nint) + 64];
        }
        var count = (int)(needed / (uint)sizeof(nint));
        var now = _handles.AsSpan(0, count);
        foreach (var known in _loaded.Keys)
            if (!now.Contains(known)) _loaded.Remove(known); // unloaded: another one can come to its place
        var name = stackalloc char[1024];
        foreach (var handle in now)
        {
            if (_loaded.ContainsKey(handle)) continue;
            ModuleInfo info;
            if (K32GetModuleInformation(-1, handle, &info, (uint)sizeof(ModuleInfo)) == 0) continue;
            var length = K32GetModuleFileNameExW(-1, handle, name, 1024);
            if (length == 0) continue;
            var mapping = new CodeMapping
            {
                Start = (ulong)info.Base,
                Limit = (ulong)info.Base + info.Size,
                FileOffset = 0,
                File = new string(name, 0, (int)length),
                LoadedImage = true,
            };
            _loaded[handle] = mapping;
            _modules.Add(mapping);
        }
    }

    public ResolvedFrame Resolve(ulong address, bool returnAddress, int epoch = NativeCode.LatestEpoch)
    {
        if (SampleSet.MarkerName(address) is { } marker) return new ResolvedFrame(null, marker, marker);
        var lookup = returnAddress && address > 0 ? address - 1 : address;
        var mapping = _modules.FindLast(m => lookup >= m.Start && lookup < m.Limit);
        if (mapping is not null) _used.Add(mapping);
        _registered ??= new RegisteredCode(NativeCode.Snapshot());
        if (_registered.TryFind(lookup, epoch, out var registered))
            return new ResolvedFrame(mapping, registered.Name, registered.Name, Replaced: !_registered.IsCurrent(lookup, registered));
        if (Methods is not null && Methods.TryFind(lookup, out var function, out var systemName))
            return new ResolvedFrame(mapping, function, systemName);
        if (mapping is null) return new ResolvedFrame(null, "[generated code]", "[generated code]", Unnamed: true);
        var label = $"[{Path.GetFileName(mapping.File)}]";
        return new ResolvedFrame(mapping, label, label, Unnamed: true);
    }

    // The unwind tables give every caller: there is nothing to put back.
    public ulong? CallTarget(ulong returnAddress, int epoch = NativeCode.LatestEpoch) => null;

    public bool StillMapped(CodeMapping mapping, ulong start, ulong end, bool refresh = false) => false;

    public bool StillRegistered(ulong start) => true;

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo { public nint Base; public uint Size; public nint EntryPoint; }

    [LibraryImport("kernel32")] private static partial int K32EnumProcessModules(nint process, nint* modules, uint size, uint* needed);
    [LibraryImport("kernel32")] private static partial int K32GetModuleInformation(nint process, nint module, ModuleInfo* info, uint size);
    [LibraryImport("kernel32")] private static partial uint K32GetModuleFileNameExW(nint process, nint module, char* name, uint size);
}
