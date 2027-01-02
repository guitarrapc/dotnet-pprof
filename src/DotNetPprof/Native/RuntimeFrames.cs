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

    public static bool IsStub(ResolvedFrame f) => f.SystemName.StartsWith("stub ", StringComparison.Ordinal);

    public static ulong[] Remove(ulong[] stack, Func<ulong, bool, ResolvedFrame> frame, CodeMapping? main) => Remove(stack, frame, main, OperatingSystem.IsWindows());

    /// <param name="windows">Whether the files are those of Windows: their names mean nothing on another OS, and the other way round.</param>
    internal static ulong[] Remove(ulong[] stack, Func<ulong, bool, ResolvedFrame> frame, CodeMapping? main, bool windows)
    {
        // NativeAOT: the app and the runtime are one file, and the frames have names.
        if (!RuntimeFeature.IsDynamicCodeSupported || stack.Length < 2) return stack;
        var end = stack.Length;
        while (end > 0 && IsStart(frame(stack[end - 1], end > 1), main, windows)) end--;
        if (end == 0) end = stack.Length; // nothing but the runtime: its own thread
        var kept = new List<ulong>(end) { stack[0] };
        for (var i = 1; i < end; i++)
        {
            var (inner, f) = (frame(stack[i - 1], i > 1), frame(stack[i], true));
            if (IsStub(f)) continue;
            if (f.Unnamed && inner.Unnamed && f.Function == inner.Function && IsRuntime(f, windows)) continue;
            kept.Add(stack[i]);
        }
        return kept.Count == stack.Length ? stack : [.. kept];
    }

    // The executable is the host (dotnet, or the app's own file that starts the runtime), which has no names. One with
    // names is a program that hosts .NET itself: its frames are the app's.
    private static bool IsStart(ResolvedFrame f, CodeMapping? main, bool windows) =>
        IsRuntime(f, windows) || (windows ? f.Unnamed && IsFile(f, WindowsStarts) : IsIn(f.Mapping, Starts)) || (f.Unnamed && main is not null && f.Mapping?.File == main.File);

    private static bool IsRuntime(ResolvedFrame f, bool windows) => windows ? f.Unnamed && IsFile(f, WindowsRuntime) : IsIn(f.Mapping, Runtime);

    // By the whole name, in any case (KERNEL32.DLL): the app can have a Kernel32.Interop.dll. And no frame with a name: the
    // names there are on Windows are of .NET methods, so that is code of the app, whatever its file is called.
    private static bool IsFile(ResolvedFrame f, string[] files) =>
        f.Mapping is { } mapping && files.Contains(Path.GetFileName(mapping.File), StringComparer.OrdinalIgnoreCase);

    // "libc" is libc.so.6, libc-2.31.so and libc.musl-x86_64.so.1, and "ld" ld-linux-x86-64.so.2 and ld-musl-x86_64.so.1, and
    // not libcrypto.so, nor an app's libc-tools.so. A .dll or .exe is an assembly or a program of the app, whatever its
    // name begins with: libc.socket.dll, dyld.Tools.dll.
    internal static bool IsIn(CodeMapping? mapping, string[] libraries)
    {
        if (mapping is null) return false;
        var name = Path.GetFileName(mapping.File.AsSpan());
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var library in libraries)
        {
            if (!name.StartsWith(library, StringComparison.Ordinal)) continue;
            var rest = name[library.Length..];
            if (rest.IsEmpty || IsSharedObject(rest) || rest.SequenceEqual(".dylib")) return true;
            // libc-2.31.so, ld-2.31.so, ld-linux-x86-64.so.2, ld-musl-x86_64.so.1, libc.musl-x86_64.so.1
            var versioned = rest.Length > 1 && rest[0] == '-' && char.IsAsciiDigit(rest[1]);
            if ((versioned || rest.StartsWith("-linux") || rest.StartsWith("-musl-") || rest.StartsWith(".musl-")) && rest.IndexOf(".so") is var so and >= 0 && IsSharedObject(rest[so..])) return true;
        }
        return false;
    }

    // ".so" or ".so.6", not ".socket" or ".sources".
    private static bool IsSharedObject(ReadOnlySpan<char> rest) => rest.StartsWith(".so") && (rest.Length == 3 || rest[3] == '.');
}
