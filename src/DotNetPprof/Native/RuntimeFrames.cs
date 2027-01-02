using System.Runtime.CompilerServices;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Native;

/// <summary>
/// Takes the frames out of a stack that say only how .NET itself is built, so a flame graph begins at the app's code
/// (<c>Program.&lt;Main&gt;$</c>) and not under ten rows of <c>[libcoreclr.so]</c>:
/// <list type="bullet">
/// <item>the frames that start a thread or the app, at the root, when other code follows: the host, the runtime, libc;</item>
/// <item>the stubs that the runtime puts between a method and the one it calls (<c>stub ReportStubBlock&lt;MethodCallThunk&gt;</c>
/// in the jitdump), which would stand between any two functions of the app;</item>
/// <item>of several frames in a row without a name in the same library of the runtime, all but the innermost.</item>
/// </list>
/// The leaf stays, so no time moves: flat and the cum of every function that is left are the same.
/// </summary>
internal static class RuntimeFrames
{
    private static readonly string[] Runtime = ["libcoreclr", "libclrjit", "libclrgc", "libhostfxr", "libhostpolicy"];
    private static readonly string[] WindowsRuntime = ["coreclr.dll", "clrjit.dll", "clrgc.dll", "clrgcexp.dll", "hostfxr.dll", "hostpolicy.dll"];
    // Where the OS starts a thread or a process.
    private static readonly string[] Starts = ["libc", "libpthread", "ld", "libdyld", "dyld", "libsystem_pthread"];
    private static readonly string[] WindowsStarts = ["kernel32.dll", "ntdll.dll"];

    public static ulong[] Remove(ulong[] stack, Func<ulong, bool, ResolvedFrame> frame, CodeMapping? main)
    {
        // NativeAOT: the app and the runtime are one file, and the frames have names.
        if (!RuntimeFeature.IsDynamicCodeSupported || stack.Length < 2) return stack;
        var end = stack.Length;
        while (end > 0 && IsStart(frame(stack[end - 1], end > 1), main)) end--;
        if (end == 0) end = stack.Length; // nothing but the runtime: its own thread
        var kept = new List<ulong>(end) { stack[0] };
        for (var i = 1; i < end; i++)
        {
            var (inner, f) = (frame(stack[i - 1], i > 1), frame(stack[i], true));
            if (f.SystemName.StartsWith("stub ", StringComparison.Ordinal)) continue;
            if (f.Unnamed && inner.Unnamed && f.Function == inner.Function && IsIn(f.Mapping, Runtime, WindowsRuntime)) continue;
            kept.Add(stack[i]);
        }
        return kept.Count == stack.Length ? stack : [.. kept];
    }

    // The executable is the host (dotnet, or the app's own file that starts the runtime), which has no names. One with
    // names is a program that hosts .NET itself: its frames are the app's.
    private static bool IsStart(ResolvedFrame f, CodeMapping? main) =>
        IsIn(f.Mapping, Runtime, WindowsRuntime) || IsIn(f.Mapping, Starts, WindowsStarts) || (f.Unnamed && main is not null && f.Mapping?.File == main.File);

    // "libc" is libc.so.6 and libc-2.31.so, and not libcrypto.so. A .dll is one of Windows, by its whole name (in any case:
    // KERNEL32.DLL), or an assembly, on every OS: the app can have a Kernel32.Interop.dll or a dyld.Tools.dll.
    private static bool IsIn(CodeMapping? mapping, string[] libraries, string[] windowsLibraries)
    {
        if (mapping is null) return false;
        var name = Path.GetFileName(mapping.File.AsSpan());
        foreach (var library in windowsLibraries)
            if (name.Equals(library, StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var library in libraries)
            if (name.StartsWith(library, StringComparison.Ordinal) && (name.Length == library.Length || name[library.Length] is '.' or '-')) return true;
        return false;
    }
}
