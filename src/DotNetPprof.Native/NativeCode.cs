namespace DotNetPprof.Native;

/// <summary>
/// Names for machine code that the app generates at run time (a JIT of its own, code in memfd or in
/// anonymous memory). The OS sampler sees that code, but no file describes it: register each block once,
/// when it is emitted, and native CPU profiles show the name instead of <c>[memfd:...]</c>.
/// <code>
/// var entry = EmitBlock(guestPc);                       // your code generator
/// NativeCode.Register(entry, length, $"bb_{guestPc:x}"); // cheap: a lock and a list append
/// </code>
/// Registrations are kept until <see cref="Clear"/>, also when no profile runs, so blocks emitted before
/// the profile starts get their names too. A later registration at the same start replaces the earlier one.
/// Code described in <c>/tmp/perf-&lt;pid&gt;.map</c> (the perf map format) is read as well, without registering.
/// </summary>
public static class NativeCode
{
    private static readonly Lock Gate = new();
    private static List<(ulong Start, ulong Size, string Name)> _regions = [];

    /// <summary>Names the code at [<paramref name="start"/>, <paramref name="start"/> + <paramref name="size"/>).</summary>
    public static void Register(nint start, nint size, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Must be positive.");
        lock (Gate) _regions.Add(((ulong)start, (ulong)size, name));
    }

    /// <summary>Forgets every registration (for example after the code cache was flushed).</summary>
    public static void Clear()
    {
        lock (Gate) _regions = [];
    }

    internal static List<(ulong Start, ulong Size, string Name)> Snapshot()
    {
        lock (Gate) return [.. _regions];
    }
}
